using System;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace KSPEVH
{
    /// <summary>
    /// Plugin settings loaded from <c>GameData/KSPEVH/Settings.cfg</c>.
    ///
    /// Uses KSP's built-in <see cref="ConfigNode"/> parser. The loader
    /// is forgiving: missing file, missing root node, or missing
    /// individual fields all fall back to safe defaults rather than
    /// throwing. A misconfigured settings file should never prevent
    /// the plugin from loading.
    /// </summary>
    public class Settings
    {
        /// <summary>Hostname or IP of the MQTT broker.</summary>
        public string BrokerHost { get; set; } = "localhost";

        /// <summary>MQTT TCP port (not WebSocket).</summary>
        public int BrokerPort { get; set; } = 1883;

        /// <summary>
        /// Prefix prepended to every published topic. Defaults to
        /// <c>ksp/history</c> so a consumer can do
        /// <c>ksp/history/#</c> to subscribe to everything from
        /// this mod.
        /// </summary>
        public string TopicPrefix { get; set; } = "ksp/history";

        /// <summary>MQTT client identifier; must be unique on the broker.</summary>
        public string ClientId { get; set; } = "kspevh";

        /// <summary>
        /// HTTP listener port for the queryable history endpoint.
        /// Default 8091 — one above KSPEVU's 8090 so they don't
        /// collide if both mods are installed.
        /// </summary>
        public int HttpPort { get; set; } = 8091;

        /// <summary>
        /// Directory under which JSONL journals and snapshot files
        /// are written. Resolved relative to the plugin's GameData
        /// folder if the configured value is not absolute.
        /// </summary>
        public string DataDir { get; set; } = "data";

        /// <summary>
        /// Number of most-recent events kept in the
        /// <c>{prefix}/.../recent</c> retained MQTT topic per
        /// entity. Late subscribers see this many recent events
        /// without needing to fetch the full HTTP timeline. The
        /// JSONL on-disk log is unaffected — it always holds
        /// every event ever captured.
        /// </summary>
        public int RecentEventsCount { get; set; } = 50;

        /// <summary>
        /// Locate, parse, and return Settings.cfg. On any failure
        /// path the caller still receives a fully-defaulted Settings
        /// object so the rest of the plugin can run.
        /// </summary>
        public static Settings Load()
        {
            var s = new Settings();

            // The DLL lives at GameData/KSPEVH/Plugins/KSPEVH.dll, so
            // Settings.cfg sits one directory up from the DLL.
            string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "";
            string modDir = Path.GetDirectoryName(dllDir) ?? dllDir;
            string configPath = Path.Combine(modDir, "Settings.cfg");

            if (!File.Exists(configPath))
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} Settings.cfg not found at " +
                    $"'{configPath}', using built-in defaults");
                s.ResolveDataDir(modDir);
                return s;
            }

            try
            {
                ConfigNode root = ConfigNode.Load(configPath);
                if (root == null)
                {
                    Debug.LogWarning(
                        $"{KSPEVHPlugin.LogPrefix} ConfigNode.Load returned null " +
                        $"for '{configPath}', using defaults");
                    s.ResolveDataDir(modDir);
                    return s;
                }

                // Prefer the explicitly-named child node, but tolerate
                // a settings file written without the wrapping node.
                ConfigNode node = root.GetNode("KSPEVH") ?? root;

                if (node.HasValue("broker_host"))
                    s.BrokerHost = node.GetValue("broker_host");

                if (node.HasValue("broker_port") &&
                    int.TryParse(node.GetValue("broker_port"), out int bport))
                    s.BrokerPort = bport;

                if (node.HasValue("topic_prefix"))
                    s.TopicPrefix = node.GetValue("topic_prefix");

                if (node.HasValue("client_id"))
                    s.ClientId = node.GetValue("client_id");

                if (node.HasValue("http_port") &&
                    int.TryParse(node.GetValue("http_port"), out int hport))
                    s.HttpPort = hport;

                if (node.HasValue("data_dir"))
                    s.DataDir = node.GetValue("data_dir");

                if (node.HasValue("recent_events_count") &&
                    int.TryParse(node.GetValue("recent_events_count"), out int rec))
                    s.RecentEventsCount = rec;
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVHPlugin.LogPrefix} failed to parse Settings.cfg " +
                    $"at '{configPath}': {ex.Message}");
            }

            s.ResolveDataDir(modDir);
            return s;
        }

        /// <summary>
        /// Turn a relative <see cref="DataDir"/> into an absolute path
        /// rooted at the plugin's GameData/KSPEVH folder. Absolute
        /// paths are left alone.
        /// </summary>
        private void ResolveDataDir(string modDir)
        {
            if (!Path.IsPathRooted(DataDir))
                DataDir = Path.Combine(modDir, DataDir);
        }
    }
}
