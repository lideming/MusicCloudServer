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
    }

    public class LtCalibrateSlot
    {
        public string clientId { get; set; }
        public string clientName { get; set; }
        public int slotIndex { get; set; }
        public long emitServerTime { get; set; }
    }

    public class LtCalibrateSchedule
    {
        public string roomId { get; set; }
        public string calibrationId { get; set; }
        public string listenerClientId { get; set; }
        public string listenerClientName { get; set; }
        public long startServerTime { get; set; }
        public int slotSpacingMs { get; set; }
        public LtCalibrateSlot[] slots { get; set; }
        public long serverTime { get; set; }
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
                "lt.calibrateStart" => HandleCalibrateStart(client, json, queryId),
                "lt.calibrateApply" => HandleCalibrateApply(client, json, queryId),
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

        private object HandleCalibrateStart(MessageService.Client client, JsonElement json, int queryId)
        {
            var leadInMs = Math.Clamp(IntNumber(json, "leadInMs", 1200), 500, 3000);
            var slotSpacingMs = Math.Clamp(IntNumber(json, "slotSpacingMs", 600), 300, 1200);
            var now = UtcNowMs;

            LtCalibrateSchedule schedule;
            PendingBroadcast broadcast;

            lock (gate)
            {
                if (!TryGetClientRoomLocked(client.Id, out var room))
                    return Fail(queryId, "not_in_room");

                if (room.Members.Count < 2)
                    return Fail(queryId, "need_more_members");

                var listener = room.Members.Find(m => m.ClientId == client.Id);
                if (listener == null)
                    return Fail(queryId, "not_in_room");

                var calibrationId = Guid.NewGuid().ToString("N");
                var startServerTime = now + leadInMs;

                var orderedMembers = new List<Member>(room.Members.Count) { listener };
                foreach (var member in room.Members)
                {
                    if (member.ClientId != listener.ClientId)
                        orderedMembers.Add(member);
                }

                var slots = new LtCalibrateSlot[orderedMembers.Count];
                for (var i = 0; i < orderedMembers.Count; i++)
                {
                    var m = orderedMembers[i];
                    slots[i] = new LtCalibrateSlot
                    {
                        clientId = m.ClientId,
                        clientName = m.ClientName,
                        slotIndex = i,
                        emitServerTime = startServerTime + (long)i * slotSpacingMs
                    };
                }

                room.ActiveCalibrationId = calibrationId;
                room.ActiveCalibrationListenerId = listener.ClientId;

                schedule = new LtCalibrateSchedule
                {
                    roomId = room.RoomId,
                    calibrationId = calibrationId,
                    listenerClientId = listener.ClientId,
                    listenerClientName = listener.ClientName,
                    startServerTime = startServerTime,
                    slotSpacingMs = slotSpacingMs,
                    slots = slots,
                    serverTime = now
                };

                broadcast = new PendingBroadcast(
                    SnapshotTargetsLocked(room),
                    "lt-calibrate-schedule",
                    schedule);
            }

            Dispatch(broadcast);
            return new { resp = "ok", queryId, schedule };
        }

        private object HandleCalibrateApply(MessageService.Client client, JsonElement json, int queryId)
        {
            var reset = Bool(json, "reset", false);
            var now = UtcNowMs;

            if (reset)
            {
                LtRoomSnapshot resetSnapshot;
                BroadcastTarget[] targets;
                string roomId;

                lock (gate)
                {
                    if (!TryGetClientRoomLocked(client.Id, out var room))
                        return Fail(queryId, "not_in_room");

                    foreach (var m in room.Members)
                    {
                        m.AcousticOffsetMs = null;
                        m.SyncDelayMs = 0;
                    }
                    room.CalibratedAt = null;
                    room.ActiveCalibrationId = null;
                    room.ActiveCalibrationListenerId = null;

                    roomId = room.RoomId;
                    resetSnapshot = BuildSnapshotLocked(room);
                    targets = SnapshotTargetsLocked(room);
                }

                Broadcast(targets, "lt-calibrate-result", new { roomId, reset = true, room = resetSnapshot, serverTime = now });
                Broadcast(targets, "lt-room-updated", new { room = resetSnapshot, serverTime = now });
                return new { resp = "ok", queryId, room = resetSnapshot, serverTime = now };
            }

            var calibrationId = Text(json, "calibrationId");
            var verifyChimeDelayMs = Math.Clamp(IntNumber(json, "verifyChimeDelayMs", 900), 300, 2500);

            LtRoomSnapshot snapshot;
            BroadcastTarget[] applyTargets;
            string appliedRoomId;
            long verifyChimeServerTime;

            lock (gate)
            {
                if (!TryGetClientRoomLocked(client.Id, out var room))
                    return Fail(queryId, "not_in_room");

                if (string.IsNullOrEmpty(calibrationId)
                    || !string.Equals(calibrationId, room.ActiveCalibrationId, StringComparison.Ordinal)
                    || !string.Equals(client.Id, room.ActiveCalibrationListenerId, StringComparison.Ordinal))
                {
                    return Fail(queryId, "invalid_calibration");
                }

                if (!json.TryGetProperty("offsets", out var offsetsProp) || offsetsProp.ValueKind != JsonValueKind.Array)
                    return Fail(queryId, "bad_arg");

                var memberById = new Dictionary<string, Member>(room.Members.Count, StringComparer.Ordinal);
                foreach (var m in room.Members)
                    memberById[m.ClientId] = m;

                var matchedOffsets = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (var item in offsetsProp.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        return Fail(queryId, "bad_arg");

                    var itemClientId = Text(item, "clientId");
                    if (string.IsNullOrWhiteSpace(itemClientId)
                        || !item.TryGetProperty("offsetMs", out var offsetProp)
                        || offsetProp.ValueKind != JsonValueKind.Number
                        || !offsetProp.TryGetDouble(out var rawOffset)
                        || !double.IsFinite(rawOffset))
                    {
                        return Fail(queryId, "bad_arg");
                    }

                    if (memberById.ContainsKey(itemClientId))
                        matchedOffsets[itemClientId] = Math.Clamp(rawOffset, -2000, 2000);
                }

                if (matchedOffsets.Count == 0)
                    return Fail(queryId, "bad_arg");

                var maxOffset = matchedOffsets.Values.Max();
                foreach (var m in room.Members)
                {
                    if (matchedOffsets.TryGetValue(m.ClientId, out var offsetMs))
                    {
                        m.AcousticOffsetMs = offsetMs;
                        m.SyncDelayMs = Math.Clamp(Math.Round(maxOffset - offsetMs, 2), 0, 2000);
                    }
                    else
                    {
                        m.AcousticOffsetMs = null;
                        m.SyncDelayMs = 0;
                    }
                }

                room.CalibratedAt = now;
                room.ActiveCalibrationId = null;
                room.ActiveCalibrationListenerId = null;

                verifyChimeServerTime = now + verifyChimeDelayMs;
                appliedRoomId = room.RoomId;
                snapshot = BuildSnapshotLocked(room);
                applyTargets = SnapshotTargetsLocked(room);
            }

            Broadcast(applyTargets, "lt-calibrate-result", new
            {
                roomId = appliedRoomId,
                calibrationId,
                reset = false,
                verifyChimeServerTime,
                room = snapshot,
                serverTime = now
            });
            Broadcast(applyTargets, "lt-room-updated", new { room = snapshot, serverTime = now });
            return new { resp = "ok", queryId, verifyChimeServerTime, room = snapshot, serverTime = now };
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

            if (string.Equals(room.ActiveCalibrationListenerId, clientId, StringComparison.Ordinal))
            {
                room.ActiveCalibrationId = null;
                room.ActiveCalibrationListenerId = null;
            }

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
                calibratedAt = room.CalibratedAt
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
            public string ActiveCalibrationId;
            public string ActiveCalibrationListenerId;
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
