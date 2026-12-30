using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Tez.Protocol;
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

        enum SubscriptionState : byte
        {
            /// <summary>To be sent once a connection is ready.</summary>
            Wanted,
            /// <summary>Authenticating, or sent and not confirmed yet.</summary>
            Pending,
            Confirmed,
        }

        // Every channel the game wants; survives reconnects.
        readonly Dictionary<string, SubscriptionState> _subscriptions = new Dictionary<string, SubscriptionState>();
        readonly object _stateLock = new object(); // guards _subscriptions, _reconnecting and _reconnectAttempts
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
        volatile int _session; // bumped by Disconnect, so a reconnect loop from before it ends
        volatile string _socketId;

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

        /// <summary>
        /// The WebSocket connection closed (clean or unexpected). With
        /// AutoReconnect on, a new Connected event follows once it is back,
        /// and all channels are subscribed again.
        /// </summary>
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

        /// <summary>
        /// Open the WebSocket and start receiving. The task completes after
        /// the first attempt; if that fails, ErrorReceived fires and, with
        /// AutoReconnect on, further attempts follow in the background.
        /// </summary>
        public async Task Connect()
        {
            lock (_stateLock)
            {
                if (_connected || _reconnecting)
                {
                    Log("Already connected or connecting");
                    return;
                }
                _reconnecting = true; // covers this attempt too
                _reconnectAttempts = 0;
            }
            _disposing = false;

            string error = await TryOpen();
            lock (_stateLock) _reconnecting = false;
            if (error != null && !_disposing)
            {
                LogError($"Connection failed: {error}");
                _mainThreadCallbacks.Enqueue(() =>
                    ErrorReceived?.Invoke(new TezChannelsErrorEventArgs("connect_failed", error, null)));
                TriggerReconnect();
            }
            else if (error == null && !_connected)
            {
                TriggerReconnect(); // lost again while _reconnecting was still set
            }
        }

        /// <summary>
        /// Close the WebSocket and forget all subscriptions. Does not trigger
        /// reconnection. Disconnected fires on the next Pump.
        /// </summary>
        public void Disconnect()
        {
            if (_disposing) return;
            _disposing = true;
            _session++;
            _connected = false;
            _socketId = null;
            lock (_stateLock)
            {
                _reconnecting = false;
                _subscriptions.Clear();
            }

            var ws = _ws;
            _ws = null;
            if (ws != null)
            {
                try
                {
                    if (ws.State == WebSocketState.Open)
                    {
                        ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "client disconnect",
                            CancellationToken.None).Wait(TimeSpan.FromSeconds(1));
                    }
                }
                catch { }
            }
            // After the close frame: cancelling a pending receive aborts the socket.
            _cts?.Cancel();
            try { ws?.Dispose(); } catch { }

            // Frames of the closed connection are of no use any more.
            while (_mainThreadCallbacks.TryDequeue(out _)) { }
            _mainThreadCallbacks.Enqueue(() =>
            {
                _presenceMembers.Clear();
                Disconnected?.Invoke(new TezChannelsDisconnectedEventArgs("client disconnect"));
            });
            Log("Disconnected");
        }

        /// <summary>Disconnect; the Disconnected event fires before this returns.</summary>
        public void Dispose()
        {
            Disconnect();
            Pump();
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
        /// auth provider is called automatically to obtain a grant. Without a
        /// ready connection the channel is remembered and subscribed as soon
        /// as there is one, and again after every reconnect, until
        /// <see cref="Unsubscribe"/> or <see cref="Disconnect"/>.
        /// </summary>
        public async Task Subscribe(string channel)
        {
            string socketId = IsConnected ? _socketId : null;
            lock (_stateLock)
            {
                if (_subscriptions.TryGetValue(channel, out var state) && state != SubscriptionState.Wanted)
                {
                    Log($"Already subscribed to {channel}");
                    return;
                }
                _subscriptions[channel] = string.IsNullOrEmpty(socketId)
                    ? SubscriptionState.Wanted
                    : SubscriptionState.Pending;
            }
            if (string.IsNullOrEmpty(socketId))
            {
                Log($"Will subscribe to {channel} once connected");
                return;
            }

            string grant = null;
            if (channel.StartsWith("private-", StringComparison.Ordinal) || channel.StartsWith("presence-", StringComparison.Ordinal))
            {
                string authResponse = null;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        authResponse = await AuthenticateChannel(channel, socketId);
                    }
                    catch (Exception e)
                    {
                        LogError($"Auth provider failed for {channel}: {e.Message}");
                    }
                    if (!StillWanted(channel, socketId)) return;
                    if (authResponse != null) break;

                    if (attempt < 2)
                    {
                        Log($"Auth attempt {attempt + 1} failed for {channel}, retrying in 2s...");
                        await Task.Delay(2000);
                        if (!StillWanted(channel, socketId)) return;
                    }
                }

                if (authResponse == null)
                {
                    LogError($"Channel auth failed for {channel} after 3 attempts");
                    FailSubscription(channel, "auth_failed", "Channel authentication failed");
                    return;
                }

                grant = ExtractGrant(authResponse);
                if (string.IsNullOrEmpty(grant))
                {
                    LogError($"No grant in the auth response for {channel}");
                    FailSubscription(channel, "invalid_auth", "Invalid auth response from server");
                    return;
                }
            }

            var frame = new Dictionary<string, object> { ["v"] = 1, ["type"] = "subscribe", ["channel"] = channel };
            if (grant != null) frame["auth"] = grant;
            Send(frame);
        }

        /// <summary>
        /// Whether a subscription begun on the given connection should go on.
        /// If not, it was cancelled, or the next welcome starts it over.
        /// </summary>
        bool StillWanted(string channel, string socketId)
        {
            lock (_stateLock)
            {
                return _socketId == socketId && _subscriptions.TryGetValue(channel, out var state)
                    && state == SubscriptionState.Pending;
            }
        }

        /// <summary>Drop the channel, so a later Subscribe call tries again, and report why.</summary>
        void FailSubscription(string channel, string code, string message)
        {
            lock (_stateLock) _subscriptions.Remove(channel);
            _mainThreadCallbacks.Enqueue(() =>
                ErrorReceived?.Invoke(new TezChannelsErrorEventArgs(code, message, channel)));
        }

        /// <summary>Unsubscribe from a channel.</summary>
        public Task Unsubscribe(string channel)
        {
            bool sent;
            lock (_stateLock)
            {
                sent = _subscriptions.TryGetValue(channel, out var state) && state != SubscriptionState.Wanted;
                _subscriptions.Remove(channel);
            }
            _presenceMembers.Remove(channel);
            if (sent && IsConnected)
            {
                Send(new Dictionary<string, object> { ["v"] = 1, ["type"] = "unsubscribe", ["channel"] = channel });
            }
            return Task.CompletedTask;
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

        async Task<string> AuthenticateChannel(string channel, string socketId)
        {
            if (_authProvider != null)
            {
                return await _authProvider(channel, socketId);
            }

            if (string.IsNullOrEmpty(_config.BroadcastingAuthUrl))
            {
                LogError("No auth provider and no BroadcastingAuthUrl configured");
                return null;
            }

            string body = TezJson.Serialize(new Dictionary<string, object>
            {
                ["channel_name"] = channel,
                ["socket_id"] = socketId,
            });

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
            return TezJson.GetField(json, "auth") ?? TezJson.GetField(json, "grant");
        }

        // ── WebSocket receive loop ────────────────────────────────────

        /// <summary>Dial once and start receiving. Returns the error, or null on success.</summary>
        async Task<string> TryOpen()
        {
            var ws = new ClientWebSocket();
            var cts = new CancellationTokenSource();
            try
            {
                _cts?.Cancel();
                _cts?.Dispose();
                _ws?.Dispose();
                _cts = cts;
                _ws = ws;
                _socketId = null;

                Log("Connecting...");
                await ws.ConnectAsync(new Uri(_config.Endpoint), cts.Token);
                if (_disposing)
                {
                    ws.Dispose();
                    return "disconnected while connecting";
                }

                _connected = true;
                Log("WebSocket connected, waiting for welcome...");
                _ = ReceiveLoop(ws, cts.Token);
                return null;
            }
            catch (Exception e)
            {
                ws.Dispose();
                return e.Message;
            }
        }

        async Task ReceiveLoop(ClientWebSocket ws, CancellationToken ct)
        {
            var buffer = new byte[16384];
            string reason = "connection lost";

            try
            {
                using (var frame = new MemoryStream())
                {
                    while (ws.State == WebSocketState.Open)
                    {
                        // Decode only the whole message: a character may span two reads.
                        frame.SetLength(0);
                        WebSocketReceiveResult result;
                        do
                        {
                            result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                            frame.Write(buffer, 0, result.Count);
                        } while (!result.EndOfMessage);

                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            reason = "closed by server";
                            break;
                        }

                        string message = Encoding.UTF8.GetString(frame.GetBuffer(), 0, (int)frame.Length);
                        _mainThreadCallbacks.Enqueue(() =>
                        {
                            if (_ws == ws) HandleMessage(message);
                        });
                    }
                }
            }
            catch (Exception e)
            {
                reason = $"connection lost: {e.Message}";
            }

            if (_disposing || _ws != ws) return; // closed locally, or already replaced
            Log(reason);
            _connected = false;
            _socketId = null;
            lock (_stateLock)
            {
                foreach (string channel in new List<string>(_subscriptions.Keys))
                    _subscriptions[channel] = SubscriptionState.Wanted;
            }
            _mainThreadCallbacks.Enqueue(() =>
                Disconnected?.Invoke(new TezChannelsDisconnectedEventArgs(reason)));
            TriggerReconnect();
        }

        // ── reconnection ──────────────────────────────────────────────

        void TriggerReconnect()
        {
            lock (_stateLock)
            {
                if (!_config.AutoReconnect || _reconnecting || _disposing) return;
                _reconnecting = true;
            }
            _ = ReconnectAsync();
        }

        async Task ReconnectAsync()
        {
            int session = _session;
            while (session == _session)
            {
                int attempt;
                lock (_stateLock)
                {
                    // The count restarts with the next welcome, not with the bare
                    // connection, so a server that accepts and hangs up is not hammered.
                    if (_reconnectAttempts >= _config.MaxReconnectAttempts) break;
                    attempt = ++_reconnectAttempts;
                }

                float delay = Math.Min(
                    _config.ReconnectBaseDelaySec * Mathf.Pow(2, attempt - 1),
                    _config.ReconnectMaxDelaySec);

                Log($"Reconnecting in {delay:F1}s (attempt {attempt}/{_config.MaxReconnectAttempts})...");
                await Task.Delay(TimeSpan.FromSeconds(delay));
                if (session != _session) return;

                string error = await TryOpen();
                if (error == null)
                {
                    lock (_stateLock) _reconnecting = false;
                    // Lost again before the flag was cleared: that loss found it set.
                    if (!_connected) TriggerReconnect();
                    return; // the welcome subscribes the channels again
                }
                if (session != _session) return;
                LogError($"Reconnect attempt {attempt} failed: {error}");
            }

            if (session != _session) return;
            lock (_stateLock) _reconnecting = false;
            LogError($"Reconnection failed after {_config.MaxReconnectAttempts} attempts");
            _mainThreadCallbacks.Enqueue(() =>
                Disconnected?.Invoke(new TezChannelsDisconnectedEventArgs("reconnect failed")));
        }

        /// <summary>Send every remembered channel on a connection that just became ready.</summary>
        void SubscribeWanted()
        {
            var channels = new List<string>();
            lock (_stateLock)
            {
                foreach (var entry in _subscriptions)
                    if (entry.Value == SubscriptionState.Wanted) channels.Add(entry.Key);
            }
            foreach (string channel in channels)
                _ = Subscribe(channel);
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
                        lock (_stateLock) _reconnectAttempts = 0;
                        _socketId = msg.socket_id;
                        Log($"Connected with socket_id: {_socketId}");
                        Connected?.Invoke(new TezChannelsConnectedEventArgs(_socketId));
                        SubscribeWanted();
                        break;

                    case "ping":
                        Send(new Dictionary<string, object> { ["v"] = 1, ["type"] = "pong" });
                        break;

                    case "pong":
                        break;

                    case "subscribed":
                    {
                        lock (_stateLock)
                        {
                            if (string.IsNullOrEmpty(msg.channel) || !_subscriptions.ContainsKey(msg.channel))
                                break; // unsubscribed in the meantime
                            _subscriptions[msg.channel] = SubscriptionState.Confirmed;
                        }
                        Log($"Subscription confirmed for {msg.channel}");
                        Subscribed?.Invoke(new TezChannelsSubscribedEventArgs(msg.channel));
                        if (msg.channel.StartsWith("presence-", StringComparison.Ordinal))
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
                            joined ? TezJson.GetField(message, "user_info") : null,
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
                        string eventData = TezJson.GetField(message, "data");
                        DispatchEvent(msg.channel, msg.@event, eventData);
                        break;
                    }

                    case "error":
                        LogError($"Server error: code={msg.code ?? "unknown"}, message={msg.message ?? "none"}");
                        lock (_stateLock)
                        {
                            // Rejected: forget it, so a later Subscribe call tries again.
                            if (!string.IsNullOrEmpty(msg.channel)
                                && _subscriptions.TryGetValue(msg.channel, out var state)
                                && state == SubscriptionState.Pending)
                                _subscriptions.Remove(msg.channel);
                        }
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
                && handlers.TryGetValue(eventName ?? "", out var callback))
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
                && altHandlers.TryGetValue(eventName ?? "", out var altCallback))
            {
                altCallback?.Invoke(data);
            }
        }

        // ── send helpers ──────────────────────────────────────────────

        /// <summary>Send one frame. Failures are logged; the receive loop handles the loss.</summary>
        void Send(Dictionary<string, object> frame)
        {
            var ws = _ws;
            if (ws == null || ws.State != WebSocketState.Open)
            {
                LogError($"Cannot send {frame["type"]}: WebSocket not open");
                return;
            }

            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(TezJson.Serialize(frame));
                lock (_sendLock)
                {
                    ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text,
                        true, CancellationToken.None).GetAwaiter().GetResult();
                }
                // Never log the frame itself: subscribe frames carry grants.
                frame.TryGetValue("channel", out object channel);
                Log($"Sent {frame["type"]} {channel}");
            }
            catch (Exception e)
            {
                LogError($"Send failed: {e.Message}");
            }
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
