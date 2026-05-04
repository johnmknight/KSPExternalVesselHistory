# Changelog

All notable changes to KSPExternalVesselHistory are documented here.
Format is loose [Keep a Changelog](https://keepachangelog.com/), versioning is
[Semantic Versioning](https://semver.org/) keyed on the wire format and HTTP API.

## [Unreleased]

### Added
- **Kerbal portrait capture.** When a kerbal appears in KSP's
  `KerbalPortraitGallery` (bottom-right of the Flight scene during a
  crewed mission), the plugin snapshots the RenderTexture and writes a
  PNG to `data/saves/<save>/kerbals/portraits/<name>.png`. Per-save
  cache. Polled every ~3 seconds; captures only kerbals not already
  cached.
- New HTTP route `GET /save/<save>/kerbal/<name>/portrait.png` (also
  unprefixed alias `/kerbal/<name>/portrait.png`). Serves the captured
  PNG if present, otherwise the bundled silhouette fallback at
  `WebRoot/img/no-portrait.svg` with `image/svg+xml` content type. The
  route never 404s, so `<img>` tags pointing at it always render.
- Bundled `WebRoot/img/no-portrait.svg` — kerbal-shaped silhouette with
  "NO IMAGE" caption, mission-control aesthetic.
- `WebRoot/career.html` — Astronaut Career page served by the plugin
  at `http://localhost:8091/career.html`. Trading-card-style grid:
  cards deal in with staggered 3D animation, click-to-flip to a
  mission record. Roster from `/kerbals.json`, portraits from
  `/kerbal/<name>/portrait.png`, back-of-card details lazy-loaded
  from `/kerbal/<name>` on first flip. Linked from the test page
  header. Replaces the prototypes/career-cards.html design preview.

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
