# SlaReminderDesk

Zero-LLM example comparing ephemeral actor `timer`s with durable repeating `reminder`s, cancellation, temporal liveness verification, and restart recovery in `aorg-server`.

## 1. Verify offline

```bash
aorg verify examples/SlaReminderDesk/sla-desk.aorg --fail-on-vacuity
```

To see the difference in the model checker, replace `reminder sla_breach` (and `on reminder` / `cancel reminder`) in [`sla-desk.aorg`](./sla-desk.aorg) with `timer sla_breach` and re-run `aorg verify`. Because ephemeral timers can be dropped on crash or deactivation, `EveryIncidentResolvesOrEscalates` fails with a counterexample trace.

## 2. Run in `aorg-server`

Start `aorg-server` with `json_dir` persistence. Actor state is written under `examples/SlaReminderDesk/data/actors/` and durable reminders under `examples/SlaReminderDesk/data/actors/_reminders/`:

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

curl -sS -X POST http://127.0.0.1:8080/v1/ingress/IncidentSlaActor/IncidentResolved \
  -H "Content-Type: application/json" -H "X-Sender: Responder" \
  -d '{"correlationId":"INC-1","payload":{"incident_id":"INC-1","summary":"Rolled back bad deploy"}}'
```

`GET http://127.0.0.1:8080/v1/state/IncidentSlaActor/INC-1` reports `resolved: true`, `escalated: false`, and the reminder file under `data/actors/_reminders/` is removed.

### Survive a process restart

Open `INC-2` and check the persisted reminder file:

```bash
curl -sS -X POST http://127.0.0.1:8080/v1/ingress/IncidentSlaActor/IncidentOpened \
  -H "Content-Type: application/json" -H "X-Sender: Monitor" \
  -d '{"correlationId":"INC-2","payload":{"incident_id":"INC-2","severity":"Sev1"}}'

ls examples/SlaReminderDesk/data/actors/_reminders/
```

1. Stop `aorg-server` with `Ctrl+C` within 3 seconds, before either callback fires.
2. Start `aorg-server` again with the same command.
3. Wait 15 to 25 seconds and query `GET http://127.0.0.1:8080/v1/state/IncidentSlaActor/INC-2`.

`nudge_count` stays `0` because `soft_nudge` was an in-memory timer. `escalated` becomes `true` and `escalation_level` reaches `2` across two repeating 10-second reminder ticks, then cancels the reminder and escalates to `OnCallLead`.
