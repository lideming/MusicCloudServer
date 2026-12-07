using MCloudServer.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MCloudServer
{
    public class MessageService
    {
        private readonly IServiceScopeFactory scopes;
        private readonly ILogger<MessageService> logger;
        private readonly ListenTogetherService listenTogether;
        private readonly List<Client> clients = new();
        private static long UtcNowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        public MessageService(IServiceScopeFactory scopes, ILogger<MessageService> logger, ListenTogetherService listenTogether)
        {
            this.scopes = scopes;
            this.logger = logger;
            this.listenTogether = listenTogether;
        }

        public Task HandleWebSocket(WebSocket ws) => new Client(this, ws).Handle();

        public void TriggerEvent(string evt, Func<Client, bool> condition = null)
            => TriggerEvent<object>(evt, condition, null);

        public void TriggerEvent<T>(string evt, Func<Client, bool> condition, T data)
        {
            lock (clients)
            {
                var recipients = clients.Where(c => c.ListeningEvents.Contains(evt) && (condition == null || condition(c))).ToArray();
                if (recipients.Length == 0) return;
                var message = EventMessage(evt, data);
                foreach (var c in recipients)
                    _ = c.TrySendEvent(c.User.id, evt, message);
            }
        }

        internal static byte[] EventMessage<T>(string evt, T data)
            => JsonSerializer.SerializeToUtf8Bytes(new { cmd = "event", @event = evt, data });

        internal bool TryGetSameAccountClient(
            int userId,
            string clientId,
            out Client target,
            out string clientName,
            out ClientPlayingState playing,
            out bool supportsListenTogether)
        {
            lock (clients)
            {
                target = clients.Find(c => c.Id == clientId && c.User?.id == userId);
                if (target == null)
                {
                    clientName = null;
                    playing = null;
                    supportsListenTogether = false;
                    return false;
                }
                clientName = target.Name;
                playing = target.PlayingState;
                supportsListenTogether = target.ListeningEvents.Contains("lt-room-updated");
                return true;
            }
        }

        // Read under the clients lock. Playing states are replaced in full on each update.
        private ClientInfo[] GetClients(int userId) => clients.Where(c => c.User.id == userId)
            .Select(c => new ClientInfo { id = c.Id, name = c.Name, playing = c.PlayingState }).ToArray();

        private void ClientsChanged(int userId)
        {
            TriggerEvent("clients-changed", c => c.User.id == userId,
                new { clients = GetClients(userId), serverTime = UtcNowMs });
        }

        public class ClientInfo
        {
            public string id { get; set; }
            public string name { get; set; }
            public ClientPlayingState playing { get; set; }
        }

        public class ClientPlayingState : TrackLocationWithProfile
        {
            public string trackName { get; set; }
            public string trackArtist { get; set; }
            public string thumburl { get; set; }
            public double length { get; set; }
            public bool paused { get; set; }
            public double positionSec { get; set; }
            public double playbackRate { get; set; }
            public double volume { get; set; }
            public long anchorServerTime { get; set; }
        }

        public class Client
        {
            private readonly MessageService service;
            private readonly WebSocket ws;
            private readonly SemaphoreSlim sendGate = new(1, 1);
            private volatile User user;

            public string Id { get; } = Guid.NewGuid().ToString("D");
            public string Token { get; private set; }
            public string Name { get; private set; } = "Client";
            public User User { get => user; private set => user = value; }
            public HashSet<string> ListeningEvents { get; } = new();

            public ClientPlayingState PlayingState { get; private set; }
            public TrackLocationWithProfile NowPlaying => PlayingState;
            public bool Paused => PlayingState?.paused ?? false;

            public Client(MessageService service, WebSocket ws)
            {
                this.service = service;
                this.ws = ws;
            }

            public async Task Handle()
            {
                try
                {
                    while (true)
                    {
                        using var jsonDoc = await ReceiveJson();
                        if (jsonDoc == null)
                        {
                            await sendGate.WaitAsync();
                            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "close normally", CancellationToken.None); }
                            finally { sendGate.Release(); }
                            return;
                        }
                        var json = jsonDoc.RootElement;
                        var queryId = json.TryGetProperty("queryId", out var q) ? q.GetInt32() : 0;
                        object response;
                        try
                        {
                            response = await HandleMessage(json, queryId);
                        }
                        catch (Exception ex)
                        {
                            service.logger.LogError(ex, "Error handling message.");
                            response = new { resp = "error", queryId };
                        }
                        var message = JsonSerializer.SerializeToUtf8Bytes(response);
                        await sendGate.WaitAsync();
                        try { await Send(message); }
                        finally { sendGate.Release(); }
                    }
                }
                catch (OperationCanceledException) { }
                catch (WebSocketException ex) { service.logger.LogDebug(ex, "Client disconnected."); }
                catch (Exception ex) { service.logger.LogError(ex, "Error in receiving loop."); }
                finally
                {
                    if (User != null) SetUser(null, null, isDisconnect: true);
                }
            }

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

            private static object Fail(int queryId, string reason) => new { resp = "fail", queryId, reason };

            public async Task<object> HandleMessage(JsonElement json, int queryId)
            {
                var cmd = Text(json, "cmd");
                switch (cmd)
                {
                    case "ping": return new { resp = "ok", queryId, serverTime = UtcNowMs };
                    case "login":
                    {
                        var token = Text(json, "token");
                        if (token == null) return new { resp = "fail", queryId };
                        using var scope = service.scopes.CreateScope();
                        var dbctx = scope.ServiceProvider.GetRequiredService<DbCtx>();
                        var r = await UserService.GetLoginFromToken(dbctx, token);
                        if (r.User == null) return new { resp = "fail", queryId };
                        SetUser(r.User, token, Text(json, "name"));
                        return new { resp = "ok", queryId, uid = User.id, User.username, clientId = Id, name = Name, serverTime = UtcNowMs };
                    }
                    case "logout":
                        SetUser(null, null);
                        return new { resp = "ok", queryId };
                    case "setName":
                    {
                        var name = Text(json, "name")?.Trim();
                        if (string.IsNullOrEmpty(name)) return Fail(queryId, "bad_arg");
                        string updatedName;
                        bool loggedIn;
                        lock (service.clients)
                        {
                            Name = Bound(name, 64);
                            updatedName = Name;
                            loggedIn = User != null;
                            if (loggedIn) service.ClientsChanged(User.id);
                        }
                        if (loggedIn) service.listenTogether.OnClientNameChanged(this, updatedName);
                        return new { resp = "ok", queryId, name = updatedName };
                    }
                    case "listenEvent":
                        lock (service.clients)
                        {
                            if (json.TryGetProperty("events", out var add) && add.ValueKind == JsonValueKind.Array)
                                ListeningEvents.UnionWith(add.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()));
                            if (json.TryGetProperty("remove", out var remove) && remove.ValueKind == JsonValueKind.Array)
                                ListeningEvents.ExceptWith(remove.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()));
                        }
                        return new { resp = "ok", queryId };
                    case "getClients":
                        if (User == null) return Fail(queryId, "no_login");
                        lock (service.clients)
                            return new { resp = "ok", queryId, serverTime = UtcNowMs, clients = service.GetClients(User.id) };
                    case "playingState":
                        if (User == null) return Fail(queryId, "no_login");
                        return await UpdatePlaying(json, queryId);
                    case "clientCommand":
                    case "clientCommandResult":
                        if (User == null) return Fail(queryId, "no_login");
                        return await RelayCommand(cmd, json, queryId);
                    case "lt.create":
                    case "lt.join":
                    case "lt.leave":
                    case "lt.get":
                    case "lt.updateState":
                    case "lt.setControlMode":
                    case "lt.transferHost":
                    case "lt.musicStart":
                    case "lt.musicReady":
                    case "lt.musicMeasure":
                    case "lt.musicCancel":
                    case "lt.musicReset":
                        if (User == null) return Fail(queryId, "no_login");
                        return service.listenTogether.HandleCommand(this, cmd, json, queryId);
                    case "lt.addClient":
                        if (User == null) return Fail(queryId, "no_login");
                        return service.listenTogether.HandleAddClient(this, service, json, queryId);
                    case "lt.removeClient":
                        if (User == null) return Fail(queryId, "no_login");
                        return service.listenTogether.HandleRemoveClient(this, json, queryId);
                    default: return new { resp = "unknownCmd", queryId, unknownCmd = cmd };
                }
            }

            private async Task<object> UpdatePlaying(JsonElement json, int queryId)
            {
                ClientPlayingState state = null;
                if (json.TryGetProperty("nowPlaying", out var now) && now.ValueKind == JsonValueKind.Object)
                {
                    var loc = now.Deserialize<TrackLocationWithProfile>();
                    if (loc.trackid > 0)
                    {
                        json.TryGetProperty("trackInfo", out var info);
                        state = new ClientPlayingState
                        {
                            listid = loc.listid,
                            position = loc.position,
                            trackid = loc.trackid,
                            profile = loc.profile ?? "",
                            trackName = Bound(Text(info, "name"), 256) ?? "",
                            trackArtist = Bound(Text(info, "artist"), 256) ?? "",
                            thumburl = Bound(Text(info, "thumburl"), 256) ?? "",
                            length = Math.Max(0, Number(info, "length", 0)),
                            paused = !json.TryGetProperty("paused", out var paused) || paused.GetBoolean(),
                            positionSec = Math.Max(0, Number(json, "positionSec", 0)),
                            playbackRate = Math.Clamp(Number(json, "playbackRate", 1), 0.25, 4),
                            volume = Math.Clamp(Number(json, "volume", 1), 0, 1),
                            anchorServerTime = UtcNowMs
                        };
                    }
                }
                if (state != null && json.TryGetProperty("justStarted", out var started) && started.GetBoolean())
                {
                    using var scope = service.scopes.CreateScope();
                    var dbctx = scope.ServiceProvider.GetRequiredService<DbCtx>();
                    var user = await dbctx.Users.FindAsync(User.id);
                    await UsersController.PostPlaying(dbctx, user, state);
                }
                lock (service.clients)
                {
                    PlayingState = state;
                    service.ClientsChanged(User.id);
                }
                return new { resp = "ok", queryId, serverTime = UtcNowMs };
            }

            private async Task<object> RelayCommand(string cmd, JsonElement json, int queryId)
            {
                var targetId = Text(json, "targetClientId");
                if (string.IsNullOrWhiteSpace(targetId)) return Fail(queryId, "bad_arg");
                if (json.TryGetProperty("commandId", out var id) && id.ValueKind != JsonValueKind.String)
                    return Fail(queryId, "bad_arg");
                var commandId = Text(json, "commandId");
                var isCommand = cmd == "clientCommand";
                var evt = isCommand ? "client-command" : "client-command-result";
                object data;
                if (isCommand)
                {
                    if (!json.TryGetProperty("command", out var command)) return Fail(queryId, "bad_arg");
                    var action = Text(command, "action");
                    if (action is not ("play" or "pause" or "togglePlay" or "seek" or "next" or "prev" or "setVolume" or "loadTrack"))
                        return Fail(queryId, "bad_arg");
                    if (string.IsNullOrWhiteSpace(commandId)) commandId = Guid.NewGuid().ToString("N");
                    data = new { commandId, fromClientId = Id, fromClientName = Name, command = command.Clone(), serverTime = UtcNowMs };
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(commandId) || !json.TryGetProperty("ok", out var ok)
                        || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Fail(queryId, "bad_arg");
                    data = new { commandId, fromClientId = Id, fromClientName = Name, ok = ok.GetBoolean(), error = Bound(Text(json, "error"), 256) };
                }
                Task<bool> delivery;
                lock (service.clients)
                {
                    var target = service.clients.Find(c => c.Id == targetId && c.User.id == User.id);
                    if (target == null || !target.ListeningEvents.Contains(evt))
                    {
                        if (!isCommand) return new { resp = "ok", queryId };
                        return Fail(queryId, target == null ? "client_not_found" : "client_unsupported");
                    }
                    delivery = target.TrySendEvent(User.id, evt, EventMessage(evt, data));
                }
                var delivered = await delivery;
                if (!isCommand) return new { resp = "ok", queryId };
                if (!delivered) return Fail(queryId, "client_not_found");
                return new { resp = "ok", queryId, commandId };
            }

            private void SetUser(User user, string token, string name = null, bool isDisconnect = false)
            {
                int? oldUserId;
                int? newUserId;
                string oldName;
                string newName;
                lock (service.clients)
                {
                    oldUserId = User?.id;
                    newUserId = user?.id;
                    oldName = Name;
                    if (oldUserId != newUserId) PlayingState = null;
                    if (User == null && user != null) service.clients.Add(this);
                    if (User != null && user == null) service.clients.Remove(this);
                    User = user;
                    Token = token;
                    if (!string.IsNullOrWhiteSpace(name)) Name = Bound(name.Trim(), 64);
                    newName = Name;
                    if (oldUserId.HasValue && oldUserId != newUserId) service.ClientsChanged(oldUserId.Value);
                    if (user != null) service.ClientsChanged(user.id);
                }
                if (oldUserId.HasValue && oldUserId != newUserId)
                {
                    if (isDisconnect && newUserId == null)
                        service.listenTogether.OnClientDisconnected(this);
                    else
                        service.listenTogether.OnClientLeft(this);
                }
                else if (oldUserId.HasValue && oldUserId == newUserId && newName != oldName)
                {
                    service.listenTogether.OnClientNameChanged(this, newName);
                }
            }

            public struct ReceiveResult
            {
                public ArraySegment<byte> Buffer;
                public WebSocketMessageType Type;
            }

            public async Task<ReceiveResult> Receive()
            {
                var buf = new byte[64 * 1024];
                var haveRead = 0;
                ValueWebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buf.AsMemory(haveRead), CancellationToken.None);
                    if (r.MessageType == WebSocketMessageType.Close)
                        return default;
                    haveRead += r.Count;
                } while (r.EndOfMessage == false);
                return new ReceiveResult
                {
                    Buffer = new ArraySegment<byte>(buf, 0, haveRead),
                    Type = r.MessageType
                };
            }

            public async Task<string> ReceiveString()
            {
                var r = await Receive();
                if (r.Type != WebSocketMessageType.Text)
                    throw new Exception("unexpected MessageType: " + r.Type);
                return Encoding.UTF8.GetString(r.Buffer);
            }

            public async Task<JsonDocument> ReceiveJson()
            {
                var r = await Receive();
                if (r.Buffer.Count == 0) return null;
                if (r.Type != WebSocketMessageType.Text)
                    throw new Exception("unexpected MessageType: " + r.Type);
                return JsonDocument.Parse(r.Buffer);
            }

            private Task Send(byte[] message) => ws.SendAsync(new ArraySegment<byte>(message), WebSocketMessageType.Text, true, CancellationToken.None);

            internal async Task<bool> TrySendEvent(int userId, string evt, byte[] message)
            {
                await sendGate.WaitAsync();
                try
                {
                    // The target may have switched accounts while this send waited behind another frame.
                    Task send;
                    lock (service.clients)
                    {
                        if (User?.id != userId || !ListeningEvents.Contains(evt) || ws.State != WebSocketState.Open) return false;
                        send = Send(message);
                    }
                    await send;
                    return true;
                }
                catch (Exception ex)
                {
                    service.logger.LogDebug(ex, "Could not deliver {Event} to {ClientId}.", evt, Id);
                    return false;
                }
                finally { sendGate.Release(); }
            }
        }
    }
}
