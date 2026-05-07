# Changelog

All notable changes to KSPExternalVesselHistory are documented here.
Format is loose [Keep a Changelog](https://keepachangelog.com/), versioning is
[Semantic Versioning](https://semver.org/) keyed on the wire format and HTTP API.

## [Unreleased]

(no changes since 0.3.0)

## [0.3.0] — 2026-05-06

Major release: career page lifts off. Kerbal identity and live position
on every snapshot, full geo / motion / orbit / state enrichment on every
vessel event, and a filterable, groupable astronaut roster in the browser.

### Added

#### Career page (`http://localhost:8091/career.html`)

- Trading-card-style astronaut grid. Cards deal in with a staggered 3D
  animation; click-to-flip reveals a mission record on the back.
  Front: portrait + name + JOB · LEVEL · ♂/♀ role line + EVENTS / UT
  counters. Back: full snapshot stats including `vesselsServed[]`
  history with vessel names.
- **Filter toolbar.** Two filter rows (TYPE: All / Crew / Tourist /
  Applicant / Unowned, STATUS: All / Available / Assigned / Dead /
  Missing), AND-combined across rows, multi-select within each row.
  An **ACTIVE** preset chip resets to Crew + (Available, Assigned).
  Selection persists across reloads via `localStorage`.
- **Section grouping.** GROUP BY: VESSEL (default — vessel name as
  amber section header, "In orbit around Duna" as cyan sublabel) or
  BODY (Kerbin first, then Mun/Minmus/etc) or NONE (flat grid).
  Kerbals not currently aboard a vessel land in a "Kerbal Space Center"
  section at the bottom.
- **Vessel locations rendered as natural-language phrases.** Combines
  `currentSituation` + `currentBody` + `biomeDisplay` into headlines
  like "Landed in Mun Highlands", "In orbit around Duna",
  "Splashed down in Kerbin Shores", "Pre-launch on Kerbin",
  "Sub-orbital around Eve", "Escaping Kerbol", "Docked in orbit of
  Minmus".

#### Kerbal identity / classification / live position

- `KerbalSnapshot.trait` / `experienceLevel` / `gender` — lifted from
  the live `ProtoCrewMember` at write time and during the SwitchSave
  enrichment pass.
- `KerbalSnapshot.type` / `rosterStatus` — `KerbalType`
  (Crew / Tourist / Applicant / Unowned) and `RosterStatus`
  (Available / Assigned / Dead / Missing) as strings. Lets consumers
  filter "show me only hired crew that's currently flying".
- `KerbalSnapshot.currentVesselPid` / `currentVesselName` /
  `currentBody` / `currentSituation` — live vessel-aboard state for
  Assigned kerbals. Blank when at KSC / KIA / MIA. Resolved by
  scanning `FlightGlobals.Vessels` and `protoVessels`.
- `KerbalSnapshot.biome` / `biomeDisplay` / `latitude` / `longitude` /
  `altitude` — geo position via the current vessel.
- All of the above mirrored into `KerbalSummary`, so `/kerbals.json`
  carries them too without per-kerbal API fetches.

#### Vessel snapshot enrichment

- `VesselSnapshot.vesselName` — durable top-level field, set from
  event payloads (preserve-on-absent: events that don't carry a name
  don't blank the prior value). Old `data["name"]` still works as a
  legacy fallback.
- `VesselSnapshot.currentBody` — body the vessel is around.
- `VesselSnapshot.biome` / `biomeDisplay` / `latitude` / `longitude` /
  `altitude` — geo.
- `VesselSnapshot.surfaceSpeed` / `orbitalSpeed` / `verticalSpeed` —
  motion.
- `VesselSnapshot.apoapsis` / `periapsis` / `inclination` /
  `eccentricity` / `period` — orbit.
- `VesselSnapshot.mass` / `currentStage` / `liquidFuel` / `oxidizer` /
  `electricCharge` / `monoPropellant` — state. Numeric fields are
  nullable (`double?` / `int?`) so consumers can tell "never observed
  for this vessel" from "observed and 0".
- `VesselServedEntry.vesselName` — kerbal `vesselsServed[]` entries
  remember the vessel name at mission time. Rename-safe: future renames
  don't retroactively rewrite history.

#### Event payload enrichment

- New `EventEnrichment` helper class
  (`src/KSPEVH/History/EventEnrichment.cs`) with `[Flags]
  EnrichmentFlags { Geo, Speed, Orbit, State }` and a single
  `EnrichWithVesselContext(EventEntry, Vessel, EnrichmentFlags)` call
  site. Adding a new field is one line in the helper and it flows
  through every event handler that opted in.
- Tier 1 enrichment (full Geo + Speed + Orbit + State) on:
  `vessel_observed`, `vessel_situation_changed`.
- Tier 1 enrichment (Geo + Speed + State; no orbit since degenerate)
  on: `vessel_launched`, `vessel_crashed`, `kerbal_died`.
- Tier 2 enrichment on: `vessel_soi_changed` (Speed + Orbit),
  `vessel_recovered` (Geo + State, ProtoVessel overload),
  `vessel_destroyed` (Geo + Speed),
  `vessel_stage_activated` (State).
- Field names match across all events: `biome`, `biomeDisplay`,
  `latitude`, `longitude`, `altitude`, `radarAltitude`, `surfaceSpeed`,
  `orbitalSpeed`, `verticalSpeed`, `mach`, `gForce`, `apoapsis`,
  `periapsis`, `inclination`, `eccentricity`, `period`, `mass`,
  `currentStage`, `liquidFuel`, `oxidizer`, `electricCharge`,
  `monoPropellant`.
- All field reads wrapped in per-field `try` / `catch` so a single
  bad accessor never fails the whole enrichment, and a failed
  enrichment never blocks the underlying event from being recorded.

#### Kerbal portrait capture

- When a kerbal appears in KSP's `KerbalPortraitGallery` (bottom-right
  of the Flight scene during a crewed mission), the plugin snapshots
  the live RenderTexture and writes a PNG to
  `data/saves/<save>/kerbals/portraits/<name>.png`. Per-save cache.
  Polled every ~3 seconds; captures only kerbals not already cached.
- New HTTP route `GET /save/<save>/kerbal/<name>/portrait.png` (also
  unprefixed alias `/kerbal/<name>/portrait.png`). Serves the captured
  PNG if present, otherwise the bundled silhouette fallback at
  `WebRoot/img/no-portrait.svg`. The route never 404s, so `<img>` tags
  pointing at it always render.
- Bundled `WebRoot/img/no-portrait.svg` — kerbal-shaped silhouette
  with "NO IMAGE" caption, mission-control aesthetic.

#### SwitchSave enrichment passes

- `EnrichKerbalSnapshotsFromRoster` runs on every save load: walks
  every kerbal snapshot and rewrites identity + classification + live
  position fields from the live `CrewRoster`. Backfills snapshots
  written before the upgrade without waiting for a fresh in-game
  event to touch each kerbal individually.
- `EnrichVesselSnapshotsFromGameState` runs on every save load: walks
  every vessel snapshot and rewrites name / body / full enrichment
  fields from `flightState.protoVessels` and `FlightGlobals.Vessels`.
- Both passes are pure read-from-game-state into snapshot files. No
  game-state mutation, idempotent across runs.

### Fixed

- **Portrait capture never produced actual images on KSP 1.12.5.** Two
  root causes identified by reflecting on `Assembly-CSharp.dll`:
  (1) `KerbalPortrait.crewMember` is a `Kerbal` wrapper, not a
  `ProtoCrewMember` — the prior probe's pattern match `is
  ProtoCrewMember` therefore failed silently on every portrait,
  `GetCrewMember` returned null, and the scan loop continued before
  reaching capture.
  (2) `KerbalPortrait` doesn't expose a `RenderTexture` field — the
  texture lives at `Kerbal.avatarTexture`, with `Kerbal.kerbalCam` as
  fallback. The crew lookup now probes `crewPcm` (the actual
  ProtoCrewMember property) first; the texture lookup walks
  `crewMember (Kerbal) → avatarTexture`.
  Plus a follow-on timing fix: `avatarTexture` was zeroed at read time
  because the IVA camera hadn't drawn into it yet on the same frame
  as the 3-second poll. `ForceKerbalCamRender` now invokes
  `Camera.Render()` synchronously before `ReadPixels`.
  Verified in-game on KSP 1.12.5: six unique kerbals captured at
  256x256, file sizes 93–103 KB, distinct SHA-256 hashes.

### Changed

- `KerbalSnapshot` schema extended with the identity / classification
  / live position / geo fields above. Backwards compatible: snapshots
  written by 0.2.x are still readable; new fields are populated by the
  SwitchSave enrichment pass on first 0.3.0 launch.
- `VesselSnapshot` schema extended (see Added). Same backward-compat
  story.
- `KerbalSummary` extended to mirror the new identity / position
  fields, so `/kerbals.json` consumers can filter and group without
  per-kerbal `/kerbal/<name>` fetches.
- `VesselSummary.name` now prefers the new top-level `vesselName`
  field over the legacy `data["name"]`. Falls back to legacy data when
  the snapshot was written before the field existed.
- `VesselServedEntry` schema gained `vesselName`.
- Every event from the 9 instrumented handlers now carries a richer
  `data` payload (see Added → Event payload enrichment for the
  field set).

## [0.2.0] — 2026-05-04

Major architectural pass. Save-aware, branch-aware, categorized journals.
Newtonsoft.Json removed; MiniJSON embedded.

### Added
- **Per-save physical separation.** Every KSP save gets its own subdirectory
  under `data/saves/<HighLogic.SaveFolder>/`. Vessel pids and kerbal names
  that overlap between saves no longer collide. Switching saves in-game
  routes journal writes to the new subdirectory automatically via
  `GameEvents.onGameStateLoad`.
- **Branch awareness.** Each quickload (F9), revert flight, or main-menu
  reload increments the active save's `currentBranch`. Every event carries a
  `branch` field. Snapshots reflect only the current branch; older-branch
  events stay in the JSONL files (append-only, crash-safe) but are filtered
  out of "current state" projections. Branch boundaries are recorded in
  `index.json.branches` with reason (`"initial"`, `"game_state_load"`, or
  `"ut_rollback_inferred"` from the safety-net heuristic).
- **Event categorization** (`vessel`, `crew`, `transition`) determines which
  logs an event lands in. Eliminates the prior write-amplification where
  every vessel-state event was filed once per crew member.
- **Crew history bookkeeping.** `VesselSnapshot.crewHistory[]` and
  `KerbalSnapshot.vesselsServed[]` track who was on which vessel and when,
  enabling the new server-side join endpoint.
- **Mission-control test page** (`http://localhost:8091/`) — single
  self-contained HTML console with status LEDs, vessels/kerbals lists,
  live SSE event ticker, click-through detail panel.
- **Server-Sent Events** stream at `GET /stream` — every recorded event
  pushed to all subscribers in real time.
- **Save-scoped HTTP routes**: `/saves.json`, `/save/<save>/vessels.json`,
  `/save/<save>/kerbal/<name>/events`, `/save/<save>/kerbal/<name>/full`
  (server-side join), and a `?branch=N` query parameter on the events
  routes.
- **Forensic traversal guide** in the README — direct PowerShell queries
  against the on-disk JSONL and snapshot files for manual investigation.
- Migration: pre-save-aware data at the old flat layout (`data/index.json`,
  `data/vessels/`, `data/kerbals/`) is moved to `data/saves/_premigration/`
  on first launch of v0.2.0.

### Changed
- **JSON serialization** — replaced Newtonsoft.Json with embedded MiniJSON.
  Newtonsoft's `JsonWriter` static constructor requires
  `System.Runtime.Serialization v4.0.0.0` which Unity 2019.4's Mono cannot
  resolve. Both v12.x and v13.x of Newtonsoft hit this on KSP 1.12.
  MiniJSON has zero external dependencies; this class of failure cannot
  recur. ~700 KB removed from the release zip.
- `EventEntry` schema gained `branch` and `category` fields.
- `VesselSnapshot` gained `branchAtLastEvent` and `crewHistory[]`.
- `KerbalSnapshot` gained `branchAtLastEvent` and `vesselsServed[]`.
- `IndexFile` gained `currentBranch` and `branches[]`.
- HTTP routes are now save-scoped under `/save/<name>/...`. Unprefixed
  routes (`/vessels.json`, `/kerbal/<name>/events`, etc.) default to the
  active save for backward compatibility.
- `/health` reports `currentSave` and `currentBranch`.
- Vessel-state events with crew aboard now update kerbal snapshots and
  `vesselsServed` entries WITHOUT filing the event line into the kerbal
  JSONL (snapshot-only update). This makes kerbals appear in the index the
  moment their ship is observed, while keeping per-kerbal logs clean.

### Removed
- Newtonsoft.Json bundled DLL — gone from `GameData/KSPEVH/Plugins/`.
  Plugin is ~700 KB lighter on disk.

## [0.1.0] — 2026-04 (initial scaffold)

- Plugin loads, hooks the highest-value `GameEvents`, writes JSONL journals,
  publishes retained MQTT snapshots, exposes stub HTTP routes.
- 12 GameEvents hooks: vessel create/destroy, launch, situation change, SOI
  change, stage activate, recovery, crash, crew board/EVA/transfer/killed,
  career milestones.
- Bundled MQTTnet + Newtonsoft.Json. (Newtonsoft removed in 0.2.0.)
- HTTP routes returned stub JSON; real implementations landed in 0.2.0.
