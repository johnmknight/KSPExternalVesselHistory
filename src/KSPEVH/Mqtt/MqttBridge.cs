using System;
using System.Text;
using KSPEVH.History;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Extensions.ManagedClient;
using MQTTnet.Protocol;
using Newtonsoft.Json;
using UnityEngine;

namespace KSPEVH.Mqtt
{
    /// <summary>
    /// Owns the MQTT connection. Mirrors KSPBridge's MqttBridge.cs
    /// pattern (ManagedMqttClient, LWT-on-disconnect, auto-reconnect)
    /// so administrators see consistent behaviour across the three
    /// mods sharing a broker.
    ///
    /// Topic shape (under <see cref="Settings.TopicPrefix"/>, default
    /// <c>ksp/history</c>):
    /// <list type="bullet">
    ///   <item><c>{prefix}/event</c> — streaming, NOT retained, one
    ///     message per event-as-it-happens.</item>
    ///   <item><c>{prefix}/vessel/&lt;pid&gt;/snapshot</c> — retained,
    ///     small, current-state summary for a vessel.</item>
    ///   <item><c>{prefix}/vessel/&lt;pid&gt;/recent</c> — retained,
    ///     last N events for the vessel.</item>
    ///   <item><c>{prefix}/kerbal/&lt;name&gt;/snapshot</c> — retained,
    ///     current-state summary for a kerbal.</item>
    ///   <item><c>{prefix}/kerbal/&lt;name&gt;/recent</c> — retained,
    ///     last N events for the kerbal.</item>
    ///   <item><c>{prefix}/_bridge/status</c> — retained, online flag
    ///     + plugin version, with LWT firing on unclean disconnect.</item>
    /// </list>
    /// </summary>
    public class MqttBridge : IDisposable
    {
        private const string StatusSubTopic = "_bridge/status";
        private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan ShutdownBudget = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan FlushBudget = TimeSpan.FromMilliseconds(150);

        private readonly Settings _settings;
        private IManagedMqttClient _client;
        private bool _disposed;

        public MqttBridge(Settings settings)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        }

        /// <summary>Full topic path for the bridge's own status messages.</summary>
        public string StatusTopic => $"{_settings.TopicPrefix}/{StatusSubTopic}";

        /// <summary>True once <see cref="Start"/> has run successfully.</summary>
        public bool IsStarted => _client != null && _client.IsStarted;

        /// <summary>True if the underlying client currently has a live connection.</summary>
        public bool IsConnected => _client != null && _client.IsConnected;

        /// <summary>
        /// Initialise + start the managed client. After this returns
        /// the client keeps trying to reach the broker in the
        /// background; callers should not block on a connection.
        /// </summary>
        public void Start()
        {
            if (_client != null)
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} MqttBridge.Start called but client already exists");
                return;
            }

            var factory = new MqttFactory();
            _client = factory.CreateManagedMqttClient();

            byte[] offlinePayload = Encoding.UTF8.GetBytes(BuildStatusPayload(online: false));

            var clientOptions = new MqttClientOptionsBuilder()
                .WithTcpServer(_settings.BrokerHost, _settings.BrokerPort)
                .WithClientId(_settings.ClientId)
                .WithCleanSession(true)
                .WithKeepAlivePeriod(KeepAlive)
                .WithWillTopic(StatusTopic)
                .WithWillPayload(offlinePayload)
                .WithWillRetain(true)
                .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build();

            var managedOptions = new ManagedMqttClientOptionsBuilder()
                .WithClientOptions(clientOptions)
                .WithAutoReconnectDelay(ReconnectDelay)
                .Build();

            _client.ConnectedAsync += e =>
            {
                Debug.Log(
                    $"{KSPEVHPlugin.LogPrefix} MQTT connected to " +
                    $"{_settings.BrokerHost}:{_settings.BrokerPort}");
                EnqueueStatus(online: true);
                return System.Threading.Tasks.Task.CompletedTask;
            };

            _client.DisconnectedAsync += e =>
            {
                Debug.LogWarning($"{KSPEVHPlugin.LogPrefix} MQTT disconnected: {e.Reason}");
                return System.Threading.Tasks.Task.CompletedTask;
            };

            _client.ConnectingFailedAsync += e =>
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} MQTT connect failed: " +
                    $"{e.Exception?.Message ?? "unknown"}");
                return System.Threading.Tasks.Task.CompletedTask;
            };

            try
            {
                _client.StartAsync(managedOptions).GetAwaiter().GetResult();
                Debug.Log(
                    $"{KSPEVHPlugin.LogPrefix} MQTT bridge started, target = " +
                    $"{_settings.BrokerHost}:{_settings.BrokerPort}");
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVHPlugin.LogPrefix} MQTT bridge failed to start: {ex.Message}");
            }
        }

        /// <summary>
        /// Publish an <see cref="EventEntry"/> as a streaming
        /// (non-retained) message on the <c>/event</c> sub-topic.
        /// Use <see cref="PublishVesselSnapshot"/> /
        /// <see cref="PublishKerbalSnapshot"/> for the retained
        /// per-entity topics.
        /// </summary>
        public void PublishEvent(EventEntry entry)
        {
            if (_client == null || entry == null) return;
            string json = JsonConvert.SerializeObject(entry, Formatting.None);
            Publish("event", json, retain: false);
        }

        /// <summary>
        /// Publish a retained vessel snapshot to
        /// <c>{prefix}/vessel/&lt;pid&gt;/snapshot</c>. Subscribers
        /// joining mid-flight see this immediately; absence of a
        /// recent message means the vessel is unknown.
        /// </summary>
        public void PublishVesselSnapshot(string vesselPid, object snapshot)
        {
            if (_client == null || string.IsNullOrEmpty(vesselPid)) return;
            string json = JsonConvert.SerializeObject(snapshot, Formatting.None);
            Publish($"vessel/{vesselPid}/snapshot", json, retain: true);
        }

        /// <summary>Publish retained recent-events buffer for a vessel.</summary>
        public void PublishVesselRecent(string vesselPid, object recent)
        {
            if (_client == null || string.IsNullOrEmpty(vesselPid)) return;
            string json = JsonConvert.SerializeObject(recent, Formatting.None);
            Publish($"vessel/{vesselPid}/recent", json, retain: true);
        }

        /// <summary>Publish retained kerbal snapshot.</summary>
        public void PublishKerbalSnapshot(string kerbalName, object snapshot)
        {
            if (_client == null || string.IsNullOrEmpty(kerbalName)) return;
            string json = JsonConvert.SerializeObject(snapshot, Formatting.None);
            Publish($"kerbal/{Uri.EscapeDataString(kerbalName)}/snapshot", json, retain: true);
        }

        /// <summary>Publish retained kerbal recent-events buffer.</summary>
        public void PublishKerbalRecent(string kerbalName, object recent)
        {
            if (_client == null || string.IsNullOrEmpty(kerbalName)) return;
            string json = JsonConvert.SerializeObject(recent, Formatting.None);
            Publish($"kerbal/{Uri.EscapeDataString(kerbalName)}/recent", json, retain: true);
        }

        /// <summary>
        /// Generic publish entry-point. Topic is appended to the
        /// configured <see cref="Settings.TopicPrefix"/>.
        /// </summary>
        public void Publish(string subTopic, string jsonPayload, bool retain = false)
        {
            if (_client == null) return;

            string fullTopic = $"{_settings.TopicPrefix}/{subTopic}";
            var msg = new MqttApplicationMessageBuilder()
                .WithTopic(fullTopic)
                .WithPayload(Encoding.UTF8.GetBytes(jsonPayload))
                .WithRetainFlag(retain)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build();

            _ = _client.EnqueueAsync(msg);
        }

        // --------------------------------------------------------------

        private string BuildStatusPayload(bool online)
        {
            long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string onlineStr = online ? "true" : "false";
            return $"{{\"online\":{onlineStr},\"version\":\"{KSPEVHPlugin.Version}\",\"ts\":{ts}}}";
        }

        private void EnqueueStatus(bool online)
        {
            if (_client == null) return;

            var msg = new MqttApplicationMessageBuilder()
                .WithTopic(StatusTopic)
                .WithPayload(Encoding.UTF8.GetBytes(BuildStatusPayload(online)))
                .WithRetainFlag(true)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build();

            _ = _client.EnqueueAsync(msg);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_client == null) return;

            var client = _client;
            _client = null;

            try
            {
                EnqueueStatus(online: false);
                var stopTask = System.Threading.Tasks.Task.Run(async () =>
                {
                    await System.Threading.Tasks.Task.Delay(FlushBudget).ConfigureAwait(false);
                    await client.StopAsync().ConfigureAwait(false);
                });

                if (stopTask.Wait(ShutdownBudget))
                {
                    Debug.Log($"{KSPEVHPlugin.LogPrefix} MQTT bridge stopped cleanly");
                }
                else
                {
                    Debug.LogWarning(
                        $"{KSPEVHPlugin.LogPrefix} MQTT stop exceeded {ShutdownBudget.TotalMilliseconds}ms budget, " +
                        "abandoning clean shutdown (LWT will fire)");
                }
            }
            catch (Exception ex)
            {
                var inner = (ex as AggregateException)?.InnerException ?? ex;
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} error during MQTT shutdown: " +
                    $"{inner.GetType().Name}: {inner.Message}");
            }
        }
    }
}
