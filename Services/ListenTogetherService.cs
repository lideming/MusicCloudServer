using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

namespace MCloudServer
{
    public class LtMemberInfo
    {
        public string clientId { get; set; }
        public int userId { get; set; }
        public string username { get; set; }
        public string clientName { get; set; }
        public bool isHost { get; set; }
        public double? acousticOffsetMs { get; set; }
        public double syncDelayMs { get; set; }
    }

    public class LtPlaybackState
    {
        public long revision { get; set; }
        public int listid { get; set; }
        public int position { get; set; }
        public int trackid { get; set; }
        public string profile { get; set; }
        public string trackName { get; set; }
        public string trackArtist { get; set; }
        public string thumburl { get; set; }
        public double length { get; set; }
        public bool paused { get; set; }
        public double positionSec { get; set; }
        public double playbackRate { get; set; }
        public long anchorServerTime { get; set; }
        public string updatedByClientId { get; set; }
    }

    public class LtRoomSnapshot
    {
        public string roomId { get; set; }
        public string hostClientId { get; set; }
        public string controlMode { get; set; }
        public LtMemberInfo[] members { get; set; }
        public LtPlaybackState state { get; set; }
        public long? calibratedAt { get; set; }
        public string activeCalibrationId { get; set; }
    }

    public class ListenTogetherService : IDisposable
    {
        private const string RoomIdAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        private const int RoomIdLength = 6;
        private const int DefaultHostGraceMs = 30000;

        private readonly ILogger<ListenTogetherService> logger;
        private readonly int hostGraceMs;
        private readonly object gate = new();
        private readonly Dictionary<string, Room> rooms = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> clientRooms = new(StringComparer.Ordinal);
        private bool disposed;

        private static long UtcNowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        public ListenTogetherService(ILogger<ListenTogetherService> logger)
        {
            this.logger = logger;
            hostGraceMs = ResolveHostGraceMs();
        }

        private static int ResolveHostGraceMs()
        {
            var raw = Environment.GetEnvironmentVariable("MCLOUD_LT_HOST_GRACE_MS");
            if (!string.IsNullOrWhiteSpace(raw) && int.TryParse(raw.Trim(), out var parsed) && parsed > 0)
                return parsed;
            return DefaultHostGraceMs;
        }

        public object HandleCommand(MessageService.Client client, string cmd, JsonElement json, int queryId)
        {
            return cmd switch
            {
                "lt.create" => HandleCreate(client, json, queryId),
                "lt.join" => HandleJoin(client, json, queryId),
                "lt.leave" => HandleLeave(client, queryId),
                "lt.get" => HandleGet(client, queryId),
                "lt.updateState" => HandleUpdateState(client, json, queryId),
                "lt.setControlMode" => HandleSetControlMode(client, json, queryId),
                "lt.transferHost" => HandleTransferHost(client, json, queryId),
                "lt.musicStart" => HandleMusicStart(client, json, queryId),
                "lt.musicReady" or "lt.musicMeasure" or "lt.musicCancel" => HandleMusicRound(client, cmd, json, queryId),
                "lt.musicReset" => HandleMusicReset(client, json, queryId),
                _ => new { resp = "unknownCmd", queryId, unknownCmd = cmd }
            };
        }

        public void OnClientLeft(MessageService.Client client)
        {
            PendingBroadcast? broadcast;
            lock (gate)
            {
                broadcast = RemoveClientLocked(client.Id, startGraceOnHostDisconnect: false);
            }
            Dispatch(broadcast);
        }

        public void OnClientDisconnected(MessageService.Client client)
        {
            PendingBroadcast? broadcast;
            lock (gate)
            {
                broadcast = RemoveClientLocked(client.Id, startGraceOnHostDisconnect: true);
            }
            Dispatch(broadcast);
        }

        public void OnClientNameChanged(MessageService.Client client, string newName)
        {
            PendingBroadcast? broadcast = null;
            lock (gate)
            {
                if (clientRooms.TryGetValue(client.Id, out var roomId) && rooms.TryGetValue(roomId, out var room))
                {
                    var member = room.Members.Find(m => m.ClientId == client.Id);
                    if (member != null && member.ClientName != newName)
                    {
                        member.ClientName = newName;
                        broadcast = BuildRoomUpdatedBroadcastLocked(room, UtcNowMs);
                    }
                }
            }
            Dispatch(broadcast);
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                foreach (var room in rooms.Values)
                    CancelHostGraceTimerLocked(room);
                rooms.Clear();
                clientRooms.Clear();
            }
        }

        private object HandleCreate(MessageService.Client client, JsonElement json, int queryId)
        {
            var controlMode = "host";
            if (json.TryGetProperty("controlMode", out var modeProp) && modeProp.ValueKind != JsonValueKind.Null)
            {
                if (modeProp.ValueKind != JsonValueKind.String) return Fail(queryId, "bad_arg");
                controlMode = modeProp.GetString();
                if (controlMode is not ("host" or "all")) return Fail(queryId, "bad_arg");
            }

            var user = client.User;
            var clientName = client.Name;
            var now = UtcNowMs;

            LtPlaybackState initialState = null;
            if (json.TryGetProperty("initialState", out var initProp) && initProp.ValueKind == JsonValueKind.Object)
            {
                initialState = ParsePlaybackState(initProp, revision: 1, anchorServerTime: now, updatedByClientId: client.Id);
            }

            PendingBroadcast? oldRoomBroadcast;
            LtRoomSnapshot snapshot;
            lock (gate)
            {
                oldRoomBroadcast = RemoveClientLocked(client.Id, startGraceOnHostDisconnect: false);

                var roomId = GenerateUniqueRoomIdLocked();
                var room = new Room
                {
                    RoomId = roomId,
                    HostClientId = client.Id,
                    ControlMode = controlMode,
                    Revision = initialState != null ? 1 : 0,
                    State = initialState
                };
                room.Members.Add(new Member
                {
                    Client = client,
                    ClientId = client.Id,
                    UserId = user.id,
                    Username = user.username,
                    ClientName = clientName,
                    AcousticOffsetMs = null,
                    SyncDelayMs = 0
                });
                rooms[roomId] = room;
                clientRooms[client.Id] = roomId;
                snapshot = BuildSnapshotLocked(room);
            }

            Dispatch(oldRoomBroadcast);
            return new { resp = "ok", queryId, room = snapshot, serverTime = now };
        }

        private object HandleJoin(MessageService.Client client, JsonElement json, int queryId)
        {
            var roomId = Text(json, "roomId")?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(roomId)) return Fail(queryId, "bad_arg");

            var user = client.User;
            var clientName = client.Name;
            var now = UtcNowMs;

            PendingBroadcast? oldRoomBroadcast = null;
            PendingBroadcast? joinedRoomBroadcast = null;
            LtRoomSnapshot snapshot;

            lock (gate)
            {
                if (!rooms.TryGetValue(roomId, out var room))
                    return Fail(queryId, "room_not_found");

                if (clientRooms.TryGetValue(client.Id, out var currentRoomId) && currentRoomId == roomId)
                {
                    snapshot = BuildSnapshotLocked(room);
                    return new { resp = "ok", queryId, room = snapshot, serverTime = now };
                }

                if (currentRoomId != null)
                {
                    oldRoomBroadcast = RemoveClientLocked(client.Id, startGraceOnHostDisconnect: false);
                }

                room.Members.Add(new Member
                {
                    Client = client,
                    ClientId = client.Id,
                    UserId = user.id,
                    Username = user.username,
                    ClientName = clientName,
                    AcousticOffsetMs = null,
                    SyncDelayMs = 0
                });
                clientRooms[client.Id] = roomId;
                InvalidateMusic(room);

                if (room.HostClientId == null && room.PendingHostUserId.HasValue && room.PendingHostUserId.Value == user.id)
                {
                    room.HostClientId = client.Id;
                    room.PendingHostUserId = null;
                    CancelHostGraceTimerLocked(room);
                }

                snapshot = BuildSnapshotLocked(room);
                joinedRoomBroadcast = new PendingBroadcast(
                    SnapshotTargetsLocked(room),
                    "lt-room-updated",
                    new { room = snapshot, serverTime = now });
            }

            Dispatch(oldRoomBroadcast);
            Dispatch(joinedRoomBroadcast);
            return new { resp = "ok", queryId, room = snapshot, serverTime = now };
        }

        private object HandleLeave(MessageService.Client client, int queryId)
        {
            PendingBroadcast? broadcast;
            lock (gate)
            {
                broadcast = RemoveClientLocked(client.Id, startGraceOnHostDisconnect: false);
            }
            Dispatch(broadcast);
            return new { resp = "ok", queryId };
        }

        public object HandleAddClient(MessageService.Client client, MessageService messageService, JsonElement json, int queryId)
        {
            var targetClientId = Text(json, "targetClientId")?.Trim();
            if (string.IsNullOrEmpty(targetClientId) || string.Equals(targetClientId, client.Id, StringComparison.Ordinal))
                return Fail(queryId, "bad_arg");

            var controlMode = "host";
            if (json.TryGetProperty("controlMode", out var modeProp) && modeProp.ValueKind != JsonValueKind.Null)
            {
                if (modeProp.ValueKind != JsonValueKind.String) return Fail(queryId, "bad_arg");
                controlMode = modeProp.GetString();
                if (controlMode is not ("host" or "all")) return Fail(queryId, "bad_arg");
            }

            var user = client.User;
            if (!messageService.TryGetSameAccountClient(
                    user.id,
                    targetClientId,
                    out var target,
                    out var targetName,
                    out var targetPlaying,
                    out var supportsListenTogether))
                return Fail(queryId, "client_not_found");

            if (!supportsListenTogether)
                return Fail(queryId, "client_unsupported");

            var clientName = client.Name;
            var now = UtcNowMs;
            LtPlaybackState callerInitial = null;
            if (json.TryGetProperty("initialState", out var initProp) && initProp.ValueKind == JsonValueKind.Object)
                callerInitial = ParsePlaybackState(initProp, revision: 1, anchorServerTime: now, updatedByClientId: client.Id);

            PendingBroadcast? broadcast = null;
            LtRoomSnapshot snapshot;
            lock (gate)
            {
                if (target.User?.id != user.id)
                    return Fail(queryId, "client_not_found");

                TryGetClientRoomLocked(client.Id, out var callerRoom);
                TryGetClientRoomLocked(target.Id, out var targetRoom);

                if (callerRoom != null && callerRoom == targetRoom)
                {
                    snapshot = BuildSnapshotLocked(callerRoom);
                    return new { resp = "ok", queryId, room = snapshot, serverTime = now };
                }

                if (callerRoom != null && targetRoom != null)
                    return Fail(queryId, "already_in_room");

                Room room;
                if (callerRoom != null)
                {
                    room = callerRoom;
                    room.Members.Add(new Member
                    {
                        Client = target,
                        ClientId = target.Id,
                        UserId = user.id,
                        Username = user.username,
                        ClientName = targetName,
                        AcousticOffsetMs = null,
                        SyncDelayMs = 0
                    });
                    clientRooms[target.Id] = room.RoomId;
                    InvalidateMusic(room);
                }
                else if (targetRoom != null)
                {
                    room = targetRoom;
                    room.Members.Add(new Member
                    {
                        Client = client,
                        ClientId = client.Id,
                        UserId = user.id,
                        Username = user.username,
                        ClientName = clientName,
                        AcousticOffsetMs = null,
                        SyncDelayMs = 0
                    });
                    clientRooms[client.Id] = room.RoomId;
                    InvalidateMusic(room);

                    if (room.HostClientId == null && room.PendingHostUserId.HasValue && room.PendingHostUserId.Value == user.id)
                    {
                        room.HostClientId = client.Id;
                        room.PendingHostUserId = null;
                        CancelHostGraceTimerLocked(room);
                    }
                }
                else
                {
                    var targetInitial = FromClientPlayingState(targetPlaying, revision: 1, fallbackServerTime: now, updatedByClientId: target.Id);
                    var initialState = targetInitial != null && (callerInitial == null || (callerInitial.paused && !targetInitial.paused))
                        ? targetInitial
                        : callerInitial;

                    var roomId = GenerateUniqueRoomIdLocked();
                    room = new Room
                    {
                        RoomId = roomId,
                        HostClientId = client.Id,
                        ControlMode = controlMode,
                        Revision = initialState != null ? 1 : 0,
                        State = initialState
                    };
                    room.Members.Add(new Member
                    {
                        Client = client,
                        ClientId = client.Id,
                        UserId = user.id,
                        Username = user.username,
                        ClientName = clientName,
                        AcousticOffsetMs = null,
                        SyncDelayMs = 0
                    });
                    room.Members.Add(new Member
                    {
                        Client = target,
                        ClientId = target.Id,
                        UserId = user.id,
                        Username = user.username,
                        ClientName = targetName,
                        AcousticOffsetMs = null,
                        SyncDelayMs = 0
                    });
                    rooms[roomId] = room;
                    clientRooms[client.Id] = roomId;
                    clientRooms[target.Id] = roomId;
                }

                snapshot = BuildSnapshotLocked(room);
                broadcast = new PendingBroadcast(
                    SnapshotTargetsLocked(room),
                    "lt-room-updated",
                    new { room = snapshot, serverTime = now });
            }

            Dispatch(broadcast);
            return new { resp = "ok", queryId, room = snapshot, serverTime = now };
        }

        public object HandleRemoveClient(MessageService.Client client, JsonElement json, int queryId)
        {
            var targetClientId = Text(json, "targetClientId")?.Trim();
            if (string.IsNullOrEmpty(targetClientId) || string.Equals(targetClientId, client.Id, StringComparison.Ordinal))
                return Fail(queryId, "bad_arg");

            var now = UtcNowMs;
            PendingBroadcast? remainingBroadcast;
            PendingBroadcast? removedBroadcast;
            LtRoomSnapshot snapshot;
            lock (gate)
            {
                if (!TryGetClientRoomLocked(client.Id, out var room))
                    return Fail(queryId, "not_in_room");

                var member = room.Members.Find(m => string.Equals(m.ClientId, targetClientId, StringComparison.Ordinal));
                if (member == null)
                    return Fail(queryId, "not_in_room");

                if (member.UserId != client.User.id)
                    return Fail(queryId, "not_allowed");

                var removedTarget = new BroadcastTarget(member.Client, member.UserId);
                remainingBroadcast = RemoveClientLocked(targetClientId, startGraceOnHostDisconnect: false);
                snapshot = BuildSnapshotLocked(room);
                removedBroadcast = new PendingBroadcast(
                    new[] { removedTarget },
                    "lt-room-updated",
                    new { room = snapshot, serverTime = now });
            }

            Dispatch(remainingBroadcast);
            Dispatch(removedBroadcast);
            return new { resp = "ok", queryId, room = snapshot, serverTime = now };
        }

        private object HandleGet(MessageService.Client client, int queryId)
        {
            var now = UtcNowMs;
            LtRoomSnapshot snapshot = null;
            lock (gate)
            {
                if (clientRooms.TryGetValue(client.Id, out var roomId) && rooms.TryGetValue(roomId, out var room))
                    snapshot = BuildSnapshotLocked(room);
            }
            return new { resp = "ok", queryId, room = snapshot, serverTime = now };
        }

        private object HandleUpdateState(MessageService.Client client, JsonElement json, int queryId)
        {
            var now = UtcNowMs;
            long revision;
            PendingBroadcast broadcast;

            lock (gate)
            {
                if (!TryGetClientRoomLocked(client.Id, out var room))
                    return Fail(queryId, "not_in_room");

                if (room.ControlMode != "all" && room.HostClientId != client.Id)
                    return Fail(queryId, "not_allowed");

                InvalidateMusic(room);
                room.Revision++;
                revision = room.Revision;
                var state = ParsePlaybackState(json, revision, anchorServerTime: now, updatedByClientId: client.Id);
                room.State = state;

                broadcast = new PendingBroadcast(
                    SnapshotTargetsLocked(room),
                    "lt-state-updated",
                    new { roomId = room.RoomId, state, serverTime = now });
            }

            Dispatch(broadcast);
            return new { resp = "ok", queryId, revision, serverTime = now };
        }

        private object HandleSetControlMode(MessageService.Client client, JsonElement json, int queryId)
        {
            var now = UtcNowMs;
            LtRoomSnapshot snapshot;
            PendingBroadcast broadcast;

            lock (gate)
            {
                if (!TryGetClientRoomLocked(client.Id, out var room))
                    return Fail(queryId, "not_in_room");

                if (room.HostClientId != client.Id)
                    return Fail(queryId, "not_allowed");

                var controlMode = Text(json, "controlMode");
                if (controlMode is not ("host" or "all"))
                    return Fail(queryId, "bad_arg");

                room.ControlMode = controlMode;
                snapshot = BuildSnapshotLocked(room);
                broadcast = new PendingBroadcast(
                    SnapshotTargetsLocked(room),
                    "lt-room-updated",
                    new { room = snapshot, serverTime = now });
            }

            Dispatch(broadcast);
            return new { resp = "ok", queryId, room = snapshot, serverTime = now };
        }

        private object HandleTransferHost(MessageService.Client client, JsonElement json, int queryId)
        {
            var targetClientId = Text(json, "targetClientId");
            var now = UtcNowMs;
            LtRoomSnapshot snapshot;
            PendingBroadcast broadcast;

            lock (gate)
            {
                if (!TryGetClientRoomLocked(client.Id, out var room))
                    return Fail(queryId, "not_in_room");

                if (room.HostClientId != client.Id)
                    return Fail(queryId, "not_allowed");

                var target = string.IsNullOrWhiteSpace(targetClientId)
                    ? null
                    : room.Members.Find(m => m.ClientId == targetClientId);
                if (target == null)
                    return Fail(queryId, "member_not_found");

                room.HostClientId = target.ClientId;
                room.PendingHostUserId = null;
                CancelHostGraceTimerLocked(room);

                snapshot = BuildSnapshotLocked(room);
                broadcast = new PendingBroadcast(
                    SnapshotTargetsLocked(room),
                    "lt-room-updated",
                    new { room = snapshot, serverTime = now });
            }

            Dispatch(broadcast);
            return new { resp = "ok", queryId, room = snapshot, serverTime = now };
        }

        // Only numeric arrival differences cross the room boundary. The recording and
        // the clean music reference stay on the device whose user granted mic access.
        private sealed class MusicRun
        {
            public string Id;
            public string[] Clients; // listener is slot zero
            public int Round = 1;
            public long Deadline;
            public Dictionary<string, double> Ready = new(StringComparer.Ordinal);
            public double[] Proposed;
            public double[] Intrinsic;
        }

        private static PendingBroadcast PrepareMusic(Room room)
        {
            var run = room.Music;
            run.Ready.Clear();
            run.Deadline = UtcNowMs + 30000;
            return new PendingBroadcast(SnapshotTargetsLocked(room), "lt-music-prepare", new {
                roomId = room.RoomId, calibrationId = run.Id, round = run.Round,
                revision = room.Revision, clients = run.Clients, delays = run.Proposed
            });
        }

        private object HandleMusicStart(MessageService.Client client, JsonElement json, int queryId)
        {
            var id = Text(json, "calibrationId");
            if (!Guid.TryParseExact(id, "D", out _)) return Fail(queryId, "bad_arg");
            PendingBroadcast broadcast;
            lock (gate)
            {
                if (!TryGetClientRoomLocked(client.Id, out var room) || room.RoomId != Text(json, "roomId")) return Fail(queryId, "not_in_room");
                if (room.State?.paused != false || room.Revision != IntNumber(json, "revision", -1)) return Fail(queryId, "playback_changed");
                if (room.Members.Count is < 2 or > 4) return Fail(queryId, "device_count");
                if (room.Music != null && room.Music.Deadline >= UtcNowMs) return Fail(queryId, "calibration_busy");
                room.Music = new MusicRun { Id = id, Clients = room.Members.OrderByDescending(m => m.ClientId == client.Id).Select(m => m.ClientId).ToArray() };
                broadcast = PrepareMusic(room);
            }
            Dispatch(broadcast);
            return new { resp = "ok", queryId };
        }

        private static PendingBroadcast FinishMusic(Room room, string error = null)
        {
            var id = room.Music.Id;
            room.Music = null;
            return new PendingBroadcast(SnapshotTargetsLocked(room), "lt-music-result", new {
                roomId = room.RoomId, calibrationId = id, error, room = BuildSnapshotLocked(room)
            });
        }

        private object HandleMusicRound(MessageService.Client client, string cmd, JsonElement json, int queryId)
        {
            PendingBroadcast? broadcast = null;
            lock (gate)
            {
                if (!TryGetClientRoomLocked(client.Id, out var room)) return Fail(queryId, "not_in_room");
                var run = room.Music;
                var id = Text(json, "calibrationId");
                // A local stop/seek can race the listener's final report. If it
                // won the lock second, revoke exactly the now-invalid result.
                if (cmd == "lt.musicCancel" && id != null && room.VerifiedMusicId == id)
                {
                    InvalidateMusic(room);
                    broadcast = BuildRoomUpdatedBroadcastLocked(room, UtcNowMs);
                }
                else if (run == null || run.Id != id) return Fail(queryId, "invalid_calibration");
                else
                {
                    var slot = Array.IndexOf(run.Clients, client.Id);
                    if (slot < 0) return Fail(queryId, "not_allowed");
                    if (run.Deadline < UtcNowMs || cmd == "lt.musicCancel")
                        broadcast = FinishMusic(room, "calibration_interrupted");
                    else if (run.Round != IntNumber(json, "round", 0)) return Fail(queryId, "invalid_round");
                    else if (cmd == "lt.musicReady")
                    {
                        var delay = Number(json, "delayMs", -1);
                        if (delay < 0 || delay > 2000 || (run.Round == 2 && Math.Abs(delay - run.Proposed[slot]) > 0.01)) return Fail(queryId, "bad_delay");
                        if (run.Ready.TryAdd(client.Id, delay) && run.Ready.Count == run.Clients.Length)
                            broadcast = new PendingBroadcast(SnapshotTargetsLocked(room), "lt-music-capture", new { roomId = room.RoomId, calibrationId = run.Id, round = run.Round });
                    }
                    else
                    {
                        if (slot != 0 || run.Ready.Count != run.Clients.Length) return Fail(queryId, "not_ready");
                        if (!json.TryGetProperty("lagsMs", out var lags) || lags.ValueKind != JsonValueKind.Array || lags.GetArrayLength() != run.Clients.Length) return Fail(queryId, "bad_arg");
                        var values = new double[run.Clients.Length];
                        var i = 0;
                        foreach (var v in lags.EnumerateArray()) {
                            if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out values[i]) || !double.IsFinite(values[i]) || Math.Abs(values[i]) > 30000) return Fail(queryId, "bad_arg");
                            i++;
                        }
                        broadcast = ApplyMeasurement(room, run, values);
                    }
                }
            }
            Dispatch(broadcast);
            return new { resp = "ok", queryId };
        }

        private static PendingBroadcast ApplyMeasurement(Room room, MusicRun run, double[] arrivals)
        {
            if (run.Round == 1)
            {
                // Remove the delay already in the signal path (including local trim).
                // This lets a subsequent calibration reduce as well as add delay.
                run.Intrinsic = arrivals.Select((v, i) => v - run.Ready[run.Clients[i]]).ToArray();
                var slowest = run.Intrinsic.Max();
                run.Proposed = run.Intrinsic.Select(v => Math.Round(slowest - v, 2)).ToArray();
                if (run.Proposed.Max() > 2000) return FinishMusic(room, "delay_out_of_range");
                run.Round = 2;
                return PrepareMusic(room);
            }

            if (arrivals.Max() - arrivals.Min() > 5) return FinishMusic(room, "verification_failed");
            foreach (var member in room.Members)
            {
                var i = Array.IndexOf(run.Clients, member.ClientId);
                member.SyncDelayMs = run.Proposed[i];
                member.AcousticOffsetMs = Math.Round(run.Intrinsic[i] - run.Intrinsic[0], 2);
            }
            room.VerifiedMusicId = run.Id;
            room.CalibratedAt = UtcNowMs;
            return FinishMusic(room);
        }

        private static void InvalidateMusic(Room room)
        {
            room.Music = null;
            room.VerifiedMusicId = null;
            room.CalibratedAt = null;
            foreach (var m in room.Members) { m.AcousticOffsetMs = null; m.SyncDelayMs = 0; }
        }

        private object HandleMusicReset(MessageService.Client client, JsonElement json, int queryId)
        {
            PendingBroadcast broadcast;
            lock (gate)
            {
                if (!TryGetClientRoomLocked(client.Id, out var room)) return Fail(queryId, "not_in_room");
                // A delayed discontinuity from an old segment must not reset a newer run.
                if (room.RoomId != Text(json, "roomId") || room.CalibratedAt != Number(json, "calibratedAt", -1)) return Fail(queryId, "stale_calibration");
                InvalidateMusic(room);
                broadcast = BuildRoomUpdatedBroadcastLocked(room, UtcNowMs);
            }
            Dispatch(broadcast);
            return new { resp = "ok", queryId };
        }

        private PendingBroadcast? RemoveClientLocked(string clientId, bool startGraceOnHostDisconnect)
        {
            if (!clientRooms.Remove(clientId, out var roomId))
                return null;
            if (!rooms.TryGetValue(roomId, out var room))
                return null;

            var memberIndex = room.Members.FindIndex(m => m.ClientId == clientId);
            if (memberIndex < 0)
                return null;

            var member = room.Members[memberIndex];
            room.Members.RemoveAt(memberIndex);

            InvalidateMusic(room);

            if (room.Members.Count == 0)
            {
                CancelHostGraceTimerLocked(room);
                room.PendingHostUserId = null;
                room.HostClientId = null;
                rooms.Remove(roomId);
                return null;
            }

            if (string.Equals(room.HostClientId, clientId, StringComparison.Ordinal))
            {
                if (startGraceOnHostDisconnect && !disposed)
                {
                    room.HostClientId = null;
                    room.PendingHostUserId = member.UserId;
                    StartHostGraceTimerLocked(room);
                }
                else
                {
                    room.HostClientId = room.Members[0].ClientId;
                    room.PendingHostUserId = null;
                    CancelHostGraceTimerLocked(room);
                }
            }

            return BuildRoomUpdatedBroadcastLocked(room, UtcNowMs);
        }

        private void StartHostGraceTimerLocked(Room room)
        {
            CancelHostGraceTimerLocked(room);
            var generation = room.HostGraceGeneration;
            var roomId = room.RoomId;
            room.HostGraceTimer = new Timer(_ => OnHostGraceTimeout(roomId, generation), null, hostGraceMs, Timeout.Infinite);
        }

        private static void CancelHostGraceTimerLocked(Room room)
        {
            room.HostGraceGeneration++;
            if (room.HostGraceTimer != null)
            {
                try { room.HostGraceTimer.Dispose(); }
                catch { }
                room.HostGraceTimer = null;
            }
        }

        private void OnHostGraceTimeout(string roomId, long generation)
        {
            PendingBroadcast? broadcast = null;
            try
            {
                lock (gate)
                {
                    if (disposed || !rooms.TryGetValue(roomId, out var room))
                        return;
                    if (room.HostGraceGeneration != generation)
                        return;

                    CancelHostGraceTimerLocked(room);

                    if (room.HostClientId != null || room.Members.Count == 0)
                    {
                        room.PendingHostUserId = null;
                        return;
                    }

                    room.HostClientId = room.Members[0].ClientId;
                    room.PendingHostUserId = null;
                    broadcast = BuildRoomUpdatedBroadcastLocked(room, UtcNowMs);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error handling Listen Together host grace timeout for room {RoomId}.", roomId);
            }

            Dispatch(broadcast);
        }

        private bool TryGetClientRoomLocked(string clientId, out Room room)
        {
            if (clientRooms.TryGetValue(clientId, out var roomId) && rooms.TryGetValue(roomId, out room))
                return true;
            room = null;
            return false;
        }

        private string GenerateUniqueRoomIdLocked()
        {
            Span<char> chars = stackalloc char[RoomIdLength];
            while (true)
            {
                for (var i = 0; i < RoomIdLength; i++)
                    chars[i] = RoomIdAlphabet[RandomNumberGenerator.GetInt32(RoomIdAlphabet.Length)];
                var id = new string(chars);
                if (!rooms.ContainsKey(id))
                    return id;
            }
        }

        private static LtRoomSnapshot BuildSnapshotLocked(Room room)
        {
            var members = new LtMemberInfo[room.Members.Count];
            for (var i = 0; i < room.Members.Count; i++)
            {
                var m = room.Members[i];
                members[i] = new LtMemberInfo
                {
                    clientId = m.ClientId,
                    userId = m.UserId,
                    username = m.Username,
                    clientName = m.ClientName,
                    isHost = string.Equals(room.HostClientId, m.ClientId, StringComparison.Ordinal),
                    acousticOffsetMs = m.AcousticOffsetMs,
                    syncDelayMs = m.SyncDelayMs
                };
            }

            return new LtRoomSnapshot
            {
                roomId = room.RoomId,
                hostClientId = room.HostClientId,
                controlMode = room.ControlMode,
                members = members,
                state = room.State,
                calibratedAt = room.CalibratedAt,
                activeCalibrationId = room.Music?.Id
            };
        }

        private static BroadcastTarget[] SnapshotTargetsLocked(Room room)
        {
            var targets = new BroadcastTarget[room.Members.Count];
            for (var i = 0; i < room.Members.Count; i++)
            {
                var m = room.Members[i];
                targets[i] = new BroadcastTarget(m.Client, m.UserId);
            }
            return targets;
        }

        private static PendingBroadcast BuildRoomUpdatedBroadcastLocked(Room room, long serverTime)
        {
            var snapshot = BuildSnapshotLocked(room);
            return new PendingBroadcast(
                SnapshotTargetsLocked(room),
                "lt-room-updated",
                new { room = snapshot, serverTime });
        }

        private static void Dispatch(PendingBroadcast? pending)
        {
            if (pending.HasValue)
                Broadcast(pending.Value.Targets, pending.Value.EventName, pending.Value.Data);
        }

        private static void Broadcast(BroadcastTarget[] targets, string evt, object data)
        {
            if (targets == null || targets.Length == 0) return;
            var message = MessageService.EventMessage(evt, data);
            foreach (var target in targets)
                _ = target.Client.TrySendEvent(target.UserId, evt, message);
        }

        private static LtPlaybackState ParsePlaybackState(JsonElement container, long revision, long anchorServerTime, string updatedByClientId)
        {
            if (container.ValueKind != JsonValueKind.Object) return null;
            if (!container.TryGetProperty("nowPlaying", out var now) || now.ValueKind != JsonValueKind.Object) return null;

            var trackId = IntNumber(now, "trackid", 0);
            if (trackId <= 0) return null;

            container.TryGetProperty("trackInfo", out var info);
            return new LtPlaybackState
            {
                revision = revision,
                listid = IntNumber(now, "listid", 0),
                position = IntNumber(now, "position", 0),
                trackid = trackId,
                profile = Bound(Text(now, "profile"), 256) ?? "",
                trackName = Bound(Text(info, "name"), 256) ?? "",
                trackArtist = Bound(Text(info, "artist"), 256) ?? "",
                thumburl = Bound(Text(info, "thumburl"), 256) ?? "",
                length = Math.Max(0, Number(info, "length", 0)),
                paused = Bool(container, "paused", true),
                positionSec = Math.Max(0, Number(container, "positionSec", 0)),
                playbackRate = Math.Clamp(Number(container, "playbackRate", 1), 0.25, 4),
                anchorServerTime = anchorServerTime,
                updatedByClientId = updatedByClientId
            };
        }

        private static LtPlaybackState FromClientPlayingState(
            MessageService.ClientPlayingState playing,
            long revision,
            long fallbackServerTime,
            string updatedByClientId)
        {
            if (playing == null || playing.trackid <= 0) return null;
            return new LtPlaybackState
            {
                revision = revision,
                listid = playing.listid,
                position = playing.position,
                trackid = playing.trackid,
                profile = playing.profile ?? "",
                trackName = playing.trackName ?? "",
                trackArtist = playing.trackArtist ?? "",
                thumburl = playing.thumburl ?? "",
                length = Math.Max(0, playing.length),
                paused = playing.paused,
                positionSec = Math.Max(0, playing.positionSec),
                playbackRate = playing.playbackRate > 0 ? Math.Clamp(playing.playbackRate, 0.25, 4) : 1,
                anchorServerTime = playing.anchorServerTime > 0 ? playing.anchorServerTime : fallbackServerTime,
                updatedByClientId = updatedByClientId
            };
        }

        private static object Fail(int queryId, string reason) => new { resp = "fail", queryId, reason };

        private static string Text(JsonElement json, string key) => json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static string Bound(string s, int max)
        {
            if (s == null || s.Length <= max) return s;
            return s.Substring(0, char.IsHighSurrogate(s[max - 1]) ? max - 1 : max);
        }

        private static double Number(JsonElement json, string key, double fallback) => json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : fallback;

        private static int IntNumber(JsonElement json, string key, int fallback)
        {
            if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Number)
                return fallback;
            if (v.TryGetInt32(out var i)) return i;
            if (v.TryGetDouble(out var d) && double.IsFinite(d) && d >= int.MinValue && d <= int.MaxValue)
                return (int)Math.Round(d);
            return fallback;
        }

        private static bool Bool(JsonElement json, string key, bool fallback) => json.ValueKind == JsonValueKind.Object
            && json.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean() : fallback;

        private sealed class Room
        {
            public string RoomId;
            public string HostClientId;
            public int? PendingHostUserId;
            public Timer HostGraceTimer;
            public long HostGraceGeneration;
            public string ControlMode = "host";
            public long Revision;
            public LtPlaybackState State;
            public long? CalibratedAt;
            public string VerifiedMusicId;
            public MusicRun Music;
            public readonly List<Member> Members = new();
        }

        private sealed class Member
        {
            public MessageService.Client Client;
            public string ClientId;
            public int UserId;
            public string Username;
            public string ClientName;
            public double? AcousticOffsetMs;
            public double SyncDelayMs;
        }

        private readonly struct BroadcastTarget
        {
            public readonly MessageService.Client Client;
            public readonly int UserId;

            public BroadcastTarget(MessageService.Client client, int userId)
            {
                Client = client;
                UserId = userId;
            }
        }

        private readonly struct PendingBroadcast
        {
            public readonly BroadcastTarget[] Targets;
            public readonly string EventName;
            public readonly object Data;

            public PendingBroadcast(BroadcastTarget[] targets, string eventName, object data)
            {
                Targets = targets;
                EventName = eventName;
                Data = data;
            }
        }
    }
}
