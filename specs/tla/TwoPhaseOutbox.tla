---- MODULE TwoPhaseOutbox ----
\* Formal TLA+ specification of auto-org's Two-Phase Outbox + Crash Recovery protocol
\* (implemented in `OrgStepKernel`, Orleans `OrgActorGrain`, and `AutoOrgLangGraphEngine`).
\*
\* Models:
\*   - At-least-once network delivery (arbitrary redeliveries and reordering)
\*   - Crash at ANY point (including between durable actor commit and external tool flush,
\*     or after external irreversible execution before clearing `pendingOutbox`)
\*   - Deterministic `IdempotencyKey` deduplication on the external irreversible boundary
EXTENDS Integers, FiniteSets

CONSTANTS Envelopes

VARIABLES
  inFlight,           \* Envelopes currently in the network (at-least-once delivery)
  processedEnvelopes, \* Durably committed envelope IDs (persisted atomically with state + pendingOutbox)
  appliedCount,       \* Durably committed actor state counter
  pendingOutbox,      \* Durably committed post-commit irreversible tool outbox entries
  extExecuted,        \* External irreversible system's idempotency store (keys executed)
  extEffectCount,     \* Function [e \in Envelopes -> Nat] counting actual external side effects
  actorAlive,         \* Whether the actor/grain process is currently up or crashed
  crashesRemaining    \* Finite crash budget so liveness holds under fairness

vars == <<inFlight, processedEnvelopes, appliedCount, pendingOutbox, extExecuted, extEffectCount, actorAlive, crashesRemaining>>

Init ==
  /\ inFlight = Envelopes
  /\ processedEnvelopes = {}
  /\ appliedCount = 0
  /\ pendingOutbox = {}
  /\ extExecuted = {}
  /\ extEffectCount = [e \in Envelopes |-> 0]
  /\ actorAlive = TRUE
  /\ crashesRemaining = 2

\* Phase 1: Atomic durable actor turn commit (deduplicated by `processedEnvelopes`)
CommitActorTurn(e) ==
  /\ actorAlive
  /\ e \in inFlight
  /\ IF e \in processedEnvelopes THEN
       \* Idempotent drop of duplicate redelivery
       /\ inFlight' = inFlight \ {e}
       /\ UNCHANGED <<processedEnvelopes, appliedCount, pendingOutbox, extExecuted, extEffectCount, actorAlive, crashesRemaining>>
     ELSE
       \* Single atomic write: state mutation + processedEnvelopes + pendingOutbox
       /\ processedEnvelopes' = processedEnvelopes \cup {e}
       /\ appliedCount' = appliedCount + 1
       /\ pendingOutbox' = pendingOutbox \cup {e}
       /\ inFlight' = inFlight \ {e}
       /\ UNCHANGED <<extExecuted, extEffectCount, actorAlive, crashesRemaining>>

\* Network may redeliver any already-seen envelope at any time (at-least-once transport)
RedeliverEnvelope(e) ==
  /\ e \in processedEnvelopes
  /\ e \notin inFlight
  /\ inFlight' = inFlight \cup {e}
  /\ UNCHANGED <<processedEnvelopes, appliedCount, pendingOutbox, extExecuted, extEffectCount, actorAlive, crashesRemaining>>

\* Phase 2A: External irreversible tool receives flush with deterministic IdempotencyKey `e`.
\* Notice: actor may crash BEFORE clearing `pendingOutbox` — next retry hits idempotency guard!
FlushOutboxToExternal(e) ==
  /\ actorAlive
  /\ e \in pendingOutbox
  /\ IF e \in extExecuted THEN
       \* External system deduplicates retry via IdempotencyKey -> no second side effect
       /\ UNCHANGED <<extExecuted, extEffectCount>>
     ELSE
       /\ extExecuted' = extExecuted \cup {e}
       /\ extEffectCount' = [extEffectCount EXCEPT ![e] = @ + 1]
  /\ UNCHANGED <<inFlight, processedEnvelopes, appliedCount, pendingOutbox, actorAlive, crashesRemaining>>

\* Phase 2B: Actor marks outbox item drained ONLY after external call succeeded
AckOutboxDrained(e) ==
  /\ actorAlive
  /\ e \in pendingOutbox
  /\ e \in extExecuted
  /\ pendingOutbox' = pendingOutbox \ {e}
  /\ UNCHANGED <<inFlight, processedEnvelopes, appliedCount, extExecuted, extEffectCount, actorAlive, crashesRemaining>>

\* Actor / Orleans grain crashes at any point (losing volatile memory, keeping durable state)
CrashActor ==
  /\ actorAlive
  /\ crashesRemaining > 0
  /\ actorAlive' = FALSE
  /\ crashesRemaining' = crashesRemaining - 1
  /\ UNCHANGED <<inFlight, processedEnvelopes, appliedCount, pendingOutbox, extExecuted, extEffectCount>>

\* Orleans / supervisor reactivates the actor from durable storage
RecoverActor ==
  /\ ~actorAlive
  /\ actorAlive' = TRUE
  /\ UNCHANGED <<inFlight, processedEnvelopes, appliedCount, pendingOutbox, extExecuted, extEffectCount, crashesRemaining>>

Next ==
  \/ \E e \in Envelopes : CommitActorTurn(e)
  \/ \E e \in Envelopes : RedeliverEnvelope(e)
  \/ \E e \in Envelopes : FlushOutboxToExternal(e)
  \/ \E e \in Envelopes : AckOutboxDrained(e)
  \/ CrashActor
  \/ RecoverActor

Fairness ==
  /\ WF_vars(RecoverActor)
  /\ \A e \in Envelopes :
       /\ WF_vars(CommitActorTurn(e))
       /\ WF_vars(FlushOutboxToExternal(e))
       /\ WF_vars(AckOutboxDrained(e))

Spec == Init /\ [][Next]_vars /\ Fairness

\* --- Safety Invariants ---
TypeOK ==
  /\ inFlight \subseteq Envelopes
  /\ processedEnvelopes \subseteq Envelopes
  /\ pendingOutbox \subseteq processedEnvelopes
  /\ extExecuted \subseteq processedEnvelopes
  /\ actorAlive \in BOOLEAN

NoDoubleCommit ==
  appliedCount = Cardinality(processedEnvelopes)

ExactlyOnceExternalEffect ==
  \A e \in Envelopes : extEffectCount[e] <= 1

NoUncommittedExternalSideEffect ==
  \A e \in Envelopes : extEffectCount[e] > 0 => e \in processedEnvelopes

\* --- Temporal Liveness ---
EventualAllExecutedAndDrained ==
  <>(processedEnvelopes = Envelopes /\ extExecuted = Envelopes /\ pendingOutbox = {})

====
