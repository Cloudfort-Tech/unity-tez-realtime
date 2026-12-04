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

        [Tooltip("Realtime transport. Udp: raw datagrams to Host:Port (native platforms). WebSocket: same datagrams tunnelled through a TezBridge over TCP — required for WebGL/browser builds.")]
        [SerializeField] private TezProtocol protocol = TezProtocol.Udp;

        [Tooltip("TezBridge endpoint used with the WebSocket protocol (ws:// or wss:// URL, path /tez).")]
        [SerializeField] private string wsUrl = "wss://tez.cloudfort.ir/tez";

        [Tooltip("Optional room joined automatically right after connect.")]
        public string AutoJoinRoom = "lobby";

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
            if (protocol == TezProtocol.Udp)
            {
                Debug.LogError("[Tez] WebGL cannot open raw UDP sockets — switch the Tez Manager protocol to WebSocket (browsers need the TezBridge tunnel) and set the bridge URL.");
                return null;
            }
#endif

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
            Client = new TezClient(config);
            ClientCreated?.Invoke(Client);
            Client.Connect();
            return Client;
        }

        /// <summary>Tear down the current client (fires its Disconnected event on the next pump).</summary>
        public void Disconnect()
        {
            Client?.Dispose();
            Client = null;
        }
    }
}
