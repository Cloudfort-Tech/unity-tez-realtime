using System;
using System.Threading.Tasks;
using UnityEngine;

namespace Tez.Channels
{
    /// <summary>
    /// Optional Unity integration for <see cref="TezChannelsClient"/>: owns
    /// the client's lifecycle, pumps it once per frame, and exposes it to
    /// game code. Games not using a MonoBehaviour flow can construct a
    /// <see cref="TezChannelsClient"/> directly instead.
    ///
    /// Usage: add to a scene (or a bootstrap prefab), configure the endpoint,
    /// subscribe to <see cref="ClientCreated"/> or poll <see cref="Client"/>,
    /// then call <c>Client.Subscribe</c> / <c>Client.OnEvent</c> etc.
    /// </summary>
    [AddComponentMenu("Tez/Tez Channels Manager")]
    public sealed class TezChannelsManager : MonoBehaviour
    {
        static TezChannelsManager _instance;

        public static TezChannelsManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    var go = new GameObject("TezChannelsManager");
                    _instance = go.AddComponent<TezChannelsManager>();
                }
                return _instance;
            }
        }

        [Header("Channels")]
        [Tooltip("Full WebSocket URL including API key, e.g. wss://tez.example.com/v1/channels/ws?key=appkey")]
        public string Endpoint;

        [Tooltip("HTTP endpoint for channel auth grants (private/presence channels).")]
        public string BroadcastingAuthUrl;

        [Header("Behavior")]
        public bool ConnectOnStart = true;

        public bool DontDestroyOnSceneLoad = true;

        public bool DebugLogs;

        /// <summary>
        /// Optional custom auth provider. Given (channel_name, socket_id),
        /// return the raw JSON response containing a "grant" field. When null,
        /// the client uses an HTTP POST to <see cref="BroadcastingAuthUrl"/>.
        /// </summary>
        [NonSerialized]
        public Func<string, string, Task<string>> AuthProvider;

        /// <summary>Live client (null before the first Connect). Re-created on Connect.</summary>
        public TezChannelsClient Client { get; private set; }

        /// <summary>Fires whenever a new client is created, before its events start flowing.</summary>
        public event Action<TezChannelsClient> ClientCreated;

        void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }
            _instance = this;
            if (DontDestroyOnSceneLoad)
            {
                DontDestroyOnLoad(gameObject);
            }
        }

        void Start()
        {
            if (ConnectOnStart && Client == null && !string.IsNullOrEmpty(Endpoint))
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
            if (_instance == this)
            {
                _instance = null;
            }
            Client?.Dispose();
            Client = null;
        }

        /// <summary>Create a fresh channels client and start connecting. Any previous client is disposed first.</summary>
        public TezChannelsClient Connect()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            Debug.LogError("[TezChannels] WebGL builds are not supported: this SDK needs System.Net sockets, which browsers do not offer. Use the Tez JS SDK in the page instead.");
            return null;
#else
            if (Client != null)
            {
                Client.Dispose();
                Client = null;
            }

            var config = new TezChannelsConfig
            {
                Endpoint = Endpoint,
                BroadcastingAuthUrl = BroadcastingAuthUrl,
                DebugLogs = DebugLogs,
            };

            Client = new TezChannelsClient(config, AuthProvider);
            ClientCreated?.Invoke(Client);
            _ = Client.Connect();
            return Client;
#endif
        }

        /// <summary>Tear down the current client.</summary>
        public void Disconnect()
        {
            Client?.Dispose();
            Client = null;
        }
    }
}
