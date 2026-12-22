---
title: SLA Reminder Desk
description: Zero-LLM example comparing ephemeral actor timers with durable repeating reminders, temporal liveness verification, and restart recovery in aorg-server.
---

# SLA Reminder Desk

[`examples/SlaReminderDesk/`](https://github.com/danielgerlag/auto-org/tree/main/examples/SlaReminderDesk) runs without LLMs or custom host code. It compares ephemeral `timer`s and durable `reminder`s in both `aorg verify` and `aorg-server`.

## 1. The spec (`sla-desk.aorg`)

`IncidentSlaActor[incident_id: Id]` tracks one incident per key. Opening an incident schedules two post-commit callbacks:

- `timer soft_nudge after 5s`: in-memory ping. It may be dropped if the process restarts.
- `reminder sla_breach after 15s every 10s`: durable repeating escalation persisted alongside actor state. It survives restarts, fires up to twice, cancels itself, and escalates to `OnCallLead`.

```aorg
org SlaReminderDesk version "1.0.0"

enum Severity {Sev1, Sev2}

msg IncidentOpened(incident_id: Id, severity: Severity)
msg IncidentResolved(incident_id: Id, summary: Str)
msg NudgeSent(incident_id: Id, nudge_count: Int)
msg SlaBreached(incident_id: Id, escalation_level: Int)
msg IncidentClosed(incident_id: Id, escalated: Bool, escalation_level: Int)

role OnCallLead sla 1h timeout expire

actor IncidentSlaActor[incident_id: Id] {
  state {
    opened = false
    resolved = false
    escalated = false
    nudge_count = 0
    escalation_level = 0
  }

  on o: IncidentOpened from Monitor {
    require !opened && !resolved
    opened = true
    timer soft_nudge after 5s
    reminder sla_breach after 15s every 10s
  }

  on timer soft_nudge {
    require opened && !resolved
    nudge_count = nudge_count + 1
    emit NudgeSent(incident_id, nudge_count) -> External
  }

  on reminder sla_breach {
    require opened && !resolved && escalation_level < 2
    escalation_level = escalation_level + 1
    escalated = true
    emit SlaBreached(incident_id, escalation_level) -> External
    if escalation_level >= 2 {
      cancel reminder sla_breach
      cancel timer soft_nudge
      escalate OnCallLead reason "Incident breached SLA twice without resolution"
    }
  }

  on r: IncidentResolved from Responder {
    require opened && !resolved
    resolved = true
    cancel timer soft_nudge
    cancel reminder sla_breach
    emit IncidentClosed(incident_id, escalated, escalation_level) -> External
  }
}

verify SlaGuarantees {
  bounds {
    Id: {"INC-1"}
    max_mailboxes: 4
    max_repeat_ticks: 2
    max_world_inputs_per_key: 1
  }

  input Monitor: IncidentOpened -> IncidentSlaActor
  input Responder: IncidentResolved -> IncidentSlaActor

  for IncidentSlaActor {
    invariant EscalationCapped: escalation_level <= 2
    invariant EscalatedConsistent: (escalation_level > 0) == escalated
    invariant NoEscalationBeforeOpen: escalation_level > 0 implies opened
    invariant NoNudgeBeforeOpen: nudge_count > 0 implies opened
  }

  temporal EveryIncidentResolvesOrEscalates:
    eventually forall i in IncidentSlaActor: i.resolved || i.escalated
}
```

## 2. Verify offline

Run the verifier from the repository root:

```bash
aorg verify examples/SlaReminderDesk/sla-desk.aorg --fail-on-vacuity
```

All four handlers and five properties pass:

```aorg-output
[PARSE]  SlaReminderDesk v1.0.0 | contract=6f7cff509f32 | law=d958bc4d66b5
[STATIC] PASS (0 warning(s))
[MODEL]  SlaGuarantees: PASS (states=39, transitions=64, 47ms)
  [PROPERTY] SlaGuarantees.EscalationCapped (invariant, bfs, exhaustive finite): PROVED
  [PROPERTY] SlaGuarantees.EscalatedConsistent (invariant, bfs, exhaustive finite): PROVED
  [PROPERTY] SlaGuarantees.NoEscalationBeforeOpen (invariant, bfs, exhaustive finite): PROVED
  [PROPERTY] SlaGuarantees.NoNudgeBeforeOpen (invariant, bfs, exhaustive finite): PROVED
  [PROPERTY] SlaGuarantees.EveryIncidentResolvesOrEscalates (temporal, bfs, exhaustive finite): PROVED
[COVER]  handlers=4/4 branches=2/2 decision_rows=0/0 vacuous_invariants=0 vacuous_temporals=0 keys=IncidentSlaActor:1
[OK]     Verification completed.
```

### Why liveness requires `reminder`

Replace `reminder sla_breach` (in `reminder`, `on reminder`, and `cancel reminder`) with `timer sla_breach` and re-run `aorg verify`. The model checker allows ephemeral timers to drop on crash or grain deactivation, so `EveryIncidentResolvesOrEscalates` fails:

```aorg-output
VIOLATION: [TemporalLiveness] EveryIncidentResolvesOrEscalates
  IncidentSlaActor[INC-1] violates i.resolved || i.escalated  [i.resolved=false, i.escalated=false]
  Step 4: [IncidentSlaActor[INC-1]] on IncidentOpened from Monitor
      ~ IncidentSlaActor[INC-1].opened: false -> true
      ~ timers: {} -> {IncidentSlaActor[INC-1].sla_breach*, IncidentSlaActor[INC-1].soft_nudge}
  Step 5: [Timer:IncidentSlaActor[INC-1]] timer sla_breach lost (ephemeral crash/deactivation)
      ~ timers: {IncidentSlaActor[INC-1].sla_breach*, IncidentSlaActor[INC-1].soft_nudge} -> {IncidentSlaActor[INC-1].soft_nudge}
  Step 6: [IncidentSlaActor[INC-1]] on timer soft_nudge
      ~ IncidentSlaActor[INC-1].nudge_count: 0 -> 1
      ~ timers: {IncidentSlaActor[INC-1].soft_nudge} -> {}
```

Restore `reminder sla_breach` before running the server.

## 3. Run in `aorg-server`

Reminders follow the `[actors]` persistence backend automatically (see [Persistence & Recovery](/persistence#durable-actor-reminders-ireminderstore-reminderscheduler)). `examples/SlaReminderDesk/bindings/aorg.dev.toml` uses `json_dir`:

```toml
[actors]
backend = "json_dir"
path = "../data/actors"

[server]
role_task_mode = "deferred"
```

Start `aorg-server`:

```bash
aorg-server \
  --spec examples/SlaReminderDesk/sla-desk.aorg \
  --bindings examples/SlaReminderDesk/bindings/aorg.dev.toml \
  --port 8080 --ui --watch
```

Open Mission Control at `http://127.0.0.1:8080/mission`.

### Cancel before the deadline

Open `INC-1`, wait about 6 seconds for `soft_nudge`, then resolve it before the 15-second SLA deadline:

```bash
curl -sS -X POST http://127.0.0.1:8080/v1/ingress/IncidentSlaActor/IncidentOpened \
  -H "Content-Type: application/json" -H "X-Sender: Monitor" \
  -d '{"correlationId":"INC-1","payload":{"incident_id":"INC-1","severity":"Sev1"}}'

# After ~6s (before 15s):
curl -sS -X POST http://127.0.0.1:8080/v1/ingress/IncidentSlaActor/IncidentResolved \
  -H "Content-Type: application/json" -H "X-Sender: Responder" \
  -d '{"correlationId":"INC-1","payload":{"incident_id":"INC-1","summary":"Rolled back bad deploy"}}'
```

Query the actor state:

```bash
curl -sS http://127.0.0.1:8080/v1/state/IncidentSlaActor/INC-1
```

`resolved` is `true`, `escalated` is `false`, `nudge_count` is `1`, and `cancel reminder sla_breach` removed the file under `examples/SlaReminderDesk/data/actors/_reminders/`.

### Survive a process restart

Open `INC-2` and list the persisted reminder directory:

```bash
curl -sS -X POST http://127.0.0.1:8080/v1/ingress/IncidentSlaActor/IncidentOpened \
  -H "Content-Type: application/json" -H "X-Sender: Monitor" \
  -d '{"correlationId":"INC-2","payload":{"incident_id":"INC-2","severity":"Sev1"}}'

ls examples/SlaReminderDesk/data/actors/_reminders/
```

1. Stop `aorg-server` with `Ctrl+C` within 3 seconds, before either callback fires.
2. Start `aorg-server` again with the same command.
3. Wait 15 to 25 seconds and query `INC-2`:

```bash
curl -sS http://127.0.0.1:8080/v1/state/IncidentSlaActor/INC-2
```

- `nudge_count` stays `0` because `soft_nudge` was an in-memory timer lost on exit.
- `escalated` is `true` and `escalation_level` reaches `2` across two 10-second reminder ticks, then `cancel reminder sla_breach` deletes the reminder file and `escalate OnCallLead` records the escalation.

## Production storage

Switching `[actors]` in `bindings/aorg.<env>.toml` from `json_dir` to `postgres`, `azure_table`, `cosmos`, or `--cluster orleans` moves reminders to distributed storage without changing `sla-desk.aorg` (`FOR UPDATE SKIP LOCKED` and `LISTEN/NOTIFY` on Postgres, ETag leases on Azure Table and Cosmos, or Orleans `IRemindable`). See [Persistence & Recovery](/persistence#durable-actor-reminders-ireminderstore-reminderscheduler).
