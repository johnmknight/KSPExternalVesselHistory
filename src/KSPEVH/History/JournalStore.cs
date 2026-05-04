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
            string path = JsonlPathForVesselIn(saveFold