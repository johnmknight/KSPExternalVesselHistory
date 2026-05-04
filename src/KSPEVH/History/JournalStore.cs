using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace KSPEVH.History
{
    /// <summary>
    /// Owns the on-disk journal layout. Append-only JSONL event logs
    /// per vessel and per kerbal, plus small snapshot JSON files for
    /// quick "current state" lookups, plus a master index.json.
    ///
    /// Per-save physical separation. Each KSP save's data lives under
    /// <c>data/saves/&lt;HighLogic.SaveFolder&gt;/</c>. Different saves
    /// never share files, even when vessel pids or kerbal names overlap.
    ///
    /// <para>Layout:</para>
    /// <code>
    ///   data/saves/&lt;save&gt;/
    ///     index.json                  vessels[], kerbals[], branches[], currentBranch
    ///     vessels/
    ///       &lt;pid&gt;.json              snapshot
    ///       &lt;pid&gt;.events.jsonl     append-only vessel-state log + transition events
    ///     kerbals/
    ///       &lt;name&gt;.json             snapshot
    ///       &lt;name&gt;.events.jsonl    append-only crew-only log + transition events
    /// </code>
    ///
    /// <para>Branching:</para> Each event carries a <c>branch</c> field. Branch 0
    /// is the original timeline. The plugin bumps the branch on every reload
    /// (quickload, revert, save load) via <see cref="BumpBranch"/>, plus a
    /// UT-rollback heuristic backstop in <see cref="Append"/>. Snapshots only
    /// reflect events on <c>currentBranch</c>; older-branch events live forever
    /// in the JSONL files but are filtered out of "current state" projections.
    ///
    /// <para>Filing:</para> <see cref="EventEntry.category"/> dictates which
    /// logs receive the event:
    /// <list type="bullet">
    ///   <item><c>"vessel"</c> → vessel JSONL only.</item>
    ///   <item><c>"crew"</c> → kerbal JSONL only (per name in <c>entry.crew</c>).</item>
    ///   <item><c>"transition"</c> → both, with identical content.</item>
    /// </list>
    /// Crew-history bookkeeping (<c>VesselSnapshot.crewHistory</c>,
    /// <c>KerbalSnapshot.vesselsServed</c>) updates on transition events.
    ///
    /// All public methods are safe to call from the Unity main thread.
    /// </summary>
    public class JournalStore
    {
        private const string SavesSubdir = "saves";
        private const string LegacySaveFolder = "_premigration";
        private const double UtRollbackEpsilonSeconds = 5.0;

        private readonly Settings _settings;

        // Set by SwitchSave; null until the player loads a save.
        private string _currentSave;
        // Tracked per active save while in-memory; persisted to index.json.
        private int _currentBranch;
        private double _lastSeenUt;

        // Recent-events ring buffers (in-memory, cleared on save switch / branch bump).
        private readonly Dictionary<string, Queue<EventEntry>> _vesselRecent =
            new Dictionary<string, Queue<EventEntry>>();
        private readonly Dictionary<string, Queue<EventEntry>> _kerbalRecent =
            new Dictionary<string, Queue<EventEntry>>();

        public JournalStore(Settings settings)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        }

        // --------------------------------------------------------------------
        // Path resolution
        // --------------------------------------------------------------------

        /// <summary>Root directory for all saves' data.</summary>
        public string DataRoot => _settings.DataDir;

        /// <summary>Root holding per-save subdirectories.</summary>
        public string SavesRoot => Path.Combine(DataRoot, SavesSubdir);

        /// <summary>Active save's directory, or null if no save is loaded yet.</summary>
        public string CurrentSaveDir => string.IsNullOrEmpty(_currentSave)
            ? null : Path.Combine(SavesRoot, _currentSave);

        public string VesselsDir => CurrentSaveDir == null ? null : Path.Combine(CurrentSaveDir, "vessels");
        public string KerbalsDir => CurrentSaveDir == null ? null : Path.Combine(CurrentSaveDir, "kerbals");
        public string IndexPath  => CurrentSaveDir == null ? null : Path.Combine(CurrentSaveDir, "index.json");

        /// <summary>Active save name (raw HighLogic.SaveFolder), or null if none loaded.</summary>
        public string CurrentSave => _currentSave;

        /// <summary>Active branch within the active save.</summary>
        public int CurrentBranch => _currentBranch;

        // Per-save path helpers used by HistoryServer's save-scoped routes.
        public string SaveDirOf(string saveFolder) =>
            string.IsNullOrEmpty(saveFolder) ? null : Path.Combine(SavesRoot, saveFolder);
        public string VesselsDirOf(string saveFolder) =>
            saveFolder == null ? null : Path.Combine(SaveDirOf(saveFolder), "vessels");
        public string KerbalsDirOf(string saveFolder) =>
            saveFolder == null ? null : Path.Combine(SaveDirOf(saveFolder), "kerbals");
        public string IndexPathOf(string saveFolder) =>
            saveFolder == null ? null : Path.Combine(SaveDirOf(saveFolder), "index.json");

        // --------------------------------------------------------------------
        // Lifecycle
        // --------------------------------------------------------------------

        /// <summary>
        /// One-time setup at plugin start: ensure SavesRoot exists and migrate
        /// any pre-save-aware flat layout. Called from
        /// <see cref="KSPEVHPlugin.Start"/>. Does NOT select a save — call
        /// <see cref="SwitchSave"/> when the player loads one.
        /// </summary>
        public void EnsureLayout()
        {
            try
            {
                Directory.CreateDirectory(DataRoot);
                Directory.CreateDirectory(SavesRoot);
                MigrateLegacyLayout();
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVHPlugin.LogPrefix} JournalStore.EnsureLayout failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Switch to a save. Creates the save's directory and index.json
        /// if missing, loads the persisted branch state into memory, and
        /// clears the recent-events ring buffers (since they belong to the
        /// previous save).
        /// </summary>
        public void SwitchSave(string saveFolder)
        {
            if (string.IsNullOrEmpty(saveFolder))
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} SwitchSave called with empty save folder; ignored");
                return;
            }
            if (saveFolder == _currentSave) return;

            _currentSave = saveFolder;
            _vesselRecent.Clear();
            _kerbalRecent.Clear();
            _lastSeenUt = 0.0;

            try
            {
                Directory.CreateDirectory(CurrentSaveDir);
                Directory.CreateDirectory(VesselsDir);
                Directory.CreateDirectory(KerbalsDir);

                IndexFile idx = LoadIndex(_currentSave);
                if (idx == null)
                {
                    idx = new IndexFile
                    {
                        currentBranch = 0,
                        branches = new List<BranchRecord>
                        {
                            new BranchRecord
                            {
                                id = 0,
                                startedAt = DateTime.UtcNow.ToString("o"),
                                reason = "initial",
                            },
                        },
                        lastUpdatedTs = DateTime.UtcNow.ToString("o"),
                    };
                    SaveIndex(_currentSave, idx);
                }
                _currentBranch = idx.currentBranch;

                Debug.Log(
                    $"{KSPEVHPlugin.LogPrefix} Switched to save '{_currentSave}' " +
                    $"(currentBranch={_currentBranch})");
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVHPlugin.LogPrefix} SwitchSave('{saveFolder}') failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Increment the active save's branch counter and append a
        /// <see cref="BranchRecord"/> describing the boundary. Called from
        /// <see cref="EventTracker"/> on <c>onGameStateLoad</c> and from
        /// <see cref="Append"/>'s UT-rollback backstop.
        /// </summary>
        public void BumpBranch(string reason)
        {
            if (string.IsNullOrEmpty(_currentSave))
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} BumpBranch called with no active save; ignored");
                return;
            }

            try
            {
                IndexFile idx = LoadIndex(_currentSave) ?? new IndexFile();
                idx.currentBranch = idx.currentBranch + 1;
                if (idx.branches == null) idx.branches = new List<BranchRecord>();
                idx.branches.Add(new BranchRecord
                {
                    id = idx.currentBranch,
                    startedAt = DateTime.UtcNow.ToString("o"),
                    reason = reason ?? "unknown",
                });
                idx.lastUpdatedTs = DateTime.UtcNow.ToString("o");
                SaveIndex(_currentSave, idx);

                _currentBranch = idx.currentBranch;
                _lastSeenUt = 0.0;
                _vesselRecent.Clear();
                _kerbalRecent.Clear();

                Debug.Log(
                    $"{KSPEVHPlugin.LogPrefix} Branch incremented to {_currentBranch} " +
                    $"(reason={reason}) on save '{_currentSave}'");
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVHPlugin.LogPrefix} BumpBranch failed: {ex.Message}");
            }
        }

        /// <summary>List every save we have data for (top-level dirs under SavesRoot).</summary>
        public List<string> ListSaves()
        {
            var result = new List<string>();
            if (!Directory.Exists(SavesRoot)) return result;
            foreach (var dir in Directory.EnumerateDirectories(SavesRoot))
                result.Add(Path.GetFileName(dir));
            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        // --------------------------------------------------------------------
        // Append (the hot path)
        // --------------------------------------------------------------------

        /// <summary>
        /// Persist a single event. Routes based on
        /// <see cref="EventEntry.category"/>; updates the appropriate snapshot(s)
        /// and crew-history bookkeeping; tags entry with current branch; runs
        /// the UT-rollback backstop.
        /// </summary>
        public void Append(EventEntry entry)
        {
            if (entry == null) return;
            if (string.IsNullOrEmpty(_currentSave))
            {
                // No save context yet — events fired before SwitchSave just
                // get dropped. (Main menu hooks should not fire vessel events
                // anyway.)
                return;
            }

            try
            {
                // UT rollback backstop. If we see UT go backward by more than
                // the epsilon, infer a missed reload boundary.
                if (_lastSeenUt > 0.0 &&
                    entry.ut < _lastSeenUt - UtRollbackEpsilonSeconds)
                {
                    Debug.LogWarning(
                        $"{KSPEVHPlugin.LogPrefix} UT rollback detected " +
                        $"(seen={_lastSeenUt:F1}, new={entry.ut:F1}); inferring branch boundary");
                    BumpBranch("ut_rollback_inferred");
                }

                entry.branch = _currentBranch;
                if (string.IsNullOrEmpty(entry.category))
                    entry.category = InferCategoryFromType(entry.type);

                _lastSeenUt = Math.Max(_lastSeenUt, entry.ut);

                // Stamp branch's startedAtUt the first time we see a UT for it.
                EnsureBranchStartUt(entry.ut);

                string line = JsonAdapter.Serialize(entry);

                bool fileVessel = entry.category == "vessel" || entry.category == "transition";
                bool fileCrew   = entry.category == "crew"   || entry.category == "transition";

                if (fileVessel && !string.IsNullOrEmpty(entry.vesselPid))
                {
                    AppendJsonl(JsonlPathForVessel(entry.vesselPid), line);
                    UpdateRecent(_vesselRecent, entry.vesselPid, entry);
                    WriteVesselSnapshot(entry);
                }

                // Kerbal-side handling. Two passes:
                //   1. If category lets us file to crew logs (crew or transition),
                //      append the event line and update the recent buffer.
                //   2. ALWAYS update the kerbal snapshot when crew is listed —
                //      even on pure vessel events — so kerbals appear in the
                //      index the moment their ship is observed, not only when
                //      they EVA. Snapshot updates do NOT duplicate event data
                //      into kerbal JSONLs; only the snapshot file changes.
                if (entry.crew != null)
                {
                    foreach (string name in entry.crew)
                    {
                        if (string.IsNullOrEmpty(name)) continue;
                        if (fileCrew)
                        {
                            AppendJsonl(JsonlPathForKerbal(name), line);
                            UpdateRecent(_kerbalRecent, name, entry);
                        }
                        WriteKerbalSnapshot(name, entry);
                    }
                }

                // Crew-history bookkeeping:
                //   * Transition events open or close crewHistory / vesselsServed
                //     entries based on event type (handled in UpdateCrewHistory).
                //   * Pure vessel-state events with crew aboard ensure an OPEN
                //     entry exists for each crew member on this vessel
                //     (idempotent — leaves existing open entries alone). This
                //     captures kerbals who were already aboard on save load.
                if (entry.category == "transition")
                {
                    UpdateCrewHistory(entry);
                }
                else if (entry.category == "vessel" &&
                         !string.IsNullOrEmpty(entry.vesselPid) &&
                         entry.crew != null)
                {
                    foreach (string name in entry.crew)
                    {
                        if (string.IsNullOrEmpty(name)) continue;
                        OpenCrewHistory(entry.vesselPid, name, entry.ut);
                        OpenVesselServed(name, entry.vesselPid, entry.ut);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVHPlugin.LogPrefix} JournalStore.Append failed: {ex.Message}");
            }
        }

        /// <summary>Force any buffered writes to disk. Currently a no-op.</summary>
        public void Flush() { /* synchronous writes */ }

        // --------------------------------------------------------------------
        // Recent-events buffers (used by MqttBridge)
        // --------------------------------------------------------------------

        public IReadOnlyCollection<EventEntry> GetVesselRecent(string pid)
        {
            return _vesselRecent.TryGetValue(pid ?? "", out var q)
                ? (IReadOnlyCollection<EventEntry>)q.ToArray()
                : Array.Empty<EventEntry>();
        }

        public IReadOnlyCollection<EventEntry> GetKerbalRecent(string name)
        {
            return _kerbalRecent.TryGetValue(name ?? "", out var q)
                ? (IReadOnlyCollection<EventEntry>)q.ToArray()
                : Array.Empty<EventEntry>();
        }

        // --------------------------------------------------------------------
        // Query API (HistoryServer routes call into these). All accept an
        // optional saveFolder so HTTP routes can address any save, not just
        // the active one. Default = current save.
        // --------------------------------------------------------------------

        public List<VesselSummary> ListVessels(string saveFolder = null)
        {
            var list = new List<VesselSummary>();
            string dir = VesselsDirOf(saveFolder ?? _currentSave);
            if (dir == null || !Directory.Exists(dir)) return list;
            foreach (var path in Directory.EnumerateFiles(dir, "*.json"))
            {
                try
                {
                    string json = File.ReadAllText(path);
                    var snap = JsonAdapter.FromDict<VesselSnapshot>(Json.Deserialize(json) as Dictionary<string, object>);
                    if (snap == null) continue;
                    string name = null;
                    if (snap.data != null && snap.data.TryGetValue("name", out var n))
                        name = n?.ToString();
                    list.Add(new VesselSummary
                    {
                        vesselPid = snap.vesselPid,
                        name = name,
                        lastEventUt = snap.lastEventUt,
                        lastEventType = snap.lastEventType,
                        lastEventTs = snap.lastEventTs,
                        eventCount = CountEventLines(JsonlPathForVesselIn(saveFolder ?? _currentSave, snap.vesselPid)),
                    });
                }
                catch (Exception ex)
                {
                    Debug.LogWarning(
                        $"{KSPEVHPlugin.LogPrefix} ListVessels: skipped '{path}' " +
                        $"({ex.GetType().Name}: {ex.Message})");
                }
            }
            list.Sort((a, b) => b.lastEventUt.CompareTo(a.lastEventUt));
            return list;
        }

        public List<KerbalSummary> ListKerbals(string saveFolder = null)
        {
            var list = new List<KerbalSummary>();
            string dir = KerbalsDirOf(saveFolder ?? _currentSave);
            if (dir == null || !Directory.Exists(dir)) return list;
            foreach (var path in Directory.EnumerateFiles(dir, "*.json"))
            {
                try
                {
                    string json = File.ReadAllText(path);
                    var snap = JsonAdapter.FromDict<KerbalSnapshot>(Json.Deserialize(json) as Dictionary<string, object>);
                    if (snap == null) continue;
                    list.Add(new KerbalSummary
                    {
                        name = snap.name,
                        lastEventUt = snap.lastEventUt,
                        lastEventType = snap.lastEventType,
                        lastEventTs = snap.lastEventTs,
                        lastVesselPid = snap.lastVesselPid,
                        eventCount = CountEventLines(JsonlPathForKerbalIn(saveFolder ?? _currentSave, snap.name)),
                    });
                }
                catch (Exception ex)
                {
                    Debug.LogWarning(
                        $"{KSPEVHPlugin.LogPrefix} ListKerbals: skipped '{path}' " +
                        $"({ex.GetType().Name}: {ex.Message})");
                }
            }
            list.Sort((a, b) => b.lastEventUt.CompareTo(a.lastEventUt));
            return list;
        }

        public string ReadVesselSnapshotJson(string pid, string saveFolder = null)
        {
            if (string.IsNullOrEmpty(pid)) return null;
            string dir = VesselsDirOf(saveFolder ?? _currentSave);
            if (dir == null) return null;
            string path = Path.Combine(dir, SafeFileName(pid) + ".json");
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }

        public string ReadKerbalSnapshotJson(string name, string saveFolder = null)
        {
            if (string.IsNullOrEmpty(name)) return null;
            string dir = KerbalsDirOf(saveFolder ?? _currentSave);
            if (dir == null) return null;
            string path = Path.Combine(dir, SafeFileName(name) + ".json");
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }

        /// <summary>Where a captured kerbal portrait PNG would live for this kerbal.
        /// Returns the path even if the file doesn't exist yet — caller decides whether to serve a fallback.</summary>
        public string GetKerbalPortraitPath(string name, string saveFolder = null)
        {
            if (string.IsNullOrEmpty(name)) return null;
            string dir = KerbalsDirOf(saveFolder ?? _currentSave);
            if (dir == null) return null;
            return Path.Combine(dir, "portraits", SafeFileName(name) + ".png");
        }

        /// <summary>Same as <see cref="GetKerbalPortraitPath"/> but also creates the parent
        /// directory. Used by the portrait-capture writer.</summary>
        public string EnsureKerbalPortraitDir(string saveFolder = null)
        {
            string dir = KerbalsDirOf(saveFolder ?? _currentSave);
            if (dir == null) return null;
            string portraits = Path.Combine(dir, "portraits");
            try { Directory.CreateDirectory(portraits); } catch { }
            return portraits;
        }

        /// <summary>Sanitised filename for the portrait of the given kerbal. Public so
        /// PortraitCapture can build paths consistently without re-implementing SafeFileName.</summary>
        public static string PortraitFileName(string name) => SafeFileName(name) + ".png";

        public string GetVesselEventsPath(string pid, string saveFolder = null)
        {
            if (string.IsNullOrEmpty(pid)) return null;
            string path = JsonlPathForVesselIn(saveFolder ?? _currentSave, pid);
            return path != null && File.Exists(path) ? path : null;
        }

        public string GetKerbalEventsPath(string name, string saveFolder = null)
        {
            if (string.IsNullOrEmpty(name)) return null;
            string path = JsonlPathForKerbalIn(saveFolder ?? _currentSave, name);
            return path != null && File.Exists(path) ? path : null;
        }

        public List<EventEntry> ReadVesselEvents(string pid, int lastN, string saveFolder = null, int? branchFilter = null)
        {
            return TailJsonl(GetVesselEventsPath(pid, saveFolder), lastN, branchFilter);
        }

        public List<EventEntry> ReadKerbalEvents(string name, int lastN, string saveFolder = null, int? branchFilter = null)
        {
            return TailJsonl(GetKerbalEventsPath(name, saveFolder), lastN, branchFilter);
        }

        public JournalStats GetStats(string saveFolder = null)
        {
            string vd = VesselsDirOf(saveFolder ?? _currentSave);
            string kd = KerbalsDirOf(saveFolder ?? _currentSave);
            return new JournalStats
            {
                vesselsTracked = (vd != null && Directory.Exists(vd))
                    ? Directory.GetFiles(vd, "*.json").Length : 0,
                kerbalsTracked = (kd != null && Directory.Exists(kd))
                    ? Directory.GetFiles(kd, "*.json").Length : 0,
            };
        }

        public IndexFile ReadIndex(string saveFolder = null)
        {
            return LoadIndex(saveFolder ?? _currentSave);
        }

        /// <summary>
        /// Server-side join: for a kerbal, return events from their own log
        /// interleaved with events from each vessel they served on, scoped
        /// to the UT range when they were aboard, all sorted by UT. Filtered
        /// to a single branch (default = current).
        /// </summary>
        public List<EventEntry> ReadKerbalFullCareer(string name, string saveFolder = null, int? branchFilter = null)
        {
            saveFolder = saveFolder ?? _currentSave;
            int branch = branchFilter ?? _currentBranch;
            var combined = new List<EventEntry>();

            // Kerbal's own events.
            string kerbalLog = GetKerbalEventsPath(name, saveFolder);
            if (kerbalLog != null)
            {
                foreach (var line in File.ReadAllLines(kerbalLog))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var e = JsonAdapter.FromDict<EventEntry>(Json.Deserialize(line) as Dictionary<string, object>);
                    if (e != null && e.branch == branch) combined.Add(e);
                }
            }

            // Vessel slices from this kerbal's vesselsServed. Snapshot is the
            // source of truth for the join key.
            string snapJson = ReadKerbalSnapshotJson(name, saveFolder);
            if (snapJson != null)
            {
                var snap = JsonAdapter.FromDict<KerbalSnapshot>(Json.Deserialize(snapJson) as Dictionary<string, object>);
                if (snap?.vesselsServed != null)
                {
                    foreach (var served in snap.vesselsServed)
                    {
                        string vlog = GetVesselEventsPath(served.vesselPid, saveFolder);
                        if (vlog == null) continue;
                        double from = served.fromUt;
                        double to = served.toUt ?? double.PositiveInfinity;
                        foreach (var line in File.ReadAllLines(vlog))
                        {
                            if (string.IsNullOrWhiteSpace(line)) continue;
                            var e = JsonAdapter.FromDict<EventEntry>(Json.Deserialize(line) as Dictionary<string, object>);
                            if (e == null) continue;
                            if (e.branch != branch) continue;
                            if (e.ut < from || e.ut > to) continue;
                            combined.Add(e);
                        }
                    }
                }
            }

            combined.Sort((a, b) => a.ut.CompareTo(b.ut));
            return combined;
        }

        public string ToJson(object value, bool indented = true)
        {
            return Json.Serialize(JsonAdapter.ToSerializable(value));
        }

        // --------------------------------------------------------------------
        // Internals
        // --------------------------------------------------------------------

        // Map event type → category when EventTracker forgot to set it.
        // EventTracker should always set category explicitly; this is a backstop.
        private static string InferCategoryFromType(string type)
        {
            if (string.IsNullOrEmpty(type)) return "vessel";
            if (type == EventTypes.KerbalBoarded
             || type == EventTypes.KerbalEva
             || type == EventTypes.KerbalTransferred
             || type == EventTypes.KerbalDied
             || type == EventTypes.KerbalRecovered) return "transition";
            if (type.StartsWith("kerbal_")) return "crew";
            return "vessel";
        }

        private string JsonlPathForVessel(string pid) =>
            JsonlPathForVesselIn(_currentSave, pid);
        private string JsonlPathForKerbal(string name) =>
            JsonlPathForKerbalIn(_currentSave, name);

        private string JsonlPathForVesselIn(string saveFolder, string pid)
        {
            string dir = VesselsDirOf(saveFolder);
            return dir == null ? null : Path.Combine(dir, SafeFileName(pid ?? "") + ".events.jsonl");
        }

        private string JsonlPathForKerbalIn(string saveFolder, string name)
        {
            string dir = KerbalsDirOf(saveFolder);
            return dir == null ? null : Path.Combine(dir, SafeFileName(name ?? "") + ".events.jsonl");
        }

        private void AppendJsonl(string path, string line)
        {
            if (string.IsNullOrEmpty(path)) return;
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
            string path = Path.Combine(VesselsDir, SafeFileName(entry.vesselPid) + ".json");
            VesselSnapshot snap = File.Exists(path)
                ? JsonAdapter.FromDict<VesselSnapshot>(Json.Deserialize(File.ReadAllText(path)) as Dictionary<string, object>) ?? new VesselSnapshot()
                : new VesselSnapshot();

            snap.vesselPid = entry.vesselPid;
            snap.vesselPersistentId = entry.vesselPersistentId;
            snap.lastEventUt = entry.ut;
            snap.lastEventType = entry.type;
            snap.lastEventTs = entry.realTs;
            snap.crew = new List<string>(entry.crew ?? new List<string>());
            snap.eventCount = _vesselRecent.TryGetValue(entry.vesselPid, out var q) ? q.Count : snap.eventCount;
            snap.data = new Dictionary<string, object>(entry.data ?? new Dictionary<string, object>());
            snap.branchAtLastEvent = entry.branch;
            if (snap.crewHistory == null) snap.crewHistory = new List<CrewHistoryEntry>();

            File.WriteAllText(path, Json.Serialize(JsonAdapter.ToSerializable(snap)));
        }

        private void WriteKerbalSnapshot(string name, EventEntry entry)
        {
            string path = Path.Combine(KerbalsDir, SafeFileName(name) + ".json");
            KerbalSnapshot snap = File.Exists(path)
                ? JsonAdapter.FromDict<KerbalSnapshot>(Json.Deserialize(File.ReadAllText(path)) as Dictionary<string, object>) ?? new KerbalSnapshot()
                : new KerbalSnapshot();

            snap.name = name;
            snap.lastEventUt = entry.ut;
            snap.lastEventType = entry.type;
            snap.lastEventTs = entry.realTs;
            snap.lastVesselPid = entry.vesselPid;
            snap.eventCount = _kerbalRecent.TryGetValue(name, out var q) ? q.Count : snap.eventCount;
            snap.data = new Dictionary<string, object>(entry.data ?? new Dictionary<string, object>());
            snap.branchAtLastEvent = entry.branch;
            if (snap.vesselsServed == null) snap.vesselsServed = new List<VesselServedEntry>();

            File.WriteAllText(path, Json.Serialize(JsonAdapter.ToSerializable(snap)));
        }

        // Maintain crewHistory + vesselsServed on transition events.
        // - KerbalBoarded: open new entries on both sides for this kerbal/vessel
        // - KerbalEva / KerbalTransferred / KerbalDied / KerbalRecovered:
        //   close any open entries for the affected kerbal on this vessel
        // - VesselDestroyed / VesselCrashed / VesselRecovered (handled in
        //   EventTracker as transitions when crew aboard): close all open
        //   entries for the vessel
        private void UpdateCrewHistory(EventEntry entry)
        {
            if (entry == null) return;
            string reason = ReasonForTransition(entry.type);

            if (entry.type == EventTypes.KerbalBoarded)
            {
                foreach (string name in entry.crew ?? new List<string>())
                {
                    if (string.IsNullOrEmpty(name)) continue;
                    OpenCrewHistory(entry.vesselPid, name, entry.ut);
                    OpenVesselServed(name, entry.vesselPid, entry.ut);
                }
                return;
            }

            // Closing transitions (eva, transfer, die, recover, vessel destroy/crash)
            if (entry.crew != null && entry.crew.Count > 0)
            {
                foreach (string name in entry.crew)
                {
                    if (string.IsNullOrEmpty(name)) continue;
                    CloseCrewHistory(entry.vesselPid, name, entry.ut, reason);
                    CloseVesselServed(name, entry.vesselPid, entry.ut, reason);
                }
            }
            else
            {
                // Vessel-wide close (no specific crew listed): close every open
                // entry on this vessel and mirror on each affected kerbal.
                CloseAllCrewHistoryForVessel(entry.vesselPid, entry.ut, reason);
            }
        }

        private static string ReasonForTransition(string type)
        {
            if (type == EventTypes.KerbalEva) return "eva";
            if (type == EventTypes.KerbalTransferred) return "transferred";
            if (type == EventTypes.KerbalDied) return "died";
            if (type == EventTypes.KerbalRecovered) return "recovered";
            if (type == EventTypes.VesselDestroyed) return "destroyed";
            if (type == EventTypes.VesselCrashed) return "crashed";
            if (type == EventTypes.VesselRecovered) return "recovered";
            return "unknown";
        }

        private void OpenCrewHistory(string pid, string name, double ut)
        {
            if (string.IsNullOrEmpty(pid) || string.IsNullOrEmpty(name)) return;
            string path = Path.Combine(VesselsDir, SafeFileName(pid) + ".json");
            if (!File.Exists(path)) return;
            var snap = JsonAdapter.FromDict<VesselSnapshot>(
                Json.Deserialize(File.ReadAllText(path)) as Dictionary<string, object>);
            if (snap == null) return;
            if (snap.crewHistory == null) snap.crewHistory = new List<CrewHistoryEntry>();
            // Avoid duplicate-open: if the same kerbal already has an open entry,
            // leave it.
            foreach (var c in snap.crewHistory)
                if (c.name == name && c.toUt == null) return;
            snap.crewHistory.Add(new CrewHistoryEntry
            {
                name = name,
                fromUt = ut,
                toUt = null,
            });
            File.WriteAllText(path, Json.Serialize(JsonAdapter.ToSerializable(snap)));
        }

        private void CloseCrewHistory(string pid, string name, double ut, string reason)
        {
            if (string.IsNullOrEmpty(pid) || string.IsNullOrEmpty(name)) return;
            string path = Path.Combine(VesselsDir, SafeFileName(pid) + ".json");
            if (!File.Exists(path)) return;
            var snap = JsonAdapter.FromDict<VesselSnapshot>(
                Json.Deserialize(File.ReadAllText(path)) as Dictionary<string, object>);
            if (snap?.crewHistory == null) return;
            bool changed = false;
            foreach (var c in snap.crewHistory)
            {
                if (c.name == name && c.toUt == null)
                {
                    c.toUt = ut;
                    c.reason = reason;
                    changed = true;
                }
            }
            if (changed)
                File.WriteAllText(path, Json.Serialize(JsonAdapter.ToSerializable(snap)));
        }

        private void CloseAllCrewHistoryForVessel(string pid, double ut, string reason)
        {
            if (string.IsNullOrEmpty(pid)) return;
            string path = Path.Combine(VesselsDir, SafeFileName(pid) + ".json");
            if (!File.Exists(path)) return;
            var snap = JsonAdapter.FromDict<VesselSnapshot>(
                Json.Deserialize(File.ReadAllText(path)) as Dictionary<string, object>);
            if (snap?.crewHistory == null) return;
            bool changed = false;
            foreach (var c in snap.crewHistory)
            {
                if (c.toUt == null)
                {
                    c.toUt = ut;
                    c.reason = reason;
                    changed = true;
                    // mirror on the kerbal's vesselsServed
                    CloseVesselServed(c.name, pid, ut, reason);
                }
            }
            if (changed)
                File.WriteAllText(path, Json.Serialize(JsonAdapter.ToSerializable(snap)));
        }

        private void OpenVesselServed(string name, string pid, double ut)
        {
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(pid)) return;
            string path = Path.Combine(KerbalsDir, SafeFileName(name) + ".json");
            if (!File.Exists(path)) return;
            var snap = JsonAdapter.FromDict<KerbalSnapshot>(
                Json.Deserialize(File.ReadAllText(path)) as Dictionary<string, object>);
            if (snap == null) return;
            if (snap.vesselsServed == null) snap.vesselsServed = new List<VesselServedEntry>();
            foreach (var v in snap.vesselsServed)
                if (v.vesselPid == pid && v.toUt == null) return;
            snap.vesselsServed.Add(new VesselServedEntry
            {
                vesselPid = pid,
                fromUt = ut,
                toUt = null,
            });
            File.WriteAllText(path, Json.Serialize(JsonAdapter.ToSerializable(snap)));
        }

        private void CloseVesselServed(string name, string pid, double ut, string reason)
        {
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(pid)) return;
            string path = Path.Combine(KerbalsDir, SafeFileName(name) + ".json");
            if (!File.Exists(path)) return;
            var snap = JsonAdapter.FromDict<KerbalSnapshot>(
                Json.Deserialize(File.ReadAllText(path)) as Dictionary<string, object>);
            if (snap?.vesselsServed == null) return;
            bool changed = false;
            foreach (var v in snap.vesselsServed)
            {
                if (v.vesselPid == pid && v.toUt == null)
                {
                    v.toUt = ut;
                    v.reason = reason;
                    changed = true;
                }
            }
            if (changed)
                File.WriteAllText(path, Json.Serialize(JsonAdapter.ToSerializable(snap)));
        }

        // --------------------------------------------------------------------
        // index.json read/write + branch.startedAtUt fill-in
        // --------------------------------------------------------------------

        private IndexFile LoadIndex(string saveFolder)
        {
            string path = IndexPathOf(saveFolder);
            if (path == null || !File.Exists(path)) return null;
            try
            {
                return JsonAdapter.FromDict<IndexFile>(
                    Json.Deserialize(File.ReadAllText(path)) as Dictionary<string, object>);
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} LoadIndex({saveFolder}) failed: {ex.Message}");
                return null;
            }
        }

        private void SaveIndex(string saveFolder, IndexFile idx)
        {
            string path = IndexPathOf(saveFolder);
            if (path == null) return;
            File.WriteAllText(path, Json.Serialize(JsonAdapter.ToSerializable(idx)));
        }

        private void EnsureBranchStartUt(double ut)
        {
            if (string.IsNullOrEmpty(_currentSave)) return;
            try
            {
                IndexFile idx = LoadIndex(_currentSave);
                if (idx?.branches == null) return;
                bool changed = false;
                foreach (var b in idx.branches)
                {
                    if (b.id == _currentBranch && b.startedAtUt < 0.0)
                    {
                        b.startedAtUt = ut;
                        changed = true;
                        break;
                    }
                }
                if (changed) SaveIndex(_currentSave, idx);
            }
            catch
            {
                // Non-fatal — we tried to backfill UT into branch record.
            }
        }

        // --------------------------------------------------------------------
        // Migration of pre-save-aware flat layout
        // --------------------------------------------------------------------

        private void MigrateLegacyLayout()
        {
            string flatIndex = Path.Combine(DataRoot, "index.json");
            string flatVessels = Path.Combine(DataRoot, "vessels");
            string flatKerbals = Path.Combine(DataRoot, "kerbals");
            bool legacyDetected =
                File.Exists(flatIndex) || Directory.Exists(flatVessels) || Directory.Exists(flatKerbals);
            if (!legacyDetected) return;

            string dest = Path.Combine(SavesRoot, LegacySaveFolder);
            if (Directory.Exists(dest))
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} Legacy data found AND a previous _premigration " +
                    $"folder exists. Leaving the old flat data in place; resolve manually if needed.");
                return;
            }

            try
            {
                Directory.CreateDirectory(dest);
                if (File.Exists(flatIndex))
                    File.Move(flatIndex, Path.Combine(dest, "index.json"));
                if (Directory.Exists(flatVessels))
                    Directory.Move(flatVessels, Path.Combine(dest, "vessels"));
                if (Directory.Exists(flatKerbals))
                    Directory.Move(flatKerbals, Path.Combine(dest, "kerbals"));
                Debug.Log(
                    $"{KSPEVHPlugin.LogPrefix} Migrated pre-save-aware layout to " +
                    $"data/saves/{LegacySaveFolder}/");
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVHPlugin.LogPrefix} Legacy layout migration failed: {ex.Message}");
            }
        }

        // --------------------------------------------------------------------
        // Tail-read JSONL with optional branch filter
        // --------------------------------------------------------------------

        private int CountEventLines(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return 0;
            int count = 0;
            try
            {
                using (var sr = new StreamReader(path))
                    while (sr.ReadLine() != null) count++;
            }
            catch { }
            return count;
        }

        private List<EventEntry> TailJsonl(string path, int lastN, int? branchFilter)
        {
            var result = new List<EventEntry>();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return result;
            if (lastN <= 0) lastN = 50;
            try
            {
                string[] all = File.ReadAllLines(path);
                // First filter by branch if requested, then take last N.
                List<EventEntry> filtered = new List<EventEntry>();
                foreach (var line in all)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    EventEntry e = null;
                    try { e = JsonAdapter.FromDict<EventEntry>(Json.Deserialize(line) as Dictionary<string, object>); }
                    catch { continue; }
                    if (e == null) continue;
                    if (branchFilter.HasValue && e.branch != branchFilter.Value) continue;
                    filtered.Add(e);
                }
                int start = Math.Max(0, filtered.Count - lastN);
                for (int i = start; i < filtered.Count; i++) result.Add(filtered[i]);
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} TailJsonl({path}): " +
                    $"{ex.GetType().Name}: {ex.Message}");
            }
            return result;
        }

        // --------------------------------------------------------------------

        private static string SafeFileName(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "_unknown";
            var chars = raw.Select(c =>
                char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' || c == ' '
                    ? c : '_').ToArray();
            return new string(chars);
        }

        // --------------------------------------------------------------------
        // On-disk POCO shapes
        // --------------------------------------------------------------------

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

            /// <summary>Branch this snapshot reflects. Older branches' events do not update snapshots.</summary>
            public int branchAtLastEvent;

            /// <summary>
            /// Every kerbal who has ever been on this vessel, with arrival/departure UT.
            /// Open entries (toUt == null) mean "currently aboard".
            /// </summary>
            public List<CrewHistoryEntry> crewHistory = new List<CrewHistoryEntry>();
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

            /// <summary>Branch this snapshot reflects.</summary>
            public int branchAtLastEvent;

            /// <summary>Every vessel this kerbal has been on. Mirrors VesselSnapshot.crewHistory.</summary>
            public List<VesselServedEntry> vesselsServed = new List<VesselServedEntry>();
        }

        [Serializable]
        public class IndexFile
        {
            public List<string> vessels = new List<string>();
            public List<string> kerbals = new List<string>();
            public string lastUpdatedTs;

            /// <summary>Active branch id within this save.</summary>
            public int currentBranch;

            /// <summary>Append-only ledger of every branch boundary in this save.</summary>
            public List<BranchRecord> branches = new List<BranchRecord>();
        }

        [Serializable]
        public class VesselSummary
        {
            public string vesselPid;
            public string name;
            public double lastEventUt;
            public string lastEventType;
            public string lastEventTs;
            public int eventCount;
        }

        [Serializable]
        public class KerbalSummary
        {
            public string name;
            public double lastEventUt;
            public string lastEventType;
            public string lastEventTs;
            public string lastVesselPid;
            public int eventCount;
        }

        [Serializable]
        public class JournalStats
        {
            public int vesselsTracked;
            public int kerbalsTracked;
        }
    }
}
