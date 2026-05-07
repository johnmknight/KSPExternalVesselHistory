using System;
using System.Collections.Generic;
using KSPEVH.Http;
using KSPEVH.Mqtt;
using UnityEngine;

namespace KSPEVH.History
{
    /// <summary>
    /// Hooks KSP's <c>GameEvents</c> API and converts each callback
    /// into an <see cref="EventEntry"/> filed via
    /// <see cref="JournalStore"/> and published over
    /// <see cref="MqttBridge"/> + <see cref="HistoryServer"/> SSE.
    ///
    /// <para>Save + branch awareness:</para> hooks <c>onGameStateLoad</c>
    /// to (a) call <see cref="JournalStore.SwitchSave"/> when the active
    /// save folder changes, or (b) call <see cref="JournalStore.BumpBranch"/>
    /// when the same save reloads (quickload, revert).
    ///
    /// <para>Categorization:</para> every emitted event carries a
    /// <see cref="EventEntry.category"/> field of <c>"vessel"</c>,
    /// <c>"crew"</c>, or <c>"transition"</c>, telling
    /// <see cref="JournalStore.Append"/> which logs to file the event into
    /// and whether to update crew-history bookkeeping.
    /// </summary>
    public class EventTracker
    {
        private readonly Settings _settings;
        private readonly JournalStore _store;
        private readonly MqttBridge _bridge;
        private readonly HistoryServer _server;

        // Track our own subscription state so we never double-register or
        // unhook something we never hooked.
        private bool _registered;

        // Last-known active save. Set by OnGameStateLoad — used to decide
        // between "save switch" (call SwitchSave) and "same-save reload"
        // (call BumpBranch).
        private string _lastKnownSave;

        public EventTracker(Settings settings, JournalStore store, MqttBridge bridge, HistoryServer server)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
            _server = server ?? throw new ArgumentNullException(nameof(server));
        }

        /// <summary>Wire up every GameEvents hook this class consumes.</summary>
        public void RegisterHooks()
        {
            if (_registered) return;

            // Save + branch tracking.
            GameEvents.onGameStateLoad.Add(OnGameStateLoad);

            // Vessel lifecycle.
            GameEvents.onVesselCreate.Add(OnVesselCreate);
            GameEvents.onVesselWillDestroy.Add(OnVesselWillDestroy);
            GameEvents.onLaunch.Add(OnLaunch);
            GameEvents.onVesselSituationChange.Add(OnVesselSituationChange);
            GameEvents.onVesselSOIChanged.Add(OnVesselSoiChanged);
            GameEvents.onStageActivate.Add(OnStageActivate);
            GameEvents.onVesselRecovered.Add(OnVesselRecovered);
            GameEvents.onCrash.Add(OnCrash);

            // Crew lifecycle.
            GameEvents.onCrewBoardVessel.Add(OnCrewBoardVessel);
            GameEvents.onCrewOnEva.Add(OnCrewOnEva);
            GameEvents.onCrewKilled.Add(OnCrewKilled);
            GameEvents.onCrewTransferred.Add(OnCrewTransferred);

            // Career milestones (only fires in Career mode).
            GameEvents.OnProgressComplete.Add(OnProgressComplete);

            _registered = true;
            Debug.Log($"{KSPEVHPlugin.LogPrefix} EventTracker hooks registered");

            // If a save is already loaded when the plugin starts, fast-forward.
            if (!string.IsNullOrEmpty(HighLogic.SaveFolder))
                SwitchOrBumpForSave(HighLogic.SaveFolder, fromHook: false);
        }

        /// <summary>Unhook everything; safe to call multiple times.</summary>
        public void UnregisterHooks()
        {
            if (!_registered) return;

            GameEvents.onGameStateLoad.Remove(OnGameStateLoad);

            GameEvents.onVesselCreate.Remove(OnVesselCreate);
            GameEvents.onVesselWillDestroy.Remove(OnVesselWillDestroy);
            GameEvents.onLaunch.Remove(OnLaunch);
            GameEvents.onVesselSituationChange.Remove(OnVesselSituationChange);
            GameEvents.onVesselSOIChanged.Remove(OnVesselSoiChanged);
            GameEvents.onStageActivate.Remove(OnStageActivate);
            GameEvents.onVesselRecovered.Remove(OnVesselRecovered);
            GameEvents.onCrash.Remove(OnCrash);

            GameEvents.onCrewBoardVessel.Remove(OnCrewBoardVessel);
            GameEvents.onCrewOnEva.Remove(OnCrewOnEva);
            GameEvents.onCrewKilled.Remove(OnCrewKilled);
            GameEvents.onCrewTransferred.Remove(OnCrewTransferred);

            GameEvents.OnProgressComplete.Remove(OnProgressComplete);

            _registered = false;
            Debug.Log($"{KSPEVHPlugin.LogPrefix} EventTracker hooks unregistered");
        }

        // ----------------------------------------------------------------
        // Save + branch tracking
        // ----------------------------------------------------------------

        // onGameStateLoad fires for: initial save load from main menu,
        // quickload (F9), revert-to-launch, revert-to-VAB/SC, scene reload.
        private void OnGameStateLoad(ConfigNode node)
        {
            string save = HighLogic.SaveFolder;
            if (string.IsNullOrEmpty(save)) return;
            SwitchOrBumpForSave(save, fromHook: true);
        }

        private void SwitchOrBumpForSave(string save, bool fromHook)
        {
            if (string.IsNullOrEmpty(save)) return;
            if (_lastKnownSave != save)
            {
                // First time this session we've seen this save loaded —
                // switch the journal store to its directory tree.
                _store.SwitchSave(save);
                _lastKnownSave = save;
            }
            else if (fromHook)
            {
                // Same save reloaded → bump branch.
                _store.BumpBranch("game_state_load");
            }
        }

        // ----------------------------------------------------------------
        // Vessel hooks (category = "vessel" unless they end the vessel)
        // ----------------------------------------------------------------

        private void OnVesselCreate(Vessel v) => SafeRecord("vessel_create", () =>
        {
            var e = NewEvent(EventTypes.VesselObserved, v);
            e.data["name"] = v?.vesselName ?? "";
            e.data["type"] = v?.vesselType.ToString() ?? "";
            e.data["situation"] = v?.situation.ToString() ?? "";
            e.data["body"] = v?.mainBody?.bodyName ?? "";
            AddVesselCrew(e, v);
            // Tier 1: full enrichment - this is the baseline we'll join future
            // events against, so capture as much as possible.
            EventEnrichment.EnrichWithVesselContext(e, v, EnrichmentFlags.All);
            e.category = "vessel";
            return e;
        });

        private void OnVesselWillDestroy(Vessel v) => SafeRecord("vessel_destroy", () =>
        {
            var e = NewEvent(EventTypes.VesselDestroyed, v);
            e.data["name"] = v?.vesselName ?? "";
            e.data["body"] = v?.mainBody?.bodyName ?? "";
            AddVesselCrew(e, v);
            // Tier 2: where + how fast at destruction. State and orbit are
            // less interesting since the vessel's about to cease existing.
            EventEnrichment.EnrichWithVesselContext(e, v, EnrichmentFlags.Geo | EnrichmentFlags.Speed);
            // If crew aboard at destruction, this is a transition for them too
            // (they go from "aboard" to "no longer aboard"). Otherwise pure vessel.
            e.category = (e.crew.Count > 0) ? "transition" : "vessel";
            return e;
        });

        private void OnLaunch(EventReport r) => SafeRecord("launch", () =>
        {
            var v = FlightGlobals.ActiveVessel;
            var e = NewEvent(EventTypes.VesselLaunched, v);
            e.data["name"] = v?.vesselName ?? "";
            e.data["body"] = v?.mainBody?.bodyName ?? "";
            e.data["launchSite"] = v?.landedAt ?? "";
            AddVesselCrew(e, v);
            // Tier 1: capture initial launch config - mass, stage count,
            // starting fuel, where on the body. Orbit is degenerate (PRELAUNCH)
            // so we skip that bucket.
            EventEnrichment.EnrichWithVesselContext(e, v,
                EnrichmentFlags.Geo | EnrichmentFlags.Speed | EnrichmentFlags.State);
            e.category = "vessel";
            return e;
        });

        private void OnVesselSituationChange(GameEvents.HostedFromToAction<Vessel, Vessel.Situations> a) =>
            SafeRecord("situation_change", () =>
            {
                var e = NewEvent(EventTypes.VesselSituationChanged, a.host);
                e.data["from"] = a.from.ToString();
                e.data["to"] = a.to.ToString();
                e.data["body"] = a.host?.mainBody?.bodyName ?? "";
                AddVesselCrew(e, a.host);
                // Tier 1: full enrichment - the situation transition is the
                // canonical "interesting moment" we want to reconstruct later.
                EventEnrichment.EnrichWithVesselContext(e, a.host, EnrichmentFlags.All);
                e.category = "vessel";
                return e;
            });

        private void OnVesselSoiChanged(GameEvents.HostedFromToAction<Vessel, CelestialBody> a) =>
            SafeRecord("soi_change", () =>
            {
                var e = NewEvent(EventTypes.VesselSoiChanged, a.host);
                e.data["fromBody"] = a.from?.bodyName ?? "";
                e.data["toBody"] = a.to?.bodyName ?? "";
                AddVesselCrew(e, a.host);
                // Tier 2: speed + new orbit at the SOI transition. Geo is
                // less meaningful (we're far from any body's surface) and
                // State is mostly carried over from the prior frame.
                EventEnrichment.EnrichWithVesselContext(e, a.host,
                    EnrichmentFlags.Speed | EnrichmentFlags.Orbit);
                e.category = "vessel";
                return e;
            });

        private void OnStageActivate(int stage) =>
            SafeRecord("stage_activate", () =>
            {
                var v = FlightGlobals.ActiveVessel;
                var e = NewEvent(EventTypes.VesselStageActivated, v);
                e.data["stage"] = stage;
                AddVesselCrew(e, v);
                // Tier 2: vessel-state snapshot. Records the mass-cliff at
                // staging - useful for downstream ΔV reconstruction.
                EventEnrichment.EnrichWithVesselContext(e, v, EnrichmentFlags.State);
                e.category = "vessel";
                return e;
            });

        private void OnVesselRecovered(ProtoVessel pv, bool quick) =>
            SafeRecord("vessel_recovered", () =>
            {
                var e = new EventEntry
                {
                    ut = Planetarium.GetUniversalTime(),
                    realTs = DateTime.UtcNow.ToString("o"),
                    type = EventTypes.VesselRecovered,
                    vesselPid = pv?.vesselID.ToString() ?? "",
                    vesselPersistentId = pv?.persistentId ?? 0u,
                };
                e.data["name"] = pv?.vesselName ?? "";
                e.data["quickRecover"] = quick;
                if (pv?.GetVesselCrew() != null)
                {
                    foreach (var k in pv.GetVesselCrew())
                        if (k != null) e.crew.Add(k.name);
                }
                // Tier 2: recovery location (geo) + total mass returned.
                // Speed/Orbit don't apply - vessel is being removed from the
                // simulation. ProtoVessel overload handles the Vessel-vs-
                // ProtoVessel API differences.
                EventEnrichment.EnrichWithVesselContext(e, pv,
                    EnrichmentFlags.Geo | EnrichmentFlags.State);
                // Recovery of a crewed vessel ends every aboard kerbal's
                // tenure on it — that's a transition for them.
                e.category = (e.crew.Count > 0) ? "transition" : "vessel";
                return e;
            });

        private void OnCrash(EventReport r) =>
            SafeRecord("crash", () =>
            {
                var v = r?.origin?.vessel;
                var e = NewEvent(EventTypes.VesselCrashed, v);
                e.data["partName"] = r?.origin?.partName ?? "";
                e.data["body"] = v?.mainBody?.bodyName ?? "";
                e.data["altitude"] = v?.altitude ?? 0;
                AddVesselCrew(e, v);
                // Tier 1: full forensics. A crash record without where, how
                // fast, and what state the ship was in is half a story. We
                // skip Orbit because the orbit is degenerate when crashing.
                EventEnrichment.EnrichWithVesselContext(e, v,
                    EnrichmentFlags.Geo | EnrichmentFlags.Speed | EnrichmentFlags.State);
                e.category = (e.crew.Count > 0) ? "transition" : "vessel";
                return e;
            });

        // ----------------------------------------------------------------
        // Crew hooks (category = "transition" — both vessel + kerbal logs)
        // ----------------------------------------------------------------

        private void OnCrewBoardVessel(GameEvents.FromToAction<Part, Part> a) =>
            SafeRecord("crew_board", () =>
            {
                var v = a.to?.vessel;
                var e = NewEvent(EventTypes.KerbalBoarded, v);
                if (a.from?.protoModuleCrew != null)
                    foreach (var k in a.from.protoModuleCrew)
                        if (k != null) e.crew.Add(k.name);
                e.data["fromPart"] = a.from?.name ?? "";
                e.data["toPart"] = a.to?.name ?? "";
                e.category = "transition";
                return e;
            });

        private void OnCrewOnEva(GameEvents.FromToAction<Part, Part> a) =>
            SafeRecord("crew_eva", () =>
            {
                var v = a.from?.vessel;
                var e = NewEvent(EventTypes.KerbalEva, v);
                if (a.to?.protoModuleCrew != null)
                    foreach (var k in a.to.protoModuleCrew)
                        if (k != null) e.crew.Add(k.name);
                e.data["fromPart"] = a.from?.name ?? "";
                e.data["body"] = v?.mainBody?.bodyName ?? "";
                e.category = "transition";
                return e;
            });

        private void OnCrewKilled(EventReport r) =>
            SafeRecord("crew_killed", () =>
            {
                var v = r?.origin?.vessel;
                var e = NewEvent(EventTypes.KerbalDied, v);
                e.data["sender"] = r?.sender ?? "";
                e.data["partName"] = r?.origin?.partName ?? "";
                if (r?.origin?.protoModuleCrew != null)
                    foreach (var k in r.origin.protoModuleCrew)
                        if (k != null) e.crew.Add(k.name);
                // Tier 1: full forensics. Where they died, how fast they were
                // going, and what state the vessel was in. Orbit is dropped
                // because dying mid-orbit gives a stable orbit reading that
                // isn't actually informative about the death event.
                EventEnrichment.EnrichWithVesselContext(e, v,
                    EnrichmentFlags.Geo | EnrichmentFlags.Speed | EnrichmentFlags.State);
                e.category = "transition";
                return e;
            });

        private void OnCrewTransferred(GameEvents.HostedFromToAction<ProtoCrewMember, Part> a) =>
            SafeRecord("crew_transfer", () =>
            {
                var v = a.to?.vessel;
                var e = NewEvent(EventTypes.KerbalTransferred, v);
                if (a.host != null) e.crew.Add(a.host.name);
                e.data["fromPart"] = a.from?.name ?? "";
                e.data["toPart"] = a.to?.name ?? "";
                e.category = "transition";
                return e;
            });

        // ----------------------------------------------------------------
        // Career hooks (no vessel/kerbal subject — category = "vessel" so
        // it lands in a save-scoped log; refine later if needed)
        // ----------------------------------------------------------------

        private void OnProgressComplete(ProgressNode node) =>
            SafeRecord("progress_complete", () =>
            {
                var e = new EventEntry
                {
                    ut = Planetarium.GetUniversalTime(),
                    realTs = DateTime.UtcNow.ToString("o"),
                    type = EventTypes.ProgressCompleted,
                };
                e.data["nodeId"] = node?.Id ?? "";
                e.data["reached"] = node?.IsReached ?? false;
                e.category = "vessel";
                return e;
            });

        // ----------------------------------------------------------------
        // Internals
        // ----------------------------------------------------------------

        private EventEntry NewEvent(string type, Vessel v)
        {
            return new EventEntry
            {
                ut = Planetarium.GetUniversalTime(),
                realTs = DateTime.UtcNow.ToString("o"),
                type = type,
                vesselPid = v?.id.ToString() ?? "",
                vesselPersistentId = v?.persistentId ?? 0u,
            };
        }

        // Populate entry.crew with every kerbal currently aboard the vessel.
        // Vessel-state events use this so kerbals appear the moment their
        // ship is observed, not only when they EVA.
        private static void AddVesselCrew(EventEntry e, Vessel v)
        {
            if (e == null || v == null) return;
            try
            {
                var roster = v.GetVesselCrew();
                if (roster == null) return;
                foreach (var k in roster)
                    if (k != null && !string.IsNullOrEmpty(k.name)) e.crew.Add(k.name);
            }
            catch { /* GetVesselCrew can throw on partially-loaded vessels */ }
        }

        // Wrap a hook in try/catch so a single misbehaving capture cannot
        // disable the rest of the tracker. Logs failures with context.
        private void SafeRecord(string label, Func<EventEntry> build)
        {
            try
            {
                var entry = build();
                if (entry == null) return;
                _store.Append(entry);
                _bridge.PublishEvent(entry);
                _server.Push(entry);
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVHPlugin.LogPrefix} EventTracker.{label} failed: " +
                    $"{ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
