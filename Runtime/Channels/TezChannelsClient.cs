using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace Tez.Channels
{
    /// <summary>
    /// WebSocket client for the tez-channels pub/sub service. Connects to the
    /// channels endpoint, subscribes to channels (public, private, presence),
    /// and dispatches server-pushed events — with auto-reconnection and
    /// exponential backoff.
    ///
    /// Threading model: a background task owns the WebSocket receive loop;
    /// received frames are queued and dispatched on the main thread via
    /// <see cref="Pump"/> (call once per frame from Update). Sends are
    /// thread-safe (guarded by a lock on the WebSocket).
    ///
    /// Protocol: speaks the tez-channels v1 JSON wire format
    /// (welcome / subscribe / subscribed / event / ping / pong / error).
    /// </summary>
    public sealed class TezChannelsClient : IDisposable
    {
        readonly TezChannelsConfig _config;
        readonly ConcurrentQueue<Action> _mainThreadCallbacks = new ConcurrentQueue<Action>();
        readonly Dictionary<string, bool> _subscribedChannels = new Dictionary<string, bool>();
        readonly Dictionary<string, Dictionary<string, Action<string>>> _eventHandlers
            = new Dictionary<string, Dictionary<string, Action<string>>>();
        // channel → user_ids currently on it, fed by the presence frames only.
        readonly Dictionary<string, HashSet<string>> _presenceMembers = new Dictionary<string, HashSet<string>>();
        readonly object _sendLock = new object();

        Func<string, string, Task<string>> _authProvider;
        ClientWebSocket _ws;
        CancellationTokenSource _cts;
        volatile bool _connected;
        volatile bool _disposing;
        string _socketId;

        bool _reconnecting;
        int _reconnectAttempts;

        // ── public surface ────────────────────────────────────────────

        /// <summary>True when the WebSocket is open.</summary>
        public bool IsConnected => _connected && _ws != null && _ws.State == WebSocketState.Open;

        /// <summary>True when connected AND the welcome (socket_id) has been received.</summary>
        public bool IsReady => IsConnected && !string.IsNullOrEmpty(_socketId);

        /// <summary>Server-assigned socket identifier (empty until welcome arrives).</summary>
        public string SocketId => _socketId ?? "";

        /// <summary>The handshake completed; socket_id is now available.</summary>
        public event Action<TezChannelsConnectedEventArgs> Connected;

        /// <summary>The WebSocket connection closed (clean or unexpected).</summary>
        public event Action<TezChannelsDisconnectedEventArgs> Disconnected;

        /// <summary>The server sent an error frame.</summary>
        public event Action<TezChannelsErrorEventArgs> ErrorReceived;

        /// <summary>A channel subscription was confirmed by the server.</summary>
        public event Action<TezChannelsSubscribedEventArgs> Subscribed;

        /// <summary>A channel event was dispatched (raw — not filtered by handler registration).</summary>
        public event Action<TezChannelsEventArgs> EventReceived;

        /// <summary>A presence channel member joined.</summary>
        public event Action<TezChannelsMemberEventArgs> MemberJoined;

        /// <summary>A presence channel member left.</summary>
        public event Action<TezChannelsMemberEventArgs> MemberLeft;

        /// <summary>The roster of a presence channel changed.</summary>
        public event Action<TezChannelsPresenceEventArgs> PresenceChanged;

        // ── lifecycle ─────────────────────────────────────────────────

        /// <summary>
        /// Create a channels client. An optional <paramref name="authProvider"/>
        /// resolves grant tokens for private/presence channel subscriptions:
        /// given (channel_name, socket_id) it returns the raw auth JSON
        /// response (a "auth" field, or the older "grant" alias). When null, the
        /// client falls back to an HTTP POST against
        /// <see cref="TezChannelsConfig.BroadcastingAuthUrl"/>.
        /// </summary>
        public TezChannelsClient(TezChannelsConfig config, Func<string, string, Task<string>> authProvider = null)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _authProvider = authProvider;
        }

        /// <summary>Open the WebSocket and start receiving. Throws if already connected.</summary>
        public async Task Connect()
        {
            if (_connected)
            {
                Log("Already connected");
                return;
            }

            _disposing = false;
            _reconnectAttempts = 0;
            _reconnecting = false;

            await DoConnect();
        }

        /// <summary>Close the WebSocket. Does not trigger reconnection.</summary>
        public void Disconnect()
        {
            _disposing = true;
            _connected = false;
            _reconnecting = false;

            _cts?.Cancel();

            if (_ws != null)
            {
                try
                {
                    if (_ws.State == WebSocketState.Open)
                    {
                        _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "client disconnect",
                            CancellationToken.None).Wait(TimeSpan.FromSeconds(2));
                    }
                }
                catch { }
                try { _ws.Dispose(); } catch { }
                _ws = null;
            }

            _mainThreadCallbacks.Enqueue(() =>
                Disconnected?.Invoke(new TezChannelsDisconnectedEventArgs("client disconnect")));
            Log("Disconnected");
        }

        public void Dispose()
        {
            Disconnect();
            _cts?.Dispose();
            _cts = null;
        }

        /// <summary>
        /// Main-thread pump: dispatches queued events. Call once per frame
        /// from Update (or from <see cref="TezChannelsManager"/>).
        /// </summary>
        public void Pump()
        {
            int budget = 256;
            while (budget-- > 0 && _mainThreadCallbacks.TryDequeue(out var action))
            {
                action();
            }
        }

        // ── channel subscription ──────────────────────────────────────

        /// <summary>
        /// Subscribe to a channel. For presence- and private- channels the
        /// auth provider is called automatically to obtain a grant.
        /// </summary>
        public async Task Subscribe(string channel)
        {
            if (!IsConnected)
            {
                LogError($"Cannot subscribe to '{channel}': not connected");
                return;
            }

            if (_subscribedChannels.ContainsKey(channel))
            {
                Log($"Already subscribed to {channel}");
                return;
            }

            _subscribedChannels[channel] = false;

            string subscribeData;

            if (channel.StartsWith("private-") || channel.StartsWith("presence-"))
            {
                string authResponse = null;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    authResponse = await AuthenticateChannel(channel);
                    if (authResponse != null) break;

                    if (attempt < 2)
                    {
                        Log($"Auth attempt {attempt + 1} failed for {channel}, retrying in 2s...");
                        await Task.Delay(2000);
                        if (!IsConnected)
                        {
                            LogError("Disconnected during auth retry");
                            return;
                        }
                    }
                }

                if (authResponse == null)
                {
                    LogError($"Channel auth failed for {channel} after 3 attempts");
                    _mainThreadCallbacks.Enqueue(() =>
                        ErrorReceived?.Invoke(new TezChannelsErrorEventArgs(
                            "auth_failed", "Channel authentication failed", channel)));
                    return;
                }

                string grant = ExtractGrant(authResponse);
                if (string.IsNullOrEmpty(grant))
                {
                    LogError($"No grant in auth response for {channel}: {authResponse}");
                    _mainThreadCallbacks.Enqueue(() =>
                        ErrorReceived?.Invoke(new TezChannelsErrorEventArgs(
                            "invalid_auth", "Invalid auth response from server", channel)));
                    return;
                }

                subscribeData = $"{{\"v\":1,\"type\":\"subscribe\",\"channel\":\"{EscapeJson(channel)}\",\"auth\":\"{EscapeJson(grant)}\"}}";
            }
            else
            {
                subscribeData = $"{{\"v\":1,\"type\":\"subscribe\",\"channel\":\"{EscapeJson(channel)}\"}}";
            }

            await SendMessage(subscribeData);
            Log($"Subscribe sent for {channel}, waiting for ack...");
        }

        /// <summary>Unsubscribe from a channel.</summary>
        public async Task Unsubscribe(string channel)
        {
            if (!IsConnected) return;

            string msg = $"{{\"type\":\"unsubscribe\",\"v\":1,\"channel\":\"{EscapeJson(channel)}\"}}";
            await SendMessage(msg);
            _subscribedChannels.Remove(channel);
            _presenceMembers.Remove(channel);
            Log($"Unsubscribed from {channel}");
        }

        /// <summary>Register a callback for a specific event on a channel.</summary>
        public void OnEvent(string channel, string eventName, Action<string> callback)
        {
            if (!_eventHandlers.TryGetValue(channel, out var handlers))
            {
                handlers = new Dictionary<string, Action<string>>();
                _eventHandlers[channel] = handlers;
            }
            handlers[eventName] = callback;
        }

        /// <summary>Remove all event handlers for a channel.</summary>
        public void RemoveHandlers(string channel)
        {
            _eventHandlers.Remove(channel);
        }

        /// <summary>
        /// The user_ids currently on a presence channel, from the server's snapshot
        /// plus every join/leave since. Empty for non-presence channels.
        /// </summary>
        public string[] GetPresenceMembers(string channel)
        {
            HashSet<string> roster;
            return _presenceMembers.TryGetValue(channel ?? "", out roster) ? new List<string>(roster).ToArray() : new string[0];
        }

        // ── auth ──────────────────────────────────────────────────────

        async Task<string> AuthenticateChannel(string channel)
        {
            if (_authProvider != null)
            {
                return await _authProvider(channel, _socketId ?? "");
            }

            if (string.IsNullOrEmpty(_config.BroadcastingAuthUrl))
            {
                LogError("No auth provider and no BroadcastingAuthUrl configured");
                return null;
            }

            string channelEsc = channel.Replace("\\", "\\\\").Replace("\"", "\\\"");
            string socketEsc = (_socketId ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
            string body = $"{{\"channel_name\":\"{channelEsc}\",\"socket_id\":\"{socketEsc}\"}}";

            using (var request = new UnityWebRequest(_config.BroadcastingAuthUrl, "POST"))
            {
                byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
                request.uploadHandler = new UploadHandlerRaw(bodyBytes);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");

                var op = request.SendWebRequest();
                while (!op.isDone)
                    await Task.Yield();

#if UNITY_2020_2_OR_NEWER
                if (request.result != UnityWebRequest.Result.Success)
#else
                if (request.isNetworkError || request.isHttpError)
#endif
                {
                    long httpCode = request.responseCode;
                    string respBody = request.downloadHandler?.text ?? "";
                    string error = request.error ?? "";
                    LogError($"Broadcasting auth failed: HTTP {(int)httpCode}, error={error}, body={respBody}");
                    return null;
                }

                return request.downloadHandler.text;
            }
        }

        static string ExtractGrant(string json)
        {
            // The subscribe frame carries the value in a wire field called "auth", and
            // that is what broadcasting servers return; "grant" is the older alias.
            return ExtractQuotedField(json, "auth") ?? ExtractQuotedField(json, "grant");
        }

        static string ExtractQuotedField(string json, string fieldName)
        {
            string key = $"\"{fieldName}\"";
            int ki = json.IndexOf(key);
            if (ki < 0) return null;

            int ci = json.IndexOf(':', ki + key.Length);
            if (ci < 0) return null;

            int vs = ci + 1;
            while (vs < json.Length && char.IsWhiteSpace(json[vs])) vs++;
            if (vs >= json.Length || json[vs] != '"') return null;

            int i = vs + 1;
            while (i < json.Length)
            {
                if (json[i] == '\\') { i += 2; continue; }
                if (json[i] == '"') break;
                i++;
            }
            return json.Substring(vs + 1, i - vs - 1);
        }

        static string EscapeJson(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(value.Length + 8);
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append($"\\u{(int)c:x4}");
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        // ── WebSocket receive loop ────────────────────────────────────

        async Task DoConnect()
        {
            try
            {
                _cts?.Cancel();
                _cts?.Dispose();
                _cts = new CancellationTokenSource();
                _ws = new ClientWebSocket();

                Log($"Connecting to {_config.Endpoint}");
                await _ws.ConnectAsync(new Uri(_config.Endpoint), _cts.Token);

                _connected = true;
                Log("WebSocket connected, waiting for welcome...");

                _ = ReceiveLoop(_cts.Token);
            }
            catch (Exception e)
            {
                LogError($"Connection failed: {e.Message}");
                _mainThreadCallbacks.Enqueue(() =>
                    ErrorReceived?.Invoke(new TezChannelsErrorEventArgs("connect_failed", e.Message, null)));
            }
        }

        async Task ReceiveLoop(CancellationToken ct)
        {
            var buffer = new byte[16384];

            try
            {
                while (!ct.IsCancellationRequested && _ws != null && _ws.State == WebSocketState.Open)
                {
                    var sb = new StringBuilder();
                    WebSocketReceiveResult result;

                    do
                    {
                        result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            Log("Server closed connection");
                            _connected = false;
                            TriggerReconnect();
                            return;
                        }
                        sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                    } while (!result.EndOfMessage);

                    string message = sb.ToString();
                    _mainThreadCallbacks.Enqueue(() => HandleMessage(message));
                }

                if (!ct.IsCancellationRequested)
                {
                    _connected = false;
                    TriggerReconnect();
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException e)
            {
                if (e.Message.Contains("close handshake") || e.Message.Contains("closed"))
                    Log($"WebSocket closed: {e.Message}");
                else
                    LogError($"WebSocket error: {e.Message}");
                _connected = false;
                TriggerReconnect();
            }
            catch (Exception e)
            {
                LogError($"Receive error: {e.Message}");
                _connected = false;
                TriggerReconnect();
            }
        }

        // ── reconnection ──────────────────────────────────────────────

        void TriggerReconnect()
        {
            if (!_config.AutoReconnect || _reconnecting || _disposing) return;

            if (_reconnectAttempts >= _config.MaxReconnectAttempts)
            {
                LogError($"Max reconnect attempts ({_config.MaxReconnectAttempts}) reached");
                _mainThreadCallbacks.Enqueue(() =>
                    Disconnected?.Invoke(new TezChannelsDisconnectedEventArgs("max reconnect attempts")));
                return;
            }

            _reconnecting = true;
            _ = ReconnectAsync();
        }

        async Task ReconnectAsync()
        {
            while (_config.AutoReconnect && !_disposing
                && _reconnectAttempts < _config.MaxReconnectAttempts)
            {
                float delay = Math.Min(
                    _config.ReconnectBaseDelaySec * Mathf.Pow(2, _reconnectAttempts),
                    _config.ReconnectMaxDelaySec);

                Log($"Reconnecting in {delay:F1}s (attempt {_reconnectAttempts + 1}/{_config.MaxReconnectAttempts})...");
                await Task.Delay(TimeSpan.FromSeconds(delay));

                if (_disposing) return;

                try
                {
                    _cts?.Cancel();
                    _cts?.Dispose();
                    _ws?.Dispose();

                    _cts = new CancellationTokenSource();
                    _ws = new ClientWebSocket();

                    await _ws.ConnectAsync(new Uri(_config.Endpoint), _cts.Token);

                    _connected = true;
                    _reconnecting = false;
                    _reconnectAttempts = 0;
                    _socketId = null;

                    Log("Reconnected successfully");

                    _ = ReceiveLoop(_cts.Token);
                    await ResubscribeChannels();
                    return;
                }
                catch (Exception e)
                {
                    _reconnectAttempts++;
                    LogError($"Reconnect attempt {_reconnectAttempts} failed: {e.Message}");
                }
            }

            _reconnecting = false;
            LogError("Reconnection failed after all attempts");
            _mainThreadCallbacks.Enqueue(() =>
                Disconnected?.Invoke(new TezChannelsDisconnectedEventArgs("reconnect failed")));
        }

        async Task ResubscribeChannels()
        {
            await Task.Delay(500);

            var channels = new List<string>(_subscribedChannels.Keys);
            foreach (var ch in channels)
                _subscribedChannels[ch] = false;

            foreach (string channel in channels)
            {
                if (!IsConnected) return;
                Log($"Re-subscribing to {channel}");
                await Subscribe(channel);
                await Task.Delay(200);
            }
        }

        // ── message handling ──────────────────────────────────────────

        HashSet<string> RosterFor(string channel)
        {
            if (string.IsNullOrEmpty(channel)) return new HashSet<string>();
            HashSet<string> roster;
            if (!_presenceMembers.TryGetValue(channel, out roster))
            {
                roster = new HashSet<string>();
                _presenceMembers[channel] = roster;
            }
            return roster;
        }

        void ApplyPresenceSnapshot(string message, string channel)
        {
            WsSubscribedMessage snapshot;
            try { snapshot = JsonUtility.FromJson<WsSubscribedMessage>(message); }
            catch (Exception e) { LogError($"Unreadable presence snapshot for {channel}: {e.Message}"); return; }

            var roster = new HashSet<string>();
            if (snapshot.members != null)
            {
                foreach (var member in snapshot.members)
                    if (member != null && !string.IsNullOrEmpty(member.user_id)) roster.Add(member.user_id);
            }
            _presenceMembers[channel] = roster;
            PresenceChanged?.Invoke(new TezChannelsPresenceEventArgs(channel, GetPresenceMembers(channel), snapshot.revision));
        }

        void HandleMessage(string message)
        {
            Log($"Received: {message}");

            try
            {
                var msg = JsonUtility.FromJson<WsMessage>(message);

                switch (msg.type)
                {
                    case "welcome":
                        _socketId = msg.socket_id;
                        Log($"Connected with socket_id: {_socketId}");
                        Connected?.Invoke(new TezChannelsConnectedEventArgs(_socketId));
                        break;

                    case "ping":
                        SendPong();
                        break;

                    case "pong":
                        break;

                    case "subscribed":
                    {
                        if (_subscribedChannels.ContainsKey(msg.channel))
                            _subscribedChannels[msg.channel] = true;
                        Log($"Subscription confirmed for {msg.channel}");
                        Subscribed?.Invoke(new TezChannelsSubscribedEventArgs(msg.channel));
                        if (!string.IsNullOrEmpty(msg.channel) && msg.channel.StartsWith("presence-"))
                            ApplyPresenceSnapshot(message, msg.channel);
                        break;
                    }

                    case "member_added":
                    case "member_removed":
                    {
                        bool joined = msg.type == "member_added";
                        HashSet<string> roster = RosterFor(msg.channel);
                        if (!string.IsNullOrEmpty(msg.user_id))
                        {
                            if (joined) roster.Add(msg.user_id);
                            else roster.Remove(msg.user_id);
                        }
                        var args = new TezChannelsMemberEventArgs(
                            msg.channel, msg.user_id,
                            joined ? ExtractJsonField(message, "user_info") : null,
                            joined, msg.revision);
                        if (joined) MemberJoined?.Invoke(args);
                        else MemberLeft?.Invoke(args);
                        PresenceChanged?.Invoke(new TezChannelsPresenceEventArgs(
                            msg.channel, GetPresenceMembers(msg.channel), msg.revision));
                        break;
                    }

                    case "unsubscribed":
                        Log($"Unsubscribed from {msg.channel}");
                        break;

                    case "event":
                    {
                        string eventData = ExtractJsonField(message, "data");
                        DispatchEvent(msg.channel, msg.@event, eventData);
                        break;
                    }

                    case "error":
                        LogError($"Server error: code={msg.code ?? "unknown"}, message={msg.message ?? "none"}");
                        ErrorReceived?.Invoke(new TezChannelsErrorEventArgs(
                            msg.code ?? "unknown", msg.message ?? "unknown", msg.channel));
                        break;

                    default:
                        if (!string.IsNullOrEmpty(msg.type))
                            Log($"Unknown message type: {msg.type}");
                        break;
                }
            }
            catch (Exception e)
            {
                LogError($"Failed to parse message: {e.Message}");
            }
        }

        void DispatchEvent(string channel, string eventName, string data)
        {
            if (string.IsNullOrEmpty(channel)) return;

            var args = new TezChannelsEventArgs(channel, eventName, data);
            EventReceived?.Invoke(args);

            if (_eventHandlers.TryGetValue(channel, out var handlers)
                && handlers.TryGetValue(eventName, out var callback))
            {
                callback?.Invoke(data);
            }

            string altChannel = channel;
            if (channel.StartsWith("presence-"))
                altChannel = channel.Substring("presence-".Length);
            else if (channel.StartsWith("private-"))
                altChannel = channel.Substring("private-".Length);

            if (altChannel != channel
                && _eventHandlers.TryGetValue(altChannel, out var altHandlers)
                && altHandlers.TryGetValue(eventName, out var altCallback))
            {
                altCallback?.Invoke(data);
            }
        }

        // ── send helpers ──────────────────────────────────────────────

        async Task SendMessage(string message)
        {
            if (_ws == null || _ws.State != WebSocketState.Open)
            {
                LogError("Cannot send: WebSocket not open");
                return;
            }

            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(message);
                lock (_sendLock)
                {
                    _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text,
                        true, _cts.Token).GetAwaiter().GetResult();
                }
                Log($"Sent: {message}");
            }
            catch (Exception e)
            {
                LogError($"Send failed: {e.Message}");
            }
        }

        void SendPong()
        {
            if (!_connected || _ws == null || _ws.State != WebSocketState.Open) return;

            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes("{\"v\":1,\"type\":\"pong\"}");
                lock (_sendLock)
                {
                    _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text,
                        true, _cts.Token).GetAwaiter().GetResult();
                }
            }
            catch (Exception e)
            {
                LogError($"Pong send failed: {e.Message}");
            }
        }

        // ── JSON helpers ──────────────────────────────────────────────

        static string ExtractJsonField(string json, string fieldName)
        {
            string key = $"\"{fieldName}\"";
            int keyIndex = json.IndexOf(key);
            if (keyIndex < 0) return null;

            int colonIndex = json.IndexOf(':', keyIndex + key.Length);
            if (colonIndex < 0) return null;

            int valueStart = colonIndex + 1;
            while (valueStart < json.Length && char.IsWhiteSpace(json[valueStart]))
                valueStart++;

            if (valueStart >= json.Length) return null;

            char startChar = json[valueStart];

            if (startChar == '"')
            {
                int i = valueStart + 1;
                while (i < json.Length)
                {
                    if (json[i] == '\\') { i += 2; continue; }
                    if (json[i] == '"') break;
                    i++;
                }
                return json.Substring(valueStart + 1, i - valueStart - 1);
            }

            if (startChar == '{' || startChar == '[')
            {
                char open = startChar;
                char close = open == '{' ? '}' : ']';
                int depth = 1;
                int i = valueStart + 1;
                bool inString = false;

                while (i < json.Length && depth > 0)
                {
                    char c = json[i];
                    if (c == '\\' && inString) { i += 2; continue; }
                    if (c == '"') inString = !inString;
                    if (!inString)
                    {
                        if (c == open) depth++;
                        else if (c == close) depth--;
                    }
                    i++;
                }
                return json.Substring(valueStart, i - valueStart);
            }

            int end = valueStart;
            while (end < json.Length && json[end] != ',' && json[end] != '}' && json[end] != ']')
                end++;
            return json.Substring(valueStart, end - valueStart).Trim();
        }

        // ── logging ───────────────────────────────────────────────────

        void Log(string message)
        {
            if (_config.DebugLogs)
                Debug.Log($"[TezChannels] {message}");
        }

        void LogError(string message)
        {
            Debug.LogError($"[TezChannels] {message}");
        }

        // ── wire model ────────────────────────────────────────────────

        [Serializable]
        sealed class WsMessage
        {
            public string type;
            public string @event;
            public string data;
            public string channel;
            public string socket_id;
            public string user_id;
            public string code;
            public string message;
            public int v;
            public int revision;
        }

        // Presence frames carry a member list; user_info is an arbitrary object, so it
        // is read as raw JSON where needed and deliberately not mapped here.
        [Serializable]
        sealed class WsSubscribedMessage
        {
            public string type;
            public string channel;
            public int revision;
            public PresenceMemberDto[] members;
        }

        [Serializable]
        sealed class PresenceMemberDto
        {
            public string user_id;
        }
    }
}
