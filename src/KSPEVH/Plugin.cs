using KSPEVH.History;
using KSPEVH.Http;
using KSPEVH.Mqtt;
using KSPEVH.Portraits;
using UnityEngine;

namespace KSPEVH
{
    /// <summary>
    /// KSPEVH (KSPExternalVesselHistory) entry point.
    ///
    /// Captures vessel and kerbal history events from KSP's GameEvents
    /// API, persists them as append-only JSONL journals, and exposes
    /// them over MQTT (live event stream + retained snapshots) and
    /// HTTP (queryable indexed history).
    ///
    /// Companion to:
    ///   * KSPBridge - real-time vessel telemetry over MQTT
    ///   * KSPEVU    - vessel geometry export over HTTP+MQTT
    ///
    /// All three share the broker, the Vessel.id / persistentId
    /// correlation fields, and the "publish data, let consumers
    /// compose it" design ethos.
    ///
    /// Lifecycle: KSPAddon Startup.Instantly + once=true means a single
    /// instance is created very early in the game's lifecycle.
    /// DontDestroyOnLoad in Awake keeps it alive across all scene
    /// transitions, which matches KSPBridge's "always-on telemetry
    /// daemon" model.
    /// </summary>
    [KSPAddon(KSPAddon.Startup.Instantly, true)]
    public class KSPEVHPlugin : MonoBehaviour
    {
        /// <summary>Human-readable plugin version. Update on each release.</summary>
        public const string Version = "0.2.0";

        /// <summary>
        /// Prefix used in every log line this plugin emits, so they are
        /// easy to grep for in Player.log among the hundreds of other
        /// sources.
        /// </summary>
        public const string LogPrefix = "[KSPEVH]";

        // Cached settings, populated in Start().
        private Settings _settings;

        // The persistent journal store. Owns the JSONL files +
        // snapshot JSON files + index.json on disk.
        private JournalStore _store;

        // Hooks into KSP's GameEvents. Each hook calls _store.Append
        // and _bridge.Publish for the new event.
        private EventTracker _tracker;

        // The MQTT bridge. Created in Start, disposed in OnDestroy.
        private MqttBridge _bridge;

        // The HTTP server that serves journals and indices to external
        // consumers.
        private HistoryServer _server;

        // Captures kerbal portraits from the Flight scene's portrait gallery
        // and writes them to disk for the HTTP /portrait.png route.
        private PortraitCapture _portraits;

        /// <summary>
        /// Awake runs once immediately after the MonoBehaviour is
        /// created, before any Start() calls. Right place to register
        /// DontDestroyOnLoad so the object survives scene changes.
        /// </summary>
        public void Awake()
        {
            DontDestroyOnLoad(this);
            Debug.Log($"{LogPrefix} plugin loaded, version {Version}");
        }

        /// <summary>
        /// Start runs once after Awake. We defer settings loading and
        /// subsystem initialisation to here so any KSP systems we depend
        /// on (ConfigNode parsing, filesystem APIs) are fully ready.
        /// </summary>
        public void Start()
        {
            _settings = Settings.Load();
            Debug.Log(
                $"{LogPrefix} broker = {_settings.BrokerHost}:{_settings.BrokerPort}, " +
                $"prefix = {_settings.TopicPrefix}, http_port = {_settings.HttpPort}, " +
                $"data_dir = {_settings.DataDir}");

            // Storage layer first — both the MQTT publishes and the
            // HTTP responses read from here, so nothing else can come
            // up until the on-disk journal layout is initialised.
            _store = new JournalStore(_settings);
            _store.EnsureLayout();

            _bridge = new MqttBridge(_settings);
            _bridge.Start();

            _server = new HistoryServer(_settings, _store);
            _server.MqttConnectionProbe = () => _bridge?.IsConnected ?? false;
            _server.Start();

            _tracker = new EventTracker(_settings, _store, _bridge, _server);
            _tracker.RegisterHooks();

            _portraits = new PortraitCapture(_settings, _store);
        }

        /// <summary>
        /// Polled per frame by Unity. We use this to drive
        /// <see cref="PortraitCapture"/>, which throttles itself internally —
        /// real work happens at most once every few seconds.
        /// </summary>
        public void Update()
        {
            _portraits?.Tick(Time.deltaTime);
        }

        /// <summary>
        /// Called by Unity when this MonoBehaviour is being destroyed.
        /// With DontDestroyOnLoad this only happens on game shutdown,
        /// giving us a chance to unhook events, close the HTTP listener,
        /// publish a final "offline" status, and close the MQTT
        /// connection cleanly.
        /// </summary>
        public void OnDestroy()
        {
            _tracker?.UnregisterHooks();
            _tracker = null;

            _portraits = null;

            _server?.Stop();
            _server = null;

            _bridge?.Dispose();
            _bridge = null;

            _store?.Flush();
            _store = null;
        }
    }
}
