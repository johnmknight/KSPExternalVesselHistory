// Best-effort vessel-context enrichment for journal event payloads. Each
// flag bucket corresponds to a class of fields the journal can record at the
// moment an event fires (see comments below). Callers pick whichever buckets
// make sense for their event - e.g. vessel_situation_changed wants all four,
// vessel_stage_activated only really needs State.
//
// All field reads are wrapped in try/catch because KSP can be in unusual
// scene-transition states (e.g. mid-load) where any one of these accessors
// can throw NullReferenceException, and a journal entry without enrichment
// is strictly better than a thrown exception that blows up event recording.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace KSPEVH.History
{
    [Flags]
    public enum EnrichmentFlags
    {
        None  = 0,
        /// <summary>Biome, latitude, longitude, altitude, radarAltitude.</summary>
        Geo   = 1,
        /// <summary>surfaceSpeed, orbitalSpeed, verticalSpeed (and Mach if in atmosphere).</summary>
        Speed = 2,
        /// <summary>Apoapsis, periapsis, inclination, eccentricity, period.</summary>
        Orbit = 4,
        /// <summary>Mass, currentStage, aggregated resources (LF / Ox / EC / MP).</summary>
        State = 8,
        All   = Geo | Speed | Orbit | State,
    }

    /// <summary>
    /// Helpers for tacking vessel context onto an EventEntry's data dictionary.
    /// Two overloads: one for live <see cref="Vessel"/> instances (most event
    /// hooks), one for <see cref="ProtoVessel"/> (recovery / save-load events).
    /// Field names match across the two overloads so consumers don't have to
    /// branch on event type.
    /// </summary>
    public static class EventEnrichment
    {
        /// <summary>Enrich an event from a live Vessel.</summary>
        public static void EnrichWithVesselContext(EventEntry e, Vessel v, EnrichmentFlags flags)
        {
            if (e == null || v == null || flags == EnrichmentFlags.None) return;

            // ----- Geo -----
            if ((flags & EnrichmentFlags.Geo) != 0)
            {
                try { e.data["latitude"]      = v.latitude; }       catch { }
                try { e.data["longitude"]     = v.longitude; }      catch { }
                try { e.data["altitude"]      = v.altitude; }       catch { }
                try { e.data["radarAltitude"] = v.radarAltitude; }  catch { }
                try
                {
                    if (v.mainBody != null)
                    {
                        // ScienceUtil.GetExperimentBiome returns the canonical biome
                        // name string ("MunHighlands"), which we keep for queryability,
                        // alongside the localized human-readable form.
                        var biome = ScienceUtil.GetExperimentBiome(v.mainBody, v.latitude, v.longitude);
                        if (!string.IsNullOrEmpty(biome)) e.data["biome"] = biome;
                        var biomeLocalized = ScienceUtil.GetBiomedisplayName(v.mainBody, biome);
                        if (!string.IsNullOrEmpty(biomeLocalized)) e.data["biomeDisplay"] = biomeLocalized;
                    }
                }
                catch { /* biome lookup is best-effort; skip silently */ }
            }

            // ----- Speed -----
            if ((flags & EnrichmentFlags.Speed) != 0)
            {
                try { e.data["surfaceSpeed"]  = v.srfSpeed; }       catch { }
                try { e.data["orbitalSpeed"]  = v.obt_speed; }      catch { }
                try { e.data["verticalSpeed"] = v.verticalSpeed; }  catch { }
                try { if (v.mach > 0) e.data["mach"] = v.mach; }    catch { }
                try { if (v.geeForce > 0) e.data["gForce"] = v.geeForce; } catch { }
            }

            // ----- Orbit -----
            if ((flags & EnrichmentFlags.Orbit) != 0 && v.orbit != null)
            {
                try { e.data["apoapsis"]     = v.orbit.ApA; }           catch { }
                try { e.data["periapsis"]    = v.orbit.PeA; }           catch { }
                try { e.data["inclination"]  = v.orbit.inclination; }   catch { }
                try { e.data["eccentricity"] = v.orbit.eccentricity; }  catch { }
                try { e.data["period"]       = v.orbit.period; }        catch { }
            }

            // ----- State -----
            if ((flags & EnrichmentFlags.State) != 0)
            {
                try { e.data["mass"]         = v.GetTotalMass(); }       catch { }
                try { e.data["currentStage"] = v.currentStage; }         catch { }
                AggregateResources(e, v);
            }
        }

        /// <summary>Enrich an event from a ProtoVessel (recovery / unloaded vessel paths).
        /// Geo+State only - Speed and Orbit don't have well-defined values for an
        /// unloaded vessel sitting in the persistence layer.</summary>
        public static void EnrichWithVesselContext(EventEntry e, ProtoVessel pv, EnrichmentFlags flags)
        {
            if (e == null || pv == null || flags == EnrichmentFlags.None) return;

            // ----- Geo -----
            if ((flags & EnrichmentFlags.Geo) != 0)
            {
                try { e.data["latitude"]  = pv.latitude; }   catch { }
                try { e.data["longitude"] = pv.longitude; }  catch { }
                try { e.data["altitude"]  = pv.altitude; }   catch { }
                try
                {
                    // ProtoVessel doesn't have mainBody directly - look it up via
                    // the orbit snapshot's reference body index.
                    if (pv.orbitSnapShot != null
                        && FlightGlobals.Bodies != null
                        && pv.orbitSnapShot.ReferenceBodyIndex >= 0
                        && pv.orbitSnapShot.ReferenceBodyIndex < FlightGlobals.Bodies.Count)
                    {
                        var body = FlightGlobals.Bodies[pv.orbitSnapShot.ReferenceBodyIndex];
                        if (body != null)
                        {
                            var biome = ScienceUtil.GetExperimentBiome(body, pv.latitude, pv.longitude);
                            if (!string.IsNullOrEmpty(biome)) e.data["biome"] = biome;
                        }
                    }
                }
                catch { /* best-effort */ }
            }

            // ----- State -----
            // ProtoVessel doesn't expose a GetTotalMass() the way Vessel does,
            // and computing it from protoPartSnapshots + resource densities is
            // more work than it's worth for a recovery event - the resource
            // state at the moment-of-recovery has limited forward use anyway.
            // Skipping silently keeps the enrichment surface consistent (caller
            // still passes State, just gets no fields written).
        }

        // ----- Snapshot population from event.data ----------------------
        // Lifts enrichment fields off an event payload's `data` dict into the
        // typed top-level fields on VesselSnapshot / KerbalSnapshot. Preserves
        // existing snapshot values when the new event doesn't carry the key
        // (so a stage-activation event that only writes `mass` doesn't blank
        // an earlier `biome` recorded by a situation_change).

        public static void CopyEnrichmentToVesselSnapshot(JournalStore.VesselSnapshot snap, IDictionary<string, object> data)
        {
            if (snap == null || data == null) return;
            // Geo
            snap.biome         = ReadString (data, "biome",         snap.biome);
            snap.biomeDisplay  = ReadString (data, "biomeDisplay",  snap.biomeDisplay);
            snap.latitude      = ReadDouble (data, "latitude",      snap.latitude);
            snap.longitude     = ReadDouble (data, "longitude",     snap.longitude);
            snap.altitude      = ReadDouble (data, "altitude",      snap.altitude);
            // Motion
            snap.surfaceSpeed  = ReadDouble (data, "surfaceSpeed",  snap.surfaceSpeed);
            snap.orbitalSpeed  = ReadDouble (data, "orbitalSpeed",  snap.orbitalSpeed);
            snap.verticalSpeed = ReadDouble (data, "verticalSpeed", snap.verticalSpeed);
            // Orbit
            snap.apoapsis      = ReadDouble (data, "apoapsis",      snap.apoapsis);
            snap.periapsis     = ReadDouble (data, "periapsis",     snap.periapsis);
            snap.inclination   = ReadDouble (data, "inclination",   snap.inclination);
            snap.eccentricity  = ReadDouble (data, "eccentricity",  snap.eccentricity);
            snap.period        = ReadDouble (data, "period",        snap.period);
            // State
            snap.mass          = ReadDouble (data, "mass",          snap.mass);
            snap.currentStage  = ReadInt    (data, "currentStage",  snap.currentStage);
            snap.liquidFuel    = ReadDouble (data, "liquidFuel",    snap.liquidFuel);
            snap.oxidizer      = ReadDouble (data, "oxidizer",      snap.oxidizer);
            snap.electricCharge= ReadDouble (data, "electricCharge",snap.electricCharge);
            snap.monoPropellant= ReadDouble (data, "monoPropellant",snap.monoPropellant);
        }

        public static void CopyEnrichmentToKerbalSnapshot(JournalStore.KerbalSnapshot snap, IDictionary<string, object> data)
        {
            if (snap == null || data == null) return;
            snap.biome        = ReadString(data, "biome",        snap.biome);
            snap.biomeDisplay = ReadString(data, "biomeDisplay", snap.biomeDisplay);
            snap.latitude     = ReadDouble(data, "latitude",     snap.latitude);
            snap.longitude    = ReadDouble(data, "longitude",    snap.longitude);
            snap.altitude     = ReadDouble(data, "altitude",     snap.altitude);
        }

        // ----- Snapshot population from live game state -----------------
        // Used by the SwitchSave enrichment passes so snapshots can be brought
        // current without waiting for the next event to fire. Same fields, same
        // semantics - just sourced directly from the Vessel rather than from a
        // serialized event payload.

        public static void EnrichVesselSnapshotFromLive(JournalStore.VesselSnapshot snap, Vessel v, EnrichmentFlags flags)
        {
            if (snap == null || v == null || flags == EnrichmentFlags.None) return;
            // Reuse the event-payload helper as the canonical source of truth
            // for what each flag bucket writes - build a temporary event entry,
            // populate it, then copy the dict into the snapshot. Keeps both
            // code paths producing identical field sets.
            var tmp = new EventEntry();
            EnrichWithVesselContext(tmp, v, flags);
            CopyEnrichmentToVesselSnapshot(snap, tmp.data);
        }

        public static void EnrichKerbalSnapshotGeoFromVessel(JournalStore.KerbalSnapshot snap, Vessel v)
        {
            if (snap == null || v == null) return;
            var tmp = new EventEntry();
            EnrichWithVesselContext(tmp, v, EnrichmentFlags.Geo);
            CopyEnrichmentToKerbalSnapshot(snap, tmp.data);
        }

        // ----- Type-coerced data dict readers ---------------------------

        private static string ReadString(IDictionary<string, object> d, string key, string fallback)
        {
            if (!d.TryGetValue(key, out var v) || v == null) return fallback;
            var s = v as string;
            return string.IsNullOrEmpty(s) ? fallback : s;
        }
        private static double? ReadDouble(IDictionary<string, object> d, string key, double? fallback)
        {
            if (!d.TryGetValue(key, out var v) || v == null) return fallback;
            try { return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }
        private static int? ReadInt(IDictionary<string, object> d, string key, int? fallback)
        {
            if (!d.TryGetValue(key, out var v) || v == null) return fallback;
            try { return Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }

        // Walk the vessel's parts and roll up the four common resources we care
        // about for journal display: liquid fuel, oxidizer, electric charge,
        // monopropellant. Anything else gets ignored - the event payload would
        // get unwieldy if we recorded every modded resource.
        private static void AggregateResources(EventEntry e, Vessel v)
        {
            if (v?.parts == null) return;
            try
            {
                double lf = 0, ox = 0, ec = 0, mp = 0;
                foreach (var p in v.parts)
                {
                    if (p?.Resources == null) continue;
                    foreach (PartResource r in p.Resources)
                    {
                        switch (r.resourceName)
                        {
                            case "LiquidFuel":      lf += r.amount; break;
                            case "Oxidizer":        ox += r.amount; break;
                            case "ElectricCharge":  ec += r.amount; break;
                            case "MonoPropellant":  mp += r.amount; break;
                        }
                    }
                }
                e.data["liquidFuel"]       = lf;
                e.data["oxidizer"]         = ox;
                e.data["electricCharge"]   = ec;
                e.data["monoPropellant"]   = mp;
            }
            catch { /* one bad part shouldn't kill the whole enrichment */ }
        }
    }
}
