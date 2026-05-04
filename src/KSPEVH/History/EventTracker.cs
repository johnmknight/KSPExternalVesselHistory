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
    /// <see cref="MqttBridge"/>.
    ///
    /// One method per hook keeps the call sites narrow and makes
    /// each event handler easy to test in isolation. Every handler
    /// is wrapped so a thrown exception in one captures cannot
    /// disable the rest of the tracker.
    ///
    /// Hooks are registered in <see cref="RegisterHooks"/> and
    /// must be unregistered in <see cref="UnregisterHooks"/> to
    /// prevent leaks across game shutdown / reload cycles.
    ///
    /// **Coverage in this skeleton is partial** — the highest-value
    /// events have handlers; the rest are stubbed with TODO comments
    /// to fill in across follow-up sessions.
    /// </summary>
    public class EventTracker
    {
        private readonly Settings _settings;
        private readonly JournalStore _store;
        private readonly MqttBridge _bridge;
        private readonly HistoryServer _server;

        // Track our own subscription state so we never double-register
        // (Unity's lifecycle can be surprising) or unhook something we
        // never hooked.
        private bool _registered;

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

            // TODO follow-up sessions:
            //   * onPartCouple / onPartUndock - lineage graph
            //   * onScienceReceived - science_collected events
            //   * KerbalRoster.* - level changes
            //   * onVesselRename - vessel_renamed events

            _registered = true;
            Debug.Log($"{KSPEVHPlugin.LogPrefix} EventTracker hooks registered");
        }

        /// <summary>Unhook everything; safe to call multiple times.</summary>
        public void UnregisterHooks()
        {
            if (!_registered) return;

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
        // Vessel hooks
        // ----------------------------------------------------------------

        private void OnVesselCreate(Vessel v) => SafeRecord("vessel_create", v, () =>
        {
            var e = NewEvent(EventTypes.VesselObserved, v);
            e.data["name"] = v?.vesselName ?? "";
            e.data["type"] = v?.vesselType.ToString() ?? "";
            e.data["situation"] = v?.situation.ToString() ?? "";
            e.data["body"] = v?.mainBody?.bodyName ?? "";
            return e;
        });

        private void OnVesselWillDestroy(Vessel v) => SafeRecord("vessel_destroy", v, () =>
        {
            var e = NewEvent(EventTypes.VesselDestroyed, v);
            e.data["name"] = v?.vesselName ?? "";
            e.data["body"] = v?.mainBody?.bodyName ?? "";
            return e;
        });

        private void OnLaunch(EventReport r) => SafeRecord("launch", FlightGlobals.ActiveVessel, () =>
        {
            var v = FlightGlobals.ActiveVessel;
            var e = NewEvent(EventTypes.VesselLaunched, v);
            e.data["name"] = v?.vesselName ?? "";
            e.data["body"] = v?.mainBody?.bodyName ?? "";
            e.data["launchSite"] = v?.landedAt ?? "";
            return e;
        });

        private void OnVesselSituationChange(GameEvents.HostedFromToAction<Vessel, Vessel.Situations> a) =>
            // a is a struct, so a itself can't be null; only a.host can.
            SafeRecord("situation_change", a.host, () =>
            {
                var e = NewEvent(EventTypes.VesselSituationChanged, a.host);
                e.data["from"] = a.from.ToString();
                e.data["to"] = a.to.ToString();
                e.data["body"] = a.host?.mainBody?.bodyName ?? "";
                return e;
            });

        private void OnVesselSoiChanged(GameEvents.HostedFromToAction<Vessel, CelestialBody> a) =>
            SafeRecord("soi_change", a.host, () =>
            {
                var e = NewEvent(EventTypes.VesselSoiChanged, a.host);
                e.data["fromBody"] = a.from?.bodyName ?? "";
                e.data["toBody"] = a.to?.bodyName ?? "";
                return e;
            });

        private void OnStageActivate(int stage) =>
            SafeRecord("stage_activate", FlightGlobals.ActiveVessel, () =>
            {
                var v = FlightGlobals.ActiveVessel;
                var e = NewEvent(EventTypes.VesselStageActivated, v);
                e.data["stage"] = stage;
                return e;
            });

        private void OnVesselRecovered(ProtoVessel pv, bool quick) =>
            SafeRecord("vessel_recovered", null, () =>
            {
                // ProtoVessel-only event - no live Vessel reference.
                // Build the event by hand from ProtoVessel fields.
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
                return e;
            });

        private void OnCrash(EventReport r) =>
            SafeRecord("crash", r?.origin?.vessel, () =>
            {
                var v = r?.origin?.vessel;
                var e = NewEvent(EventTypes.VesselCrashed, v);
                e.data["partName"] = r?.origin?.partName ?? "";
                e.data["body"] = v?.mainBody?.bodyName ?? "";
                e.data["altitude"] = v?.altitude ?? 0;
                return e;
            });

        // ----------------------------------------------------------------
        // Crew hooks
        // ----------------------------------------------------------------

        private void OnCrewBoardVessel(GameEvents.FromToAction<Part, Part> a) =>
            // a is a struct; a.from / a.to are Part references that can be null.
            SafeRecord("crew_board", a.to?.vessel, () =>
            {
                var v = a.to?.vessel;
                var e = NewEvent(EventTypes.KerbalBoarded, v);
                if (a.from?.protoModuleCrew != null)
                    foreach (var k in a.from.protoModuleCrew)
                        if (k != null) e.crew.Add(k.name);
                e.data["fromPart"] = a.from?.name ?? "";
                e.data["toPart"] = a.to?.name ?? "";
                return e;
            });

        private void OnCrewOnEva(GameEvents.FromToAction<Part, Part> a) =>
            SafeRecord("crew_eva", a.from?.vessel, () =>
            {
                var v = a.from?.vessel;
                var e = NewEvent(EventTypes.KerbalEva, v);
                if (a.to?.protoModuleCrew != null)
                    foreach (var k in a.to.protoModuleCrew)
                        if (k != null) e.crew.Add(k.name);
                e.data["fromPart"] = a.from?.name ?? "";
                e.data["body"] = v?.mainBody?.bodyName ?? "";
                return e;
            });

        private void OnCrewKilled(EventReport r) =>
            SafeRecord("crew_killed", r?.origin?.vessel, () =>
            {
                var v = r?.origin?.vessel;
                var e = NewEvent(EventTypes.KerbalDied, v);
                e.data["sender"] = r?.sender ?? "";
                e.data["partName"] = r?.origin?.partName ?? "";
                if (r?.origin?.protoModuleCrew != null)
                    foreach (var k in r.origin.protoModuleCrew)
                        if (k != null) e.crew.Add(k.name);
                return e;
            });

        private void OnCrewTransferred(GameEvents.HostedFromToAction<ProtoCrewMember, Part> a) =>
            SafeRecord("crew_transfer", a.to?.vessel, () =>
            {
                var v = a.to?.vessel;
                var e = NewEvent(EventTypes.KerbalTransferred, v);
                if (a.host != null) e.crew.Add(a.host.name);
                e.data["fromPart"] = a.from?.name ?? "";
                e.data["toPart"] = a.to?.name ?? "";
                return e;
            });

        // ----------------------------------------------------------------
        // Career hooks
        // ----------------------------------------------------------------

        private void OnProgressComplete(ProgressNode node) =>
            SafeRecord("progress_complete", null, () =>
            {
                // ProgressTracking nodes are not vessel- or
                // kerbal-bound directly. Subclasses (KSPAchievements.*)
                // sometimes carry vessel/kerbal references; those
                // refinements ship in a future patch.
                var e = new EventEntry
                {
                    ut = Planetarium.GetUniversalTime(),
                    realTs = DateTime.UtcNow.ToString("o"),
                    type = EventTypes.ProgressCompleted,
                };
                e.data["nodeId"] = node?.Id ?? "";
                e.data["descreet"] = node?.IsReached ?? false;
                return e;
            });

        // ----------------------------------------------------------------
        // Internals
        // ----------------------------------------------------------------

        // Build a partially-populated EventEntry seeded with a vessel's
        // identity. Each hook fills in event-specific data fields after
        // calling this.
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

        // Wraps a hook in try/catch + null-guard so a single misbehaving
        // event capture cannot kill the tracker. Logs failures with
        // enough context to find the offending hook.
        private void SafeRecord(string label, Vessel _v, Func<EventEntry> build)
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
