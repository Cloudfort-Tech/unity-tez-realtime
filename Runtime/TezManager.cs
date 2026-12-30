using UnityEngine;

namespace Tez
{
    /// <summary>
    /// Optional Unity integration for <see cref="TezClient"/>: owns the
    /// client's lifecycle, pumps it once per frame, and exposes it to game
    /// code. Games not using a MonoBehaviour flow (or with their own update
    /// loop, e.g. custom VR render pipelines) can construct a
    /// <see cref="TezClient"/> directly instead.
    ///
    /// Usage: add to a scene (or a bootstrap prefab), configure the endpoint,
    /// subscribe to <see cref="ClientCreated"/> or poll <see cref="Client"/>,
    /// then read <c>Client.World</c>, call <c>Client.SendInput</c>, etc.
    /// </summary>
    [AddComponentMenu("Tez/Tez Manager")]
    public sealed class TezManager : MonoBehaviour
    {
        public static TezManager Instance { get; private set; }

        [Header("Server")]
        [Tooltip("Tez engine host (IP or hostname).")]
        public string Host = "127.0.0.1";

        [Tooltip("Tez engine UDP port (default engine bind is 9000).")]
        public int Port = 9000;

        [Tooltip("Realtime transport. Udp: raw datagrams to Host:Port (needs UDP to be reachable). WebSocket: same datagrams tunnelled through a TezBridge over TCP, for networks that block UDP. WebGL is not supported by either.")]
        [SerializeField] private TezProtocol protocol = TezProtocol.Udp;

        [Tooltip("TezBridge endpoint used with the WebSocket protocol (ws:// or wss:// URL, path /tez).")]
        [SerializeField] private string wsUrl = "wss://tez.cloudfort.ir/tez";

        [Tooltip("Optional room joined automatically right after connect.")]
        public string AutoJoinRoom = "lobby";

        [Tooltip("Base64 handshake token, needed when the server runs with an auth key. For tests only: production tokens expire, so fetch one from your backend and set TezManager.Token before Connect. Never put the auth key itself in a build.")]
        [SerializeField] private string tokenBase64 = "";

        /// <summary>
        /// Handshake token for the next <see cref="Connect"/>, usually fetched
        /// from your backend. Overrides the Inspector value; null uses that,
        /// or the open dev-mode token when it is empty.
        /// </summary>
        public byte[] Token { get; set; }

        [Header("Behavior")]
        public bool ConnectOnStart = true;

        public bool DontDestroyOnSceneLoad;

        public bool DebugLogs;

        /// <summary>Live client (null before the first Connect). Re-created on Reconnect.</summary>
        public TezClient Client { get; private set; }

        /// <summary>Fires whenever a new client is created, before its events start flowing.</summary>
        public event System.Action<TezClient> ClientCreated;

        void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            if (DontDestroyOnSceneLoad)
            {
                DontDestroyOnLoad(gameObject);
            }
        }

        void Start()
        {
            // Game code may have connected already (e.g. during its own
            // Start) — never discard a live client it created.
            if (ConnectOnStart && Client == null)
            {
                Connect();
            }
        }

        void Update()
        {
            Client?.Pump();
        }

        void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
            Client?.Dispose();
            Client = null;
        }

        /// <summary>Create a fresh client and start connecting. Any previous client is disposed first.</summary>
        public TezClient Connect()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            Debug.LogError("[Tez] WebGL builds are not supported: this SDK needs threads and System.Net sockets, which browsers do not offer. Use the Tez JS SDK in the page instead.");
            return null;
#else

            if (Client != null)
            {
                Client.Dispose();
                Client = null;
            }

            var config = new TezClientConfig
            {
                Host = Host,
                Port = Port,
                Protocol = protocol,
                WsUrl = wsUrl,
                Room = string.IsNullOrEmpty(AutoJoinRoom) ? null : AutoJoinRoom,
                DebugLogs = DebugLogs,
            };
            byte[] token = Token;
            if (token == null && !string.IsNullOrWhiteSpace(tokenBase64))
            {
                try
                {
                    token = System.Convert.FromBase64String(tokenBase64.Trim());
                }
                catch (System.FormatException)
                {
                    Debug.LogError("[Tez] The Tez Manager token is not valid base64; it was ignored.");
                }
            }
            if (token != null)
            {
                config.Token = token;
            }
            Client = new TezClient(config);
            ClientCreated?.Invoke(Client);
            Client.Connect();
            return Client;
#endif
        }

        /// <summary>Tear down the current client (its Disconnected event fires before this returns).</summary>
        public void Disconnect()
        {
            Client?.Dispose();
            Client = null;
        }
    }
}
