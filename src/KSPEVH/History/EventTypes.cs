using System;
using System.Collections.Generic;

namespace KSPEVH.History
{
    /// <summary>
    /// Canonical event-type registry.
    ///
    /// String constants rather than an enum so the wire format is
    /// human-readable and so new event types can ship in patch
    /// releases without breaking older subscribers (unknown types
    /// just get logged as their string).
    ///
    /// Naming convention:
    ///   {entity}_{verb_past_participle}
    /// e.g. <c>vessel_launched</c>, <c>kerbal_boarded</c>.
    ///
    /// The <see cref="EventEntry"/> POCO carries:
    ///   * a high-resolution UT timestamp (float-seconds since save epoch)
    ///   * a real-wall-clock ISO 8601 timestamp (UTC)
    ///   * the event type (one of the constants below)
    ///   * subjects: vessel pid + crew names involved (so the same
    ///     event can be filed under both vessel and kerbal journals
    ///     without duplication)
    ///   * a free-form <c>data</c> dictionary holding event-specific
    ///     fields (body name, altitude, situation, etc.)
    ///
    /// The data dict is deliberately untyped at the POCO level. Every
    /// hook in <see cref="EventTracker"/> populates it with the right
    /// shape for its event type; consumers that want strong typing can
    /// switch on the <c>type</c> string and parse the dict client-side.
    /// </summary>
    public static class EventTypes
    {
        // ---------- Vessel-centric ----------

        /// <summary>Vessel observed for the first time (boot scan or onVesselCreate).</summary>
        public const string VesselObserved      = "vessel_observed";

        /// <summary>Vessel name changed.</summary>
        public const string VesselRenamed       = "vessel_renamed";

        /// <summary>Vessel launched (left the launchpad / runway).</summary>
        public const string VesselLaunched      = "vessel_launched";

        /// <summary>Vessel.situation enum changed (FLYING ↔ ORBITING etc.).</summary>
        public const string VesselSituationChanged = "vessel_situation_changed";

        /// <summary>SOI transition into a different parent body.</summary>
        public const string VesselSoiChanged    = "vessel_soi_changed";

        /// <summary>Stage activated (player pressed space, or programmatic).</summary>
        public const string VesselStageActivated = "vessel_stage_activated";

        /// <summary>Decoupling: this vessel split into multiple vessels.</summary>
        public const string VesselDecoupled     = "vessel_decoupled";

        /// <summary>Coupling: this vessel merged with another (docking).</summary>
        public const string VesselCoupled       = "vessel_coupled";

        /// <summary>Vessel recovered at KSC (or any recovery facility).</summary>
        public const string VesselRecovered     = "vessel_recovered";

        /// <summary>Vessel destroyed.</summary>
        public const string VesselDestroyed     = "vessel_destroyed";

        /// <summary>Vessel crashed (impact event).</summary>
        public const string VesselCrashed       = "vessel_crashed";

        // ---------- Kerbal-centric ----------

        /// <summary>Kerbal observed for the first time (boot scan or hire).</summary>
        public const string KerbalObserved      = "kerbal_observed";

        /// <summary>Career-mode hire from the Astronaut Complex.</summary>
        public const string KerbalRecruited     = "kerbal_recruited";

        /// <summary>Kerbal boarded a vessel from EVA.</summary>
        public const string KerbalBoarded       = "kerbal_boarded";

        /// <summary>Kerbal exited a vessel onto EVA.</summary>
        public const string KerbalEva           = "kerbal_eva";

        /// <summary>Kerbal transferred between two vessel parts (no EVA).</summary>
        public const string KerbalTransferred   = "kerbal_transferred";

        /// <summary>Kerbal died.</summary>
        public const string KerbalDied          = "kerbal_died";

        /// <summary>Kerbal stranded (planted flag, MIA, etc.).</summary>
        public const string KerbalStranded      = "kerbal_stranded";

        /// <summary>Kerbal returned safely to KSC (recovery).</summary>
        public const string KerbalRecovered     = "kerbal_recovered";

        /// <summary>Kerbal experience level changed (career trait advancement).</summary>
        public const string KerbalLevelChanged  = "kerbal_level_changed";

        // ---------- Cross-cutting ----------

        /// <summary>
        /// Career-mode milestone hit (first orbit, first land, contract
        /// completed, etc.). Cross-references both the vessel that
        /// achieved it and the crew aboard at the time.
        /// </summary>
        public const string ProgressCompleted   = "progress_completed";

        /// <summary>
        /// Science experiment captured. Subject includes biome + body
        /// + experiment id; data dict carries science value.
        /// </summary>
        public const string ScienceCollected    = "science_collected";

        /// <summary>
        /// Maneuver node executed (consumed). Time-of-execution + dV
        /// + body context recorded.
        /// </summary>
        public const string ManeuverExecuted    = "maneuver_executed";
    }

    /// <summary>
    /// Wire shape for a single journal entry. Serialised to JSONL
    /// (one entry per line) on disk, and to the
    /// <c>{prefix}/event</c> MQTT topic at publish time.
    ///
    /// Field names are camelCase to match KSPBridge's wire-format
    /// convention. <c>vesselPid</c> + <c>crew</c> are correlation
    /// keys consumers join on; everything else is descriptive.
    /// </summary>
    [Serializable]
    public class EventEntry
    {
        /// <summary>
        /// In-game universe time (seconds since save epoch). Use this
        /// for ordering events within a save — it is monotonic with
        /// game progression and survives reverts via quicksave (where
        /// real-wall-clock would not).
        /// </summary>
        public double ut;

        /// <summary>
        /// Real wall-clock timestamp at the moment the event was
        /// captured, ISO 8601 UTC. Useful for cross-referencing
        /// player-visible logs and for time-of-day analytics.
        /// </summary>
        public string realTs;

        /// <summary>One of the <see cref="EventTypes"/> constants.</summary>
        public string type;

        /// <summary>
        /// Vessel persistent UUID associated with this event, or
        /// empty for events that do not involve a vessel (career
        /// hire of a kerbal, for instance).
        /// </summary>
        public string vesselPid;

        /// <summary>
        /// Vessel persistentId associated with this event, or 0
        /// for events that do not involve a vessel.
        /// </summary>
        public uint vesselPersistentId;

        /// <summary>
        /// Names of crew members associated with this event. Empty
        /// for vessel-only events. The journal store files this
        /// event under each named kerbal's per-kerbal log in
        /// addition to the vessel's log, so cross-references work
        /// from either side.
        /// </summary>
        public List<string> crew = new List<string>();

        /// <summary>
        /// Event-specific payload. Free-form key/value pairs;
        /// shape varies by <see cref="type"/>. Serialised by
        /// MiniJSON (embedded in this assembly) so nested objects
        /// and arrays are fine.
        /// </summary>
        public Dictionary<string, object> data = new Dictionary<string, object>();

        /// <summary>
        /// Branch identifier within the active save. Increments each
        /// time the player reloads, reverts, or quickloads. Branch 0
        /// is the original timeline. Snapshots only reflect events
        /// from the current branch; older-branch events stay in the
        /// JSONL file forever (append-only) but are filtered out of
        /// snapshot state.
        /// </summary>
        public int branch;

        /// <summary>
        /// Which logs received this event:
        /// <list type="bullet">
        ///   <item><c>"vessel"</c> — vessel-state events (filed only to vessel JSONL).</item>
        ///   <item><c>"crew"</c> — kerbal-only events (filed only to kerbal JSONL).</item>
        ///   <item><c>"transition"</c> — board / EVA / transfer / death / recovered.
        ///     Filed to both vessel JSONL and the affected kerbal's JSONL with
        ///     identical content.</item>
        /// </list>
        /// The path the entry lives in implies category, but stamping it on the
        /// entry makes raw-JSONL forensics unambiguous.
        /// </summary>
        public string category;
    }

    /// <summary>One entry in a vessel's crewHistory: which kerbal was aboard, when.</summary>
    [Serializable]
    public class CrewHistoryEntry
    {
        public string name;
        public double fromUt;
        /// <summary>UT when the kerbal left this vessel. Null = currently aboard.</summary>
        public double? toUt;
        /// <summary>How they left: "eva", "transferred", "recovered", "died", "destroyed". Null while still aboard.</summary>
        public string reason;
    }

    /// <summary>One entry in a kerbal's vesselsServed: which vessel they were on, when.</summary>
    [Serializable]
    public class VesselServedEntry
    {
        public string vesselPid;
        /// <summary>Vessel display name at the time the entry was opened.
        /// Populated by JournalStore.OpenVesselServed from the live game state
        /// and backfilled by the SwitchSave enrichment pass. Lets consumers
        /// label "served on" entries with "JEBE-1 PROBE" instead of "a21d8007".</summary>
        public string vesselName;
        public double fromUt;
        /// <summary>UT when the kerbal left. Null = currently aboard.</summary>
        public double? toUt;
        public string reason;
    }

    /// <summary>One entry in IndexFile.branches: when a branch started, why.</summary>
    [Serializable]
    public class BranchRecord
    {
        public int id;
        /// <summary>Real wall-clock UTC ISO 8601 when the branch started.</summary>
        public string startedAt;
        /// <summary>UT of the first event recorded on this branch (filled in lazily; -1 = no events yet).</summary>
        public double startedAtUt = -1.0;
        /// <summary>Why the branch started: "initial", "game_state_load", "ut_rollback_inferred".</summary>
        public string reason;
    }
}
