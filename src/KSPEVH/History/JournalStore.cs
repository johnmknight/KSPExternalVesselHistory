using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using UnityEngine;

namespace KSPEVH.History
{
    /// <summary>
    /// Owns the on-disk journal layout. Append-only JSONL event logs
    /// per vessel and per kerbal, plus small snapshot JSON files for
    /// quick "current state" lookups, plus a master index.json.
    ///
    /// Layout (relative to <see cref="Settings.DataDir"/>):
    /// <code>
    ///   index.json                          master vessel + kerbal index
    ///   vessels/&lt;pid&gt;.json              vessel snapshot
    ///   vessels/&lt;pid&gt;.events.jsonl     vessel append-only log
    ///   kerbals/&lt;name&gt;.json            kerbal snapshot
    ///   kerbals/&lt;name&gt;.events.jsonl   kerbal append-only log
    /// </code>
    ///
    /// JSONL was chosen over a single big JSON for three reasons:
    /// 1. <strong>Append is constant-cost</strong>. <c>File.Append</c>
    ///    on a JSONL log adds one line; for a single big JSON we
    ///    would parse, mutate, serialise, and rewrite the whole file
    ///    on every event.
    /// 2. <strong>Streaming-friendly</strong>. Consumers of the
    ///    HTTP <c>/history.jsonl</c> endpoint can stream the log
    ///    line-by-line without buffering the whole thing.
    /// 3. <strong>Survives partial writes</strong>. If KSP crashes
    ///    mid-write, only the last (incomplete) line is corrupted;
    ///    the rest of the log is intact and parsable. With a single
    ///    big JSON the entire file is unparseable until repaired.
    ///
    /// Snapshots are still single JSON files because they are small
    /// and consumers want them as a single object — they are
    /// rewritten on every event update.
    ///
    /// All public methods are safe to call from the Unity main thread.
    /// </summary>
    public class JournalStore
    {
        private readonly Settings _settings;
        private readonly JsonSerializerSettings _jsonSettings;

        // Per-entity recent-events ring buffers. Drives the retained
        // 'recent' MQTT topic. Capped at Settings.RecentEventsCount.
        private readonly Dictionary<string, Queue<EventEntry>> _vesselRecent =
            new Dictionary<string, Queue<EventEntry>>();
        private readonly Dictionary<string, Queue<EventEntry>> _kerbalRecent =
            new Dictionary<string, Queue<EventEntry>>();

        public JournalStore(Settings settings)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));

            // Newtonsoft.Json configured for the wire conventions
            // we want: indented snapshots, compact JSONL lines, and
            // ISO 8601 dates. CamelCase contract resolver matches
            // the field names already used in EventEntry.
            _jsonSettings = new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Include,
                DateFormatHandling = DateFormatHandling.IsoDateFormat,
                DateTimeZoneHandling = DateTimeZoneHandling.Utc,
            };
        }

        /// <summary>Vessel journal directory under DataDir.</summary>
        public string VesselsDir => Path.Combine(_settings.DataDir, "vessels");

        /// <summary>Kerbal journal directory under DataDir.</summary>
        public string KerbalsDir => Path.Combine(_settings.DataDir, "kerbals");

        /// <summary>Master index file under DataDir.</summary>
        public string IndexPath => Path.Combine(_settings.DataDir, "index.json");

        /// <summary>
        /// Create the directory tree if it does not exist. Idempotent.
        /// Called from <see cref="KSPEVHPlugin.Start"/>.
        /// </summary>
        public void EnsureLayout()
        {
            try
            {
                Directory.CreateDirectory(_settings.DataDir);
                Directory.CreateDirectory(VesselsDir);
                Directory.CreateDirectory(KerbalsDir);

                if (!File.Exists(IndexPath))
                {
                    var emptyIndex = new IndexFile();
                    File.WriteAllText(IndexPath, JsonConvert.SerializeObject(emptyIndex, Formatting.Indented, _jsonSettings));
                }
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVHPlugin.LogPrefix} JournalStore.EnsureLayout failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Persist a single event. Files it under each subject's log
        /// (vessel + every named kerbal) and updates the corresponding
        /// snapshots and recent-events buffers.
        /// </summary>
        public void Append(EventEntry entry)
        {
            if (entry == null) return;

            try
            {
                // Serialise once - same line goes into every relevant
                // journal so the on-wire shape stays consistent.
                string line = JsonConvert.SerializeObject(entry, Formatting.None, _jsonSettings);

                // Vessel side. Skip when the event has no vessel
                // (some kerbal events e.g. career hire happen at KSC
                // with no vessel context).
                if (!string.IsNullOrEmpty(entry.vesselPid))
                {
                    AppendJsonl(Path.Combine(VesselsDir, SafeFileName(entry.vesselPid) + ".events.jsonl"), line);
                    UpdateRecent(_vesselRecent, entry.vesselPid, entry);
                    WriteVesselSnapshot(entry);
                }

                // Kerbal side. File the event under EVERY crew member's
                // log so per-kerbal queries work without joining
                // across vessel logs.
                if (entry.crew != null)
                {
                    foreach (string name in entry.crew)
                    {
                        if (string.IsNullOrEmpty(name)) continue;
                        AppendJsonl(Path.Combine(KerbalsDir, SafeFileName(name) + ".events.jsonl"), line);
                        UpdateRecent(_kerbalRecent, name, entry);
                        WriteKerbalSnapshot(name, entry);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVHPlugin.LogPrefix} JournalStore.Append failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Force any buffered writes to disk. KSP's File API is
        /// synchronous so this is currently a no-op, but the contract
        /// is here for a future buffered-writer optimisation.
        /// </summary>
        public void Flush()
        {
            // intentionally empty - all writes are synchronous today
        }

        /// <summary>
        /// Read the recent-events ring buffer for a vessel. Used by
        /// <see cref="Mqtt.MqttBridge"/> when publishing the
        /// retained <c>recent</c> topic.
        /// </summary>
        public IReadOnlyCollection<EventEntry> GetVesselRecent(string pid)
        {
            return _vesselRecent.TryGetValue(pid ?? "", out var q)
                ? (IReadOnlyCollection<EventEntry>)q.ToArray()
                : Array.Empty<EventEntry>();
        }

        /// <summary>Recent-events buffer for a kerbal.</summary>
        public IReadOnlyCollection<EventEntry> GetKerbalRecent(string name)
        {
            return _kerbalRecent.TryGetValue(name ?? "", out var q)
                ? (IReadOnlyCollection<EventEntry>)q.ToArray()
                : Array.Empty<EventEntry>();
        }

        // ----------------------------------------------------------------
        // Internals
        // ----------------------------------------------------------------

        private void AppendJsonl(string path, string line)
        {
            // Append a single line + LF. Use File.AppendAllText so we
            // don't keep handles open between calls — KSP can hold
            // saves open for hours and a leaked handle compounds
            // over time.
            File.AppendAllText(path, line + "\n");
        }

        private void UpdateRecent(
            Dictionary<string, Queue<EventEntry>> map,
            string key,
            EventEntry entry)
        {
            if (!map.TryGetValue(key, out var q))
            {
                q = new Queue<EventEntry>();
                map[key] = q;
            }
            q.Enqueue(entry);
            int cap = Math.Max(1, _settings.RecentEventsCount);
            while (q.Count > cap) q.Dequeue();
        }

        private void WriteVesselSnapshot(EventEntry entry)
        {
            // Snapshot file is a single JSON object summarising the
            // vessel's CURRENT state plus the last event applied. We
            // rewrite it every event so consumers always get a
            // coherent view.
            var snap = new VesselSnapshot
            {
                vesselPid = entry.vesselPid,
                vesselPersistentId = entry.vesselPersistentId,
                lastEventUt = entry.ut,
                lastEventType = entry.type,
                lastEventTs = entry.realTs,
                crew = new List<string>(entry.crew ?? new List<string>()),
                eventCount = _vesselRecent.TryGetValue(entry.vesselPid, out var q) ? q.Count : 0,
                data = new Dictionary<string, object>(entry.data ?? new Dictionary<string, object>()),
            };
            string path = Path.Combine(VesselsDir, SafeFileName(entry.vesselPid) + ".json");
            File.WriteAllText(path, JsonConvert.SerializeObject(snap, Formatting.Indented, _jsonSettings));
        }

        private void WriteKerbalSnapshot(string name, EventEntry entry)
        {
            var snap = new KerbalSnapshot
            {
                name = name,
                lastEventUt = entry.ut,
                lastEventType = entry.type,
                lastEventTs = entry.realTs,
                lastVesselPid = entry.vesselPid,
                eventCount = _kerbalRecent.TryGetValue(name, out var q) ? q.Count : 0,
                data = new Dictionary<string, object>(entry.data ?? new Dictionary<string, object>()),
            };
            string path = Path.Combine(KerbalsDir, SafeFileName(name) + ".json");
            File.WriteAllText(path, JsonConvert.SerializeObject(snap, Formatting.Indented, _jsonSettings));
        }

        // Strip filesystem-illegal chars from a key. Kerbal names are
        // user-controllable and could in principle contain anything;
        // vessel pids are Guids so they're already safe. Conservative
        // sanitiser: keep alphanumerics, dash, underscore, dot, space.
        private static string SafeFileName(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "_unknown";
            var chars = raw.Select(c =>
                char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' || c == ' '
                    ? c : '_').ToArray();
            return new string(chars);
        }

        // ----------------------------------------------------------------
        // On-disk POCO shapes (snapshot + index)
        // ----------------------------------------------------------------

        [Serializable]
        public class VesselSnapshot
        {
            public string vesselPid;
            public uint vesselPersistentId;
            public double lastEventUt;
            public string lastEventType;
            public string lastEventTs;
            public List<string> crew = new List<string>();
            public int eventCount;
            public Dictionary<string, object> data = new Dictionary<string, object>();
        }

        [Serializable]
        public class KerbalSnapshot
        {
            public string name;
            public double lastEventUt;
            public string lastEventType;
            public string lastEventTs;
            public string lastVesselPid;
            public int eventCount;
            public Dictionary<string, object> data = new Dictionary<string, object>();
        }

        [Serializable]
        public class IndexFile
        {
            public List<string> vessels = new List<string>();
            public List<string> kerbals = new List<string>();
            public string lastUpdatedTs;
        }
    }
}
