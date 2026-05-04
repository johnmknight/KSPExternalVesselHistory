# KSPExternalVesselHistory (KSPEVH)

In-game Kerbal Space Program 1.12.5 plugin that captures vessel and
kerbal history events as they happen, persists them as append-only
JSONL journals, and exposes them over MQTT (live event stream +
retained per-entity snapshots) and HTTP (queryable indexed history,
plus a Server-Sent-Events live stream and a bundled mission-control
test console).

Companion to:
- [KSPBridge](https://github.com/johnmknight/KSPBridge) — real-time
  MQTT vessel telemetry (current state).
- [KSPExternalVesselUtilities](https://github.com/johnmknight/KSPExternalVesselUtilities)
  (KSPEVU) — vessel geometry export to glTF over HTTP+MQTT (what the
  ship looks like).

The three together let any consumer assemble *what's happening now*
(KSPBridge), *what the ship looks like* (KSPEVU), and *what the ship
has done* (KSPEVH) for a single vessel — keyed on the same
`Vessel.id` / `persistentId` correlation fields, all over one MQTT
broker.

## Status — v0.2.0 (alpha)

The plugin builds, loads, hooks `GameEvents`, and writes JSONL
journals + retained MQTT snapshots. It is now save-aware (per-save
physical separation), branch-aware (each quickload/revert starts a
new branch so reload chronology stays clean), and ships a
self-contained mission-control test page served at
`http://localhost:8091/`.

Coverage of the full event catalogue is still partial — high-value
events (launch, situation change, SOI change, staging, recovery,
crash, crew board / EVA / transfer / killed, career milestones,
vessel destroy) are wired up; lineage (decouple/couple), science,
maneuvers, and several kerbal-career events remain TODO.

**Not yet ready for end-user installation.** Code is public for
review and feedback.

## What it captures

Every event records:

- `ut` — in-game universe time (seconds).
- `realTs` — wall-clock UTC ISO 8601 timestamp.
- `type` — one of the [event-type constants](src/KSPEVH/History/EventTypes.cs).
- `vesselPid` + `vesselPersistentId` — vessel correlation keys
  matching KSPBridge's wire format.
- `crew[]` — kerbal names involved (full vessel roster on
  vessel-state events; subject only on transitions).
- `data{}` — event-specific payload (body name, situation, altitude,
  experiment id, etc.).
- `branch` — branch identifier within the active save (see below).
- `category` — one of `"vessel"`, `"crew"`, `"transition"` —
  determines which journal file the event lands in.

Vessel events covered today: `vessel_observed`, `vessel_launched`,
`vessel_situation_changed`, `vessel_soi_changed`,
`vessel_stage_activated`, `vessel_recovered`, `vessel_destroyed`,
`vessel_crashed`.

Kerbal-transition events: `kerbal_boarded`, `kerbal_eva`,
`kerbal_transferred`, `kerbal_died`.

Cross-cutting: `progress_completed` (career milestones).

Planned: `vessel_decoupled` / `vessel_coupled` (lineage graph from
`onPartCouple` / `onPartUndock`), `vessel_renamed`,
`science_collected`, `maneuver_executed`, `kerbal_recruited` /
`kerbal_level_changed` / `kerbal_stranded` / `kerbal_recovered`.

## Save awareness, branching, and categorization

**Save awareness.** Every save is fully isolated on disk. KSP saves
named `default`, `Career_Hard`, `Sandbox_Test` each get their own
subdirectory under `data/saves/`. Vessel pids and kerbal names that
overlap between saves (very common — `Jebediah Kerman` shows up in
nearly every save) never share files. The plugin tracks
`HighLogic.SaveFolder` via the `onGameStateLoad` hook and routes
journal writes accordingly.

**Branching.** When you quickload (F9), revert flight, or load a
different save, KSP rewinds in-game time. Without branch awareness
the journal would have events at UT=1100 followed by events at
UT=1050, and "what happened most recently" would be ambiguous. The
plugin solves this by treating each reload as a new branch:
`currentBranch` increments, every subsequent event carries the new
branch id, snapshots reflect only the current branch. Older-branch
events stay in the JSONL files forever (append-only, crash-safe) but
are filtered out of "current state" projections. Branch boundaries
are recorded in `index.json.branches` with the real wall-clock
timestamp and reason (`"initial"`, `"game_state_load"`, or
`"ut_rollback_inferred"` from the safety-net heuristic).

**Event categorization.** Each emitted event carries a `category`
that determines which logs receive it:

| Category | Example types | Filed to |
|---|---|---|
| `vessel` | observed, launched, situation_changed, soi_changed, stage_activated | vessel JSONL only |
| `crew` | recruited, level_changed, stranded, observed | kerbal JSONL only |
| `transition` | boarded, eva, transferred, died, recovered/crashed/destroyed when crewed | both vessel and kerbal JSONLs |

Cross-filing is bounded by transition count (≤20 per typical
mission), so per-kerbal queries stay fast (single-file linear read)
without paying duplication tax on every staging or situation-change
event. Vessel-state events with crew aboard still update the kerbal
**snapshot** (so kerbals appear in the index the moment their ship
is observed) without copying the event line into the kerbal JSONL.

`crewHistory` on vessel snapshots and `vesselsServed` on kerbal
snapshots maintain the timeline join key — open entries (`toUt:
null`) mean "currently aboard"; transitions close them with the
reason (`eva`, `transferred`, `died`, `recovered`, `destroyed`).

## How it publishes

Two flavours, parallel to KSPBridge's pattern.

| Channel | Topic / Path | Retained | Purpose |
|---|---|---|---|
| MQTT | `ksp/history/event` | no | Streaming, one message per event. |
| MQTT | `ksp/history/vessel/<pid>/snapshot` | yes | Current vessel summary. |
| MQTT | `ksp/history/vessel/<pid>/recent` | yes | Last N vessel events. |
| MQTT | `ksp/history/k