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

                // One-shot enrichment: backfill trait/experienceLevel/gender on
                // every existing kerbal snapshot from the live roster, and
                // vesselName on every existing vessel snapshot from the live
                // protoVessels list. Without these, identity fields would only
                // appear after each entity got touched by a fresh in-game event.
                // Pure rewrite-from-game-state, no game-state change.
                EnrichKerbalSnapshotsFromRoster();
                EnrichVesselSnapshotsFromGameState();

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
        /// One-shot enrichment pass: walk every kerbal snapshot file in the
        /// active save and rewrite trait / experienceLevel / gender from the
        /// live KSP roster. Lets identity fields backfill on saves whose
        /// snapshots predate the enrichment (or simply haven't seen a fresh
        /// event since the plugin was upgraded). Cheap - one roster lookup
        /// plus a JSON rewrite per snapshot file. A bad/corrupt snapshot
        /// only skips itself; the pass keeps going.
        /// </summary>
        private void EnrichKerbalSnapshotsFromRoster()
        {
            if (string.IsNullOrEmpty(_currentSave)) return;
            string dir = KerbalsDir;
            if (dir == null || !Directory.Exists(dir)) return;

            int touched = 0, skipped = 0, missing = 0;
            foreach (var path in Directory.EnumerateFiles(dir, "*.json"))
            {
                try
                {
                    string json = File.ReadAllText(path);
                    var snap = JsonAdapter.FromDict<KerbalSnapshot>(Json.Deserialize(json) as Dictionary<string, object>);
                    if (snap == null || string.IsNullOrEmpty(snap.name)) { skipped++; continue; }

                    bool changed = false;

                    var pcm = TryGetRosterMember(snap.name);
                    if (pcm != null)
                    {
                        snap.trait = pcm.trait;
                        snap.experienceLevel = pcm.experienceLevel;
                        snap.gender = pcm.gender.ToString();
                        snap.type = pcm.type.ToString();
                        snap.rosterStatus = pcm.rosterStatus.ToString();
                        changed = true;
                    }

                    // Live position - rewrite even if pcm wasn't found, since
                    // we want to clear stale "currentVesselXxx" on kerbals
                    // who left their previous ship between sessions.
                    var pos = TryGetKerbalLivePosition(snap.name);
                    if (snap.currentVesselPid != pos?.VesselPid
                        || snap.currentVesselName != pos?.VesselName
                        || snap.currentBody != pos?.BodyName
                        || snap.currentSituation != pos?.Situation)
                    {
                        snap.currentVesselPid = pos?.VesselPid;
                        snap.currentVesselName = pos?.VesselName;
                        snap.currentBody = pos?.BodyName;
                        snap.currentSituation = pos?.Situation;
                        changed = true;
                    }

                    // Geo enrichment - if the kerbal is currently on a loaded
                    // vessel, copy biome/lat/lon/altitude from that vessel's
                    // live state. Off-vessel kerbals keep whatever was last
                    // recorded, which is fine for posterity.
                    if (!string.IsNullOrEmpty(pos?.VesselPid) && FlightGlobals.Vessels != null)
                    {
                        Vessel liveVessel = null;
                        try
                        {
                            foreach (var v in FlightGlobals.Vessels)
                            {
                                if (v != null && v.id.ToString() == pos.VesselPid)
                                { liveVessel = v; break; }
                            }
                        }
                        catch { /* best-effort */ }
                        if (liveVessel != null)
                        {
                            EventEnrichment.EnrichKerbalSnapshotGeoFromVessel(snap, liveVessel);
                            changed = true;
                        }
                    }

                    // Backfill missing vesselsServed[].vesselName for any
                    // entry that was opened before the field existed. We only
                    // fill, never overwrite, so historical names captured at
                    // mission time stay accurate even if the vessel was later
                    // renamed.
                    if (snap.vesselsServed != null)
                    {
                        foreach (var v in snap.vesselsServed)
                        {
                            if (v == null) continue;
                            if (!string.IsNullOrEmpty(v.vesselName)) continue;
                            var resolved = TryGetVesselNameByPid(v.vesselPid);
                            if (!string.IsNullOrEmpty(resolved))
                            {
                                v.vesselName = resolved;
                                changed = true;
                            }
                        }
                    }

                    if (!changed)
                    {
                        // Kerbal not in current roster AND no vesselsServed
                        // entries needed backfill. Leave snapshot alone.
                        missing++;
                        continue;
                    }

                    File.WriteAllText(path, Json.Serialize(JsonAdapter.ToSerializable(snap)));
                    touched++;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning(
                        $"{KSPEVHPlugin.LogPrefix} EnrichKerbalSnapshotsFromRoster: " +
                        $"skipped '{path}' ({ex.GetType().Name}: {ex.Message})");
                    skipped++;
                }
            }

            if (touched > 0 || skipped > 0 || missing > 0)
            {
                Debug.Log(
                    $"{KSPEVHPlugin.LogPrefix} EnrichKerbalSnapshotsFromRoster: " +
                    $"touched={touched}, missing-in-roster={missing}, " +
                    $"skipped={skipped} (save='{_currentSave}')");
            }
        }

        /// <summary>
        /// One-shot enrichment pass for vessels: walk every vessel snapshot
        /// file in the active save and rewrite vesselName from the live
        /// <c>HighLogic.CurrentGame.flightState.protoVessels</c> list.
        /// Match key is persistentId (UInt32), with vesselID (Guid) as a
        /// fallback for any snapshot whose persistentId is zero (older
        /// captures). Snapshots whose vessel can't be found in protoVessels
        /// (recovered, destroyed, never observed) keep whatever vesselName
        /// they already had.
        /// </summary>
        private void EnrichVesselSnapshotsFromGameState()
        {
            if (string.IsNullOrEmpty(_currentSave)) return;
            string dir = VesselsDir;
            if (dir == null || !Directory.Exists(dir)) return;

            // Build pid/persistentId -> (name, body) lookup tables once.
            // protoVessels is the authoritative list (includes loaded +
            // unloaded). For active flights also fold in FlightGlobals.Vessels
            // because mid-session that's the freshest source.
            var nameByPersistentId = new Dictionary<uint, string>();
            var nameByPid = new Dictionary<string, string>();
            var bodyByPersistentId = new Dictionary<uint, string>();
            var bodyByPid = new Dictionary<string, string>();
            try
            {
                var game = HighLogic.CurrentGame;
                if (game?.flightState?.protoVessels != null)
                {
                    foreach (var pv in game.flightState.protoVessels)
                    {
                        if (pv == null || string.IsNullOrEmpty(pv.vesselName)) continue;
                        var pid = pv.vesselID.ToString();
                        if (pv.persistentId != 0) nameByPersistentId[pv.persistentId] = pv.vesselName;
                        if (!string.IsNullOrEmpty(pid)) nameByPid[pid] = pv.vesselName;

                        // Body lookup via the orbit snapshot's reference body.
                        try
                        {
                            if (pv.orbitSnapShot != null
                                && FlightGlobals.Bodies != null
                                && pv.orbitSnapShot.ReferenceBodyIndex >= 0
                                && pv.orbitSnapShot.ReferenceBodyIndex < FlightGlobals.Bodies.Count)
                            {
                                var body = FlightGlobals.Bodies[pv.orbitSnapShot.ReferenceBodyIndex]?.bodyName;
                                if (!string.IsNullOrEmpty(body))
                                {
                                    if (pv.persistentId != 0) bodyByPersistentId[pv.persistentId] = body;
                                    if (!string.IsNullOrEmpty(pid)) bodyByPid[pid] = body;
                                }
                            }
                        }
                        catch { /* body lookup is best-effort */ }
                    }
                }
                if (FlightGlobals.Vessels != null)
                {
                    foreach (var v in FlightGlobals.Vessels)
                    {
                        if (v == null || string.IsNullOrEmpty(v.vesselName)) continue;
                        var pid = v.id.ToString();
                        if (v.persistentId != 0) nameByPersistentId[v.persistentId] = v.vesselName;
                        if (!string.IsNullOrEmpty(pid)) nameByPid[pid] = v.vesselName;

                        // Loaded vessel exposes mainBody directly - more
                        // current than the orbit snapshot post-SOI-change.
                        var body = v.mainBody?.bodyName;
                        if (!string.IsNullOrEmpty(body))
                        {
                            if (v.persistentId != 0) bodyByPersistentId[v.persistentId] = body;
                            if (!string.IsNullOrEmpty(pid)) bodyByPid[pid] = body;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"{KSPEVHPlugin.LogPrefix} EnrichVesselSnapshotsFromGameState: " +
                    $"failed to build name index ({ex.GetType().Name}: {ex.Message})");
                return;
            }

            int touched = 0, skipped = 0;
            foreach (var path in Directory.EnumerateFiles(dir, "*.json"))
            {
                try
                {
                    string json = File.ReadAllText(path);
                    var snap = JsonAdapter.FromDict<VesselSnapshot>(Json.Deserialize(json) as Dictionary<string, object>);
                    if (snap == null) { skipped++; continue; }

                    string resolvedName = null;
                    string resolvedBody = null;
                    if (snap.vesselPersistentId != 0)
                    {
                        nameByPersistentId.TryGetValue(snap.vesselPersistentId, out resolvedName);
                        bodyByPersistentId.TryGetValue(snap.vesselPersistentId, out resolvedBody);
                    }
                    if (resolvedName == null && !string.IsNullOrEmpty(snap.vesselPid))
                        nameByPid.TryGetValue(snap.vesselPid, out resolvedName);
                    if (resolvedBody == null && !string.IsNullOrEmpty(snap.vesselPid))
                        bodyByPid.TryGetValue(snap.vesselPid, out resolvedBody);

                    bool changed = false;

                    // Name: prefer live match, fall back to legacy data["name"]
                    // for snapshots written before the top-level field existed.
                    if (!string.IsNullOrEmpty(resolvedName))
                    {
                        if (snap.vesselName != resolvedName)
                        {
                            snap.vesselName = resolvedName;
                            changed = true;
                        }
                    }
                    else if (string.IsNullOrEmpty(snap.vesselName)
                             && snap.data != null
                             && snap.data.TryGetValue("name", out var raw)
                             && raw is string s
                             && !string.IsNullOrEmpty(s))
                    {
                        snap.vesselName = s;
                        changed = true;
                    }

                    // Body: only write if we resolved one. Don't blank a
                    // previously-known body just because the vessel isn't
                    // currently in the live game state.
                    if (!string.IsNullOrEmpty(resolvedBody) && snap.currentBody != resolvedBody)
                    {
                        snap.currentBody = resolvedBody;
                        changed = true;
                    }

                    // Full live-state enrichment when the vessel IS in the
                    // current game state - covers biome/lat/lon/orbit/state.
                    Vessel liveVessel = null;
                    try
                    {
                        if (FlightGlobals.Vessels != null)
                        {
                            foreach (var v in FlightGlobals.Vessels)
                            {
                                if (v == null) continue;
                                if ((snap.vesselPersistentId != 0 && v.persistentId == snap.vesselPersistentId)
                                    || (!string.IsNullOrEmpty(snap.vesselPid) && v.id.ToString() == snap.vesselPid))
                                { liveVessel = v; break; }
                            }
                        }
                    }
                    catch { /* live-vessel scan is best-effort */ }
                    if (liveVessel != null)
                    {
                        EventEnrichment.EnrichVesselSnapshotFromLive(snap, liveVessel, EnrichmentFlags.All);
                        changed = true;
                    }

                    if (!changed) { skipped++; continue; }
                    File.WriteAllText(path, Json.Serialize(JsonAdapter.ToSerializable(snap)));
                    touched++;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning(
                        $"{KSPEVHPlugin.LogPrefix} EnrichVesselSnapshotsFromGameState: " +
                        $"skipped '{path}' ({ex.GetType().Name}: {ex.Message})");
                    skipped++;
                }
            }

            if (touched > 0 || skipped > 0)
            {
                Debug.Log(
                    $"{KSPEVHPlugin.LogPrefix} EnrichVesselSnapshotsFromGameState: " +
                    $"touched={touched}, skipped={skipped} (save='{_currentSave}')");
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
                    // Prefer the durable top-level vesselName (persists across
                    // events that don't carry a name). Fall back to the legacy
                    // data["name"] for snapshots written before the field
                    // existed - the SwitchSave enrichment pass will fix those
                    // up the next time the save loads.
                    string name = !string.IsNullOrEmpty(snap.vesselName)
                        ? snap.vesselName
                        : (snap.data != null && snap.data.TryGetValue("name", out var n) ? n?.ToString() : null);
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
                        trait = snap.trait,
                        experienceLevel = snap.experienceLevel,
                        gender = snap.gender,
                        type = snap.type,
                        rosterStatus = snap.rosterStatus,
                        currentVesselPid = snap.currentVesselPid,
                        currentVesselName = snap.currentVesselName,
                        currentBody = snap.currentBody,
                        currentSituation = snap.currentSituation,
                        biome = snap.biome,
                        biomeDisplay = snap.biomeDisplay,
                        latitude = snap.latitude,
                        longitude = snap.longitude,
                        altitude = snap.altitude,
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

            // Vessel name enrichment: prefer the name on this event's payload
            // (EventTracker writes it for observe / launch / situation_changed
            // / soi_changed). For events that don't carry a name, retain the
            // previously-recorded value rather than blanking it - so a
            // staging or recovery event doesn't wipe the name we already had.
            if (entry.data != null
                && entry.data.TryGetValue("name", out var rawName)
                && rawName is string s
                && !string.IsNullOrEmpty(s))
            {
                snap.vesselName = s;
            }

            // Promote enrichment fields (biome, lat/lon, mass, orbit, etc) from
            // the event payload into typed top-level fields on the snapshot.
            // Helper preserves prior values when the event doesn't carry a key.
            EventEnrichment.CopyEnrichmentToVesselSnapshot(snap, entry.data);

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

            // Identity enrichment: pull trait / experienceLevel / gender / type
            // / rosterStatus from the live KSP roster if we can resolve this
            // kerbal. Lookup is name-keyed because that's the correlation key
            // the journal stream already uses. Failures (no game loaded,
            // kerbal not in roster) are silent - the snapshot just keeps
            // whatever values it had previously, or null/0 for never-seen
            // kerbals.
            var pcm = TryGetRosterMember(name);
            if (pcm != null)
            {
                snap.trait = pcm.trait;
                snap.experienceLevel = pcm.experienceLevel;
                snap.gender = pcm.gender.ToString();
                snap.type = pcm.type.ToString();
                snap.rosterStatus = pcm.rosterStatus.ToString();
            }

            // Live-position enrichment: figure out which vessel (if any) this
            // kerbal is currently aboard, what body that vessel orbits, and
            // its situation (LANDED / ORBITING / FLYING / etc). We blank the
            // fields when the kerbal isn't on a vessel right now (Available
            // status sitting at KSC, Dead/Missing) so consumers can distinguish
            // "currently flying" from "in standby".
            var pos = TryGetKerbalLivePosition(name);
            snap.currentVesselPid = pos?.VesselPid;
            snap.currentVesselName = pos?.VesselName;
            snap.currentBody = pos?.BodyName;
            snap.currentSituation = pos?.Situation;

            // Geo enrichment from the event payload. If the event carried
            // biome/lat/lon/altitude (vessel events do, kerbal-only transitions
            // typically don't), promote into typed fields. Kerbals not on a
            // vessel keep whatever was last observed - preserve-on-absent.
            EventEnrichment.CopyEnrichmentToKerbalSnapshot(snap, entry.data);

            File.WriteAllText(path, Json.Serialize(JsonAdapter.ToSerializable(snap)));
        }

        /// <summary>
        /// Tuple-like POCO for the live-position lookup. Stays inside this
        /// class because no consumer outside JournalStore needs it.
        /// </summary>
        private class LivePosition
        {
            public string VesselPid;
            public string VesselName;
            public string BodyName;
            public string Situation;
        }

        /// <summary>
        /// Best-effort lookup of which vessel a named kerbal is currently
        /// aboard, plus that vessel's body. Walks loaded vessels first
        /// (FlightGlobals.Vessels) then proto-vessels for anything unloaded.
        /// Returns null if the kerbal isn't on any vessel right now (KSC
        /// standby, dead, missing). Pure read-only against game state.
        /// </summary>
        private static LivePosition TryGetKerbalLivePosition(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            try
            {
                if (FlightGlobals.Vessels != null)
                {
                    foreach (var v in FlightGlobals.Vessels)
                    {
                        if (v == null) continue;
                        var crew = v.GetVesselCrew();
                        if (crew == null) continue;
                        for (int i = 0; i < crew.Count; i++)
                        {
                            if (crew[i] != null && crew[i].name == name)
                            {
                                return new LivePosition
                                {
                                    VesselPid = v.id.ToString(),
                                    VesselName = v.vesselName,
                                    BodyName = v.mainBody != null ? v.mainBody.bodyName : null,
                                    Situation = v.situation.ToString(),
                                };
                            }
                        }
                    }
                }
                var game = HighLogic.CurrentGame;
                if (game?.flightState?.protoVessels != null)
                {
                    foreach (var pv in game.flightState.protoVessels)
                    {
                        if (pv == null) continue;
                        var crew = pv.GetVesselCrew();
                        if (crew == null) continue;
                        for (int i = 0; i < crew.Count; i++)
                        {
                            if (crew[i] != null && crew[i].name == name)
                            {
                                // protoVessel doesn't expose mainBody directly,
                                // but orbitSnapShot.ReferenceBodyIndex maps to
                                // FlightGlobals.Bodies.
                                string body = null;
                                try
                                {
                                    if (pv.orbitSnapShot != null
                                        && FlightGlobals.Bodies != null
                                        && pv.orbitSnapShot.ReferenceBodyIndex >= 0
                                        && pv.orbitSnapShot.ReferenceBodyIndex < FlightGlobals.Bodies.Count)
                                    {
                                        body = FlightGlobals.Bodies[pv.orbitSnapShot.ReferenceBodyIndex]?.bodyName;
                                    }
                                }
                                catch { /* body lookup is best-effort */ }
                                return new LivePosition
                                {
                                    VesselPid = pv.vesselID.ToString(),
                                    VesselName = pv.vesselName,
                                    BodyName = body,
                                    Situation = pv.situation.ToString(),
                                };
                            }
                        }
                    }
                }
            }
            catch
            {
                // Scene transitions, null roster, etc. - return null and let
                // the next write/enrichment cycle pick it up.
            }
            return null;
        }

        /// <summary>
        /// Best-effort lookup of a kerbal in the active game's roster by name.
        /// Returns null if no game is loaded, the roster is empty, or the name
        /// doesn't resolve. Used to enrich KerbalSnapshot with current trait /
        /// experienceLevel / gender at write time without coupling the event
        /// stream to live game state.
        /// </summary>
        private static ProtoCrewMember TryGetRosterMember(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            try
            {
                var game = HighLogic.CurrentGame;
                if (game == null || game.CrewRoster == null) return null;
                if (!game.CrewRoster.Exists(name)) return null;
                return game.CrewRoster[name];
            }
            catch
            {
                // Anything funky in the roster (transitioning save, scene
                // teardown, etc.) - silently fall back to no enrichment.
                return null;
            }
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

            // Resolve the vessel's display name from the live game state at
            // the moment we open the entry. Stored on the entry itself so
            // future renames don't retroactively rewrite history (each
            // mission keeps the name the vessel had during that mission).
            string vesselName = TryGetVesselNameByPid(pid);

            snap.vesselsServed.Add(new VesselServedEntry
            {
                vesselPid = pid,
                vesselName = vesselName,
                fromUt = ut,
                toUt = null,
            });
            File.WriteAllText(path, Json.Serialize(JsonAdapter.ToSerializable(snap)));
        }

        /// <summary>
        /// Best-effort lookup of a vessel's display name by pid (Vessel.id GUID
        /// as string). Walks FlightGlobals.Vessels first (covers loaded
        /// vessels), then HighLogic.CurrentGame.flightState.protoVessels for
        /// unloaded ones. Returns null if no match.
        /// </summary>
        private static string TryGetVesselNameByPid(string pid)
        {
            if (string.IsNullOrEmpty(pid)) return null;
            try
            {
                if (FlightGlobals.Vessels != null)
                {
                    foreach (var v in FlightGlobals.Vessels)
                    {
                        if (v == null || string.IsNullOrEmpty(v.vesselName)) continue;
                        if (v.id.ToString() == pid) return v.vesselName;
                    }
                }
                var game = HighLogic.CurrentGame;
                if (game?.flightState?.protoVessels != null)
                {
                    foreach (var pv in game.flightState.protoVessels)
                    {
                        if (pv == null || string.IsNullOrEmpty(pv.vesselName)) continue;
                        if (pv.vesselID.ToString() == pid) return pv.vesselName;
                    }
                }
            }
            catch
            {
                // Scene transition, null roster, etc. - fall through to null
                // and let the enrichment pass backfill later.
            }
            return null;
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

            /// <summary>Most recently observed vessel name. Populated from
            /// event payloads (EventTracker writes <c>data["name"]</c> on
            /// observe / launch / situation_changed / soi_changed) and
            /// backfilled from <c>HighLogic.CurrentGame.flightState.protoVessels</c>
            /// during the SwitchSave enrichment pass. Lets consumers display
            /// "JEBE-1 PROBE" instead of "a21d8007".</summary>
            public string vesselName;

            /// <summary>Celestial body the vessel is currently around
            /// ("Kerbin", "Mun", "Duna", etc). Populated by the SwitchSave
            /// enrichment pass from <c>vessel.mainBody.bodyName</c> (loaded)
            /// or <c>orbitSnapShot.ReferenceBodyIndex</c> (unloaded). Lets
            /// the career page group kerbals by which body their vessel is
            /// at without a per-vessel HTTP fetch.</summary>
            public string currentBody;

            // ---- Promoted enrichment fields ---------------------------------
            // Same fields the EventEnrichment helper writes into event payloads
            // (entry.data["biome"], entry.data["mass"], etc) lifted to typed
            // top-level fields on the snapshot so they're queryable directly via
            // /vessel/<pid> instead of having to fish around in the latest
            // event's data dict. Copied from entry.data on each snapshot write
            // (preserve-on-absent: events that don't carry a key keep the prior
            // snapshot value, never blanking it). Also written by the SwitchSave
            // enrichment pass from live game state.
            //
            // Numeric fields are nullable so consumers can distinguish "field
            // never observed for this vessel" from "field observed and 0".
            // The full per-event timeline still lives in the JSONL log; these
            // are the latest-known values for at-a-glance queries.

            // Geo
            public string biome;
            public string biomeDisplay;
            public double? latitude;
            public double? longitude;
            public double? altitude;

            // Motion
            public double? surfaceSpeed;
            public double? orbitalSpeed;
            public double? verticalSpeed;

            // Orbit
            public double? apoapsis;
            public double? periapsis;
            public double? inclination;
            public double? eccentricity;
            public double? period;

            // State
            public double? mass;
            public int? currentStage;
            public double? liquidFuel;
            public double? oxidizer;
            public double? electricCharge;
            public double? monoPropellant;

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

            // ---- identity / progression / current-state fields (KSP 1.12.5) --
            // Demonstrates the kind of per-kerbal enrichment any consumer can do
            // by joining the journal stream against the live ProtoCrewMember
            // roster + active vessel list. Populated at WriteKerbalSnapshot
            // time from HighLogic.CurrentGame.CrewRoster[name] plus a vessel
            // scan; null/0/empty if the kerbal can't be resolved (e.g. running
            // outside a loaded game, posthumous entries, etc.).
            //
            // Identity / progression:
            // - trait:           "Pilot" / "Engineer" / "Scientist" / "Tourist"
            // - experienceLevel: 0-5 (the stars). Always 0 in Sandbox, meaningful
            //                    in Career and Science play modes.
            // - gender:          "Male" / "Female". Stable across a kerbal's life.
            //
            // Roster classification:
            // - type:            KerbalType enum as string - "Crew" / "Tourist" /
            //                    "Applicant" / "Unowned". Determines what role
            //                    the kerbal plays in the player's roster.
            // - rosterStatus:    RosterStatus enum as string - "Available" /
            //                    "Assigned" / "Dead" / "Missing". What they're
            //                    doing right now.
            //
            // Live position (only meaningful when rosterStatus == Assigned):
            // - currentVesselPid:  pid of the vessel they're currently aboard.
            // - currentVesselName: that vessel's display name at lookup time.
            // - currentBody:       celestial body the vessel is around
            //                      ("Kerbin" / "Mun" / "Duna" / etc.).
            // - currentSituation:  Vessel.Situations enum as string -
            //                      "LANDED" / "SPLASHED" / "PRELAUNCH" /
            //                      "FLYING" / "SUB_ORBITAL" / "ORBITING" /
            //                      "ESCAPING" / "DOCKED". Combined with
            //                      currentBody this lets consumers render
            //                      precise locations like "In orbit around
            //                      Duna" or "Landed on Mun".
            //
            // Together these enable consumer-side filtering ("show me only
            // hired crew that's currently flying") and grouping ("group by
            // vessel" / "group by body") without per-kerbal API calls.
            public string trait;
            public int experienceLevel;
            public string gender;
            public string type;
            public string rosterStatus;
            public string currentVesselPid;
            public string currentVesselName;
            public string currentBody;
            public string currentSituation;

            // Geo enrichment - where the kerbal is right now. Populated when
            // they're aboard a vessel; null when at KSC / dead / missing.
            // biome gives consumers enough context to render "Landed in Mun
            // Highlands" instead of just "Landed on Mun".
            public string biome;
            public string biomeDisplay;
            public double? latitude;
            public double? longitude;
            public double? altitude;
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

            // Identity / classification / live-position fields mirrored from
            // KerbalSnapshot so /kerbals.json consumers (e.g. the career page
            // card grid) can filter and group without per-kerbal API calls.
            public string trait;
            public int experienceLevel;
            public string gender;
            public string type;
            public string rosterStatus;
            public string currentVesselPid;
            public string currentVesselName;
            public string currentBody;
            public string currentSituation;
            public string biome;
            public string biomeDisplay;
            public double? latitude;
            public double? longitude;
            public double? altitude;
        }

        [Serializable]
        public class JournalStats
        {
            public int vesselsTracked;
            public int kerbalsTracked;
        }
    }
}
