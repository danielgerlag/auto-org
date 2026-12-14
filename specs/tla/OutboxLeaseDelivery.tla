---- MODULE OutboxLeaseDelivery ----
\* Leased delivery of one committed outbox batch whose effects are NOT idempotent
\* (agent runs, human approval requests). Implemented by `OrgFabricEngine.TryLeaseBatchAsync`
\* over `IActorStateStore.TryClaimBatchAsync` (`autoorg_outbox_claims` in Postgres).
\*
\* Every replica may run the stale-outbox reaper: it loads a possibly stale snapshot of
\* pending batches, claims the batch lease, re-reads the store, and flushes only while the
\* batch is still pending. The holder renews its lease while flushing, so a lease only
\* lapses when its holder crashed. Acknowledgement removes the batch and its lease together.
EXTENDS Naturals, FiniteSets

CONSTANTS Replicas, Fault, MaxCrashes

None == "none"

VARIABLES pending, holder, alive, snap, claimed, flushing, flushed, effectRuns, crashes

vars == <<pending, holder, alive, snap, claimed, flushing, flushed, effectRuns, crashes>>

Init ==
  /\ pending = TRUE
  /\ holder = None
  /\ alive = [r \in Replicas |-> TRUE]
  /\ snap = [r \in Replicas |-> FALSE]
  /\ claimed = [r \in Replicas |-> FALSE]
  /\ flushing = [r \in Replicas |-> FALSE]
  /\ flushed = [r \in Replicas |-> FALSE]
  /\ effectRuns = 0
  /\ crashes = 0

Idle(r) == ~snap[r] /\ ~claimed[r] /\ ~flushing[r] /\ ~flushed[r]

LeaseFree == holder = None \/ ~alive[holder]

\* Reaper (or post-commit delivery) sees the batch as pending; the snapshot may go stale.
Load(r) ==
  /\ alive[r] /\ pending /\ Idle(r)
  /\ snap' = [snap EXCEPT ![r] = TRUE]
  /\ UNCHANGED <<pending, holder, alive, claimed, flushing, flushed, effectRuns, crashes>>

Claim(r) ==
  /\ alive[r] /\ snap[r] /\ ~claimed[r]
  /\ IF Fault = "no_claim" \/ LeaseFree
       THEN /\ claimed' = [claimed EXCEPT ![r] = TRUE]
            /\ holder' = IF Fault = "no_claim" THEN holder ELSE r
            /\ UNCHANGED snap
       ELSE /\ snap' = [snap EXCEPT ![r] = FALSE]
            /\ UNCHANGED <<claimed, holder>>
  /\ UNCHANGED <<pending, alive, flushing, flushed, effectRuns, crashes>>

\* Re-read the store under the lease; drop the lease if the batch is already acknowledged.
Recheck(r) ==
  /\ alive[r] /\ claimed[r] /\ ~flushing[r] /\ ~flushed[r]
  /\ IF pending \/ Fault = "no_recheck"
       THEN /\ flushing' = [flushing EXCEPT ![r] = TRUE]
            /\ UNCHANGED <<holder, snap, claimed>>
       ELSE /\ holder' = IF holder = r THEN None ELSE holder
            /\ snap' = [snap EXCEPT ![r] = FALSE]
            /\ claimed' = [claimed EXCEPT ![r] = FALSE]
            /\ UNCHANGED flushing
  /\ UNCHANGED <<pending, alive, flushed, effectRuns, crashes>>

Flush(r) ==
  /\ alive[r] /\ flushing[r] /\ ~flushed[r]
  /\ effectRuns' = effectRuns + 1
  /\ flushed' = [flushed EXCEPT ![r] = TRUE]
  /\ UNCHANGED <<pending, holder, alive, snap, claimed, flushing, crashes>>

Ack(r) ==
  /\ alive[r] /\ flushed[r]
  /\ pending' = FALSE
  /\ holder' = IF holder = r THEN None ELSE holder
  /\ snap' = [snap EXCEPT ![r] = FALSE]
  /\ claimed' = [claimed EXCEPT ![r] = FALSE]
  /\ flushing' = [flushing EXCEPT ![r] = FALSE]
  /\ flushed' = [flushed EXCEPT ![r] = FALSE]
  /\ UNCHANGED <<alive, effectRuns, crashes>>

Crash(r) ==
  /\ alive[r] /\ crashes < MaxCrashes
  /\ alive' = [alive EXCEPT ![r] = FALSE]
  /\ snap' = [snap EXCEPT ![r] = FALSE]
  /\ claimed' = [claimed EXCEPT ![r] = FALSE]
  /\ flushing' = [flushing EXCEPT ![r] = FALSE]
  /\ flushed' = [flushed EXCEPT ![r] = FALSE]
  /\ crashes' = crashes + 1
  /\ UNCHANGED <<pending, holder, effectRuns>>

Recover(r) ==
  /\ ~alive[r]
  /\ alive' = [alive EXCEPT ![r] = TRUE]
  /\ holder' = IF holder = r THEN None ELSE holder
  /\ UNCHANGED <<pending, snap, claimed, flushing, flushed, effectRuns, crashes>>

Next == \E r \in Replicas :
  Load(r) \/ Claim(r) \/ Recheck(r) \/ Flush(r) \/ Ack(r) \/ Crash(r) \/ Recover(r)

Spec == Init /\ [][Next]_vars
  /\ \A r \in Replicas :
       /\ WF_vars(Load(r)) /\ WF_vars(Claim(r)) /\ WF_vars(Recheck(r))
       /\ WF_vars(Flush(r)) /\ WF_vars(Ack(r)) /\ WF_vars(Recover(r))

TypeOK ==
  /\ pending \in BOOLEAN
  /\ holder \in Replicas \cup {None}
  /\ effectRuns \in 0..(MaxCrashes + Cardinality(Replicas) + 1)
  /\ crashes \in 0..MaxCrashes

\* Never two replicas executing the batch's effects at the same time.
SingleDeliverer == Cardinality({r \in Replicas : flushing[r]}) <= 1
\* An acknowledged batch is never flushed again.
NoRedeliveryAfterAck == \A r \in Replicas : flushing[r] => pending
\* Effects re-run only after a deliverer crashed mid-flush.
RedeliveryOnlyAfterCrash == effectRuns <= crashes + 1
EventuallyAcknowledged == <>(~pending)
====
