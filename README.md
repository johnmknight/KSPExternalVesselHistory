# KSPExternalVesselHistory (KSPEVH)

In-game Kerbal Space Program 1.12.5 plugin that captures vessel and
kerbal history events as they happen, persists them as append-only
JSONL journals, and exposes them over MQTT (live event stream +
retained per-entity snapshots) and HTTP (queryable indexed history)
for external consumers.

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

## Status — v0.1.0 (alpha scaffold)

Plugin builds, loads, hooks the right `GameEvents`, and writes JSONL
journals + retained MQTT snapshots. Coverage of the full event
catalogue is partial — high-value events (launch, situation change,
SOI change, staging, recovery, crash, crew board / EVA / transfer /
killed, career milestones, vessel destroy) are wired up; the rest
are TODO. HTTP routes are stubs returning empty JSON until the
journal-read implementations land.

**Not yet ready for end-user installation.** Code is public for
review and feedback.

## What it captures

Every event records:

- `ut` — in-game universe time (seconds).
- `realTs` — wall-clock UTC ISO 8601 timestamp.
- `type` — one of the [event-type constants](src/KSPEVH/History/EventTypes.cs).
- `vesselPid` + `vesselPersistentId` — vessel correlation keys
  matching KSPBridge's wire format.
- `crew[]` — kerbal names involved; the journal store files the
  event under each one's per-kerbal log so cross-references work
  from either side.
- `data{}` — event-specific payload (body name, situation, altitude,
  experiment id, etc.).

Vessel events covered today: `vessel_observed`, `vessel_launched`,
`vessel_situation_changed`, `vessel_soi_changed`,
`vessel_stage_activated`, `vessel_recovered`, `vessel_destroyed`,
`vessel_crashed`.

Kerbal events covered today: `kerbal_boarded`, `kerbal_eva`,
`kerbal_transferred`, `kerbal_died`.

Cross-cutting: `progress_completed` (career milestones).

Planned for later: `vessel_decoupled` / `vessel_coupled` (lineage
graph from `onPartCouple` / `onPartUndock`), `vessel_renamed`,
`science_collected`, `maneuver_executed`, `kerbal_recruited` /
`kerbal_level_changed` / `kerbal_stranded` / `kerbal_recovered`.

## How it publishes

Two flavours, parallel to KSPBridge's pattern:

| Channel | Topic / Path | Retained | Purpose |
|---|---|---|---|
| MQTT | `ksp/history/event` | no | Streaming, one message per event. |
| MQTT | `ksp/history/vessel/<pid>/snapshot` | yes | Current vessel summary. |
| MQTT | `ksp/history/vessel/<pid>/recent` | yes | Last N vessel events (configurable, default 50). |
| MQTT | `ksp/history/kerbal/<name>/snapshot` | yes | Current kerbal summary. |
| MQTT | `ksp/history/kerbal/<name>/recent` | yes | Last N kerbal events. |
| MQTT | `ksp/history/_bridge/status` | yes | Online flag + version, with LWT on disconnect. |
| HTTP | `GET /vessels.json`, `GET /kerbals.json` | — | Master indices. |
| HTTP | `GET /vessel/<pid>/history.json[?since&until&limit]` | — | Range-queryable full timeline. |
| HTTP | `GET /vessel/<pid>/history.jsonl` | — | Newline-delimited streaming. |
| HTTP | `GET /vessel/<pid>/lineage.json` | — | Ancestry graph (planned). |
| HTTP | `GET /kerbal/<name>/career.json` | — | Career-spanning event log. |

Bulky reads go through HTTP; MQTT carries small notifications and
retained per-entity summaries. Same split-of-roles KSPEVU uses for
geometry (`.glb` over HTTP, `ready` notification over MQTT).

## On-disk layout

```
GameData/KSPEVH/data/
├── index.json                          master vessel + kerbal list
├── vessels/
│   ├── <pid>.json                      snapshot
│   └── <pid>.events.jsonl              append-only event log
└── kerbals/
    ├── <name>.json                     snapshot
    └── <name>.events.jsonl             career-spanning event log
```

JSONL (one event per line) was chosen over a single big JSON because:

- Append is constant-cost regardless of log size (`File.AppendAllText`
  vs parse-mutate-rewrite).
- Survives partial writes — a crash mid-write corrupts only the last
  line, not the entire log.
- Streams cleanly over HTTP for consumers that want incremental
  reads.

A future patch may add a SQLite mode for very long-running saves;
the JSONL format stays as the canonical interchange format and
default storage. A separate "history aggregator" mod could
consolidate JSONL across saves into a queryable database.

## Settings

`GameData/KSPEVH/Settings.cfg`:

```
KSPEVH
{
    broker_host  = localhost
    broker_port  = 1883
    topic_prefix = ksp/history
    client_id    = kspevh
    http_port    = 8091
    data_dir     = data
    recent_events_count = 50
}
```

The defaults assume Mosquitto running on the same machine as KSP
(matching the KSPBridge convention). For a remote broker, point
`broker_host` at its hostname or IP.

## Building

Same conventions as KSPBridge / KSPEVU: requires Visual Studio
2022 or 2026 with .NET desktop development workload + .NET
Framework 4.7.1 targeting pack. `dotnet build -c Release` works
too. Post-build target deploys DLLs + `Settings.cfg` (only if
missing) + `KSPEVH.version` + `LICENSE` + `THIRD-PARTY-NOTICES.md`
to `<KSP install>/GameData/KSPEVH/`.

## License

MIT. See [LICENSE](LICENSE).

Bundled libraries: see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
