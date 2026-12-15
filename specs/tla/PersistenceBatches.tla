---- MODULE PersistenceBatches ----
EXTENDS Integers, FiniteSets

CONSTANT Fault

Batches == 1..2
MaxAttempts == 2
InitialState == [count |-> 0, revision |-> 0]

\* Turn execution is serialized, but delivery/acknowledgement is not under
\* that lock. Store mutations operate on the CURRENT record, not a loaded copy.
VARIABLES alive, crashesLeft, requeuesLeft, loaded, snapshotPending,
          state, latestState, processed, pending, dead, attempts,
          delivered, acknowledged, deliveryState, context, created,
          now, rowUpdated, saved

vars == <<alive, crashesLeft, requeuesLeft, loaded, snapshotPending,
          state, latestState, processed, pending, dead, attempts,
          delivered, acknowledged, deliveryState, context, created,
          now, rowUpdated, saved>>

Init ==
  /\ alive = TRUE
  /\ crashesLeft = 1
  /\ requeuesLeft = 1
  /\ loaded = 0
  /\ snapshotPending = {}
  /\ state = InitialState
  /\ latestState = InitialState
  /\ processed = {}
  /\ pending = {}
  /\ dead = {}
  /\ attempts = [b \in Batches |-> 0]
  /\ delivered = {}
  /\ acknowledged = {}
  /\ deliveryState = [b \in Batches |-> InitialState]
  /\ context = [b \in Batches |-> 0]
  /\ created = [b \in Batches |-> 0]
  /\ now = 0
  /\ rowUpdated = 0
  /\ saved = FALSE

LoadTurn(b) ==
  /\ alive /\ loaded = 0 /\ b \notin processed
  /\ loaded' = b
  /\ snapshotPending' = pending
  /\ UNCHANGED <<alive, crashesLeft, requeuesLeft, state, latestState, processed,
                 pending, dead, attempts, delivered, acknowledged, deliveryState,
                 context, created, now, rowUpdated, saved>>

CommitTurn(b) ==
  /\ alive /\ loaded = b
  /\ state' = [state EXCEPT !.count = @ + 1]
  /\ latestState' = [latestState EXCEPT !.count = @ + 1]
  /\ processed' = processed \cup {b}
  /\ pending' = CASE Fault = "overwrite" -> {b}
                  [] Fault = "resurrect" -> snapshotPending \cup {b}
                  [] OTHER -> pending \cup {b}
  /\ context' = IF Fault = "rebind_context"
                THEN [i \in Batches |-> IF i \in pending' THEN b ELSE context[i]]
                ELSE [context EXCEPT ![b] = b]
  /\ created' = [created EXCEPT ![b] = now]
  /\ rowUpdated' = now
  /\ loaded' = 0
  /\ snapshotPending' = {}
  /\ UNCHANGED <<alive, crashesLeft, requeuesLeft, dead, attempts, delivered,
                 acknowledged, deliveryState, now, saved>>

\* This abstracts a state-only stash save or an upgrade. It cannot replace
\* outstanding work or rebind its original approval/correlation context.
SaveStateOnly ==
  /\ alive /\ loaded = 0 /\ processed /= {} /\ ~saved
  /\ state' = [state EXCEPT !.revision = 1]
  /\ latestState' = [latestState EXCEPT !.revision = 1]
  /\ saved' = TRUE
  /\ rowUpdated' = now
  /\ UNCHANGED <<alive, crashesLeft, requeuesLeft, loaded, snapshotPending, processed,
                 pending, dead, attempts, delivered, acknowledged, deliveryState,
                 context, created, now>>

Deliver(b) ==
  /\ alive /\ b \in pending /\ b \notin delivered
  /\ delivered' = delivered \cup {b}
  /\ deliveryState' = [deliveryState EXCEPT ![b] = state]
  /\ UNCHANGED <<alive, crashesLeft, requeuesLeft, loaded, snapshotPending, state,
                 latestState, processed, pending, dead, attempts, acknowledged,
                 context, created, now, rowUpdated, saved>>

FailDelivery(b) ==
  /\ alive /\ b \in pending /\ b \notin delivered /\ attempts[b] < MaxAttempts
  /\ attempts' = [attempts EXCEPT ![b] = @ + 1]
  /\ IF attempts'[b] >= MaxAttempts
     THEN /\ pending' = pending \ {b}
          /\ dead' = IF Fault = "drop_dead" THEN dead ELSE dead \cup {b}
          /\ rowUpdated' = now
     ELSE /\ pending' = pending
          /\ dead' = dead
          /\ rowUpdated' = rowUpdated
  /\ UNCHANGED <<alive, crashesLeft, requeuesLeft, loaded, snapshotPending, state,
                 latestState, processed, delivered, acknowledged, deliveryState,
                 context, created, now, saved>>

RequeueDead(b) ==
  /\ alive /\ b \in dead /\ requeuesLeft > 0
  /\ requeuesLeft' = requeuesLeft - 1
  /\ dead' = dead \ {b}
  /\ pending' = pending \cup {b}
  /\ attempts' = [attempts EXCEPT ![b] = 0]
  /\ rowUpdated' = now
  /\ UNCHANGED <<alive, crashesLeft, loaded, snapshotPending, state, latestState,
                 processed, delivered, acknowledged, deliveryState, context,
                 created, now, saved>>

Ack(b) ==
  /\ alive /\ b \in delivered /\ b \notin acknowledged
  /\ pending' = IF Fault = "clear_all" THEN {} ELSE pending \ {b}
  /\ state' = IF Fault = "ack_snapshot" THEN deliveryState[b] ELSE state
  /\ acknowledged' = acknowledged \cup {b}
  /\ rowUpdated' = now
  /\ UNCHANGED <<alive, crashesLeft, requeuesLeft, loaded, snapshotPending, latestState,
                 processed, dead, attempts, delivered, deliveryState, context,
                 created, now, saved>>

Tick ==
  /\ now < 2
  /\ now' = now + 1
  /\ UNCHANGED <<alive, crashesLeft, requeuesLeft, loaded, snapshotPending, state,
                 latestState, processed, pending, dead, attempts, delivered,
                 acknowledged, deliveryState, context, created, rowUpdated, saved>>

Crash ==
  /\ alive /\ crashesLeft > 0
  /\ alive' = FALSE
  /\ crashesLeft' = crashesLeft - 1
  /\ loaded' = 0
  /\ snapshotPending' = {}
  /\ UNCHANGED <<requeuesLeft, state, latestState, processed, pending, dead, attempts,
                 delivered, acknowledged, deliveryState, context, created,
                 now, rowUpdated, saved>>

Recover ==
  /\ ~alive
  /\ alive' = TRUE
  /\ UNCHANGED <<crashesLeft, requeuesLeft, loaded, snapshotPending, state, latestState,
                 processed, pending, dead, attempts, delivered, acknowledged,
                 deliveryState, context, created, now, rowUpdated, saved>>

RecoveryCandidates ==
  {b \in pending : (IF Fault = "row_age" THEN rowUpdated ELSE created[b]) < now}

Next ==
  \/ \E b \in Batches : LoadTurn(b) \/ CommitTurn(b) \/ Deliver(b) \/ FailDelivery(b) \/ RequeueDead(b) \/ Ack(b)
  \/ SaveStateOnly \/ Tick \/ Crash \/ Recover

Spec ==
  Init /\ [][Next]_vars
  /\ WF_vars(Recover)
  /\ WF_vars(SaveStateOnly)
  /\ \A b \in Batches :
       /\ WF_vars(LoadTurn(b))
       /\ WF_vars(CommitTurn(b))
       /\ WF_vars(Deliver(b))
       /\ WF_vars(Ack(b))

TypeOK ==
  /\ alive \in BOOLEAN /\ crashesLeft \in 0..1 /\ requeuesLeft \in 0..1
  /\ loaded \in 0..2 /\ snapshotPending \subseteq Batches
  /\ state \in [count : 0..2, revision : 0..1]
  /\ processed \subseteq Batches /\ pending \subseteq processed /\ dead \subseteq processed
  /\ pending \cap dead = {}
  /\ attempts \in [Batches -> 0..MaxAttempts]
  /\ acknowledged \subseteq delivered /\ delivered \subseteq processed
  /\ context \in [Batches -> 0..2] /\ created \in [Batches -> 0..2]
  /\ now \in 0..2 /\ rowUpdated \in 0..2 /\ saved \in BOOLEAN

NoBatchLost == processed \ acknowledged \subseteq pending \cup dead
NoBatchResurrected == (pending \cup dead) \cap acknowledged = {}
AckPreservesLatestState == state = latestState
OriginalContextPreserved == \A b \in pending \cup dead : context[b] = b
OldWorkRemainsDiscoverable == {b \in pending : created[b] < now} \subseteq RecoveryCandidates
EveryBatchEventuallyAcknowledged == <>(processed = Batches /\ pending = {} /\ saved)
====
