---- MODULE InternalDeliveryFlowControl ----
\* Non-blocking, checkpointed flow control for two-phase outbox delivery (Issue #55).
\*
\* Two actors A and B have committed outbox batches forming a 2-cycle:
\*   - Batch b1 (actor A) has 3 ordered effects: 1 = append_memory, 2 = agent_run, 3 = emit(-> B).
\*   - Batch b2 (actor B) has 1 ordered effect:  1 = emit(-> A).
\*
\* Deliverer replicas claim a batch lease (fenced by a monotonic epoch), resume at the persisted
\* `cursor` (delivered_through), and execute effects in order. When a receiver permit is unavailable
\* (bounded per-target max_concurrency or per-key waiter cap), the deliverer:
\*   1. persists `cursor = i` via a lease-fenced conditional write;
\*   2. releases the batch lease (and any held slot);
\*   3. schedules a deferred retry in a separate pool (falling back to the stale-outbox reaper).
\*
\* Fault switches (each must produce a counterexample in `scripts/verify_persistence_tla.py`):
\*   defer_without_cursor   deferring does not persist delivered_through  -> MemoryAppendOnce / AgentRunsBounded
\*   blocking_bounded_lane  deliverer blocks holding its own lane permit  -> Deadlock
\*   coupled_slots          deliverer holds a shared bounded pool slot    -> Deadlock
\*   rejecting_internal_admit  drop internal emit when receiver is busy   -> NoLostEmit
\*   unfenced_cursor_write  stale holder overwrites cursor after expiry   -> MemoryAppendOnce
\*   index_emits_at_commit  emits indexed/dispatched at commit time       -> EffectOrderWithinBatch
EXTENDS Naturals, FiniteSets

CONSTANTS Replicas, Fault

None == "none"
Batches == {"b1", "b2"}
Actors == {"A", "B"}

OwnerActor(b) == IF b = "b1" THEN "A" ELSE "B"
TargetActor(b) == IF b = "b1" THEN "B" ELSE "A"
BatchLen(b) == IF b = "b1" THEN 3 ELSE 1
EmitIdx(b) == IF b = "b1" THEN 3 ELSE 1

VARIABLES
  pending,      \* [Batches -> BOOLEAN]: batch still unacknowledged
  cursor,       \* [Batches -> 0..3]: persisted delivered_through cursor
  holder,       \* [Batches -> Replicas \cup {None}]: current lease holder
  epoch,        \* [Batches -> Nat]: monotonic lease epoch per batch
  leaseLive,    \* [Batches -> BOOLEAN]: FALSE if lease expired (GC pause)
  pc,           \* [Replicas -> {"idle", "delivering", "waiting_receiver", "deferred_write"}]
  myBatch,      \* [Replicas -> Batches \cup {None}]
  myEpoch,      \* [Replicas -> Nat]
  myIdx,        \* [Replicas -> 0..3]: local next effect index (0-based completed count)
  actorBusy,    \* [Actors -> Replicas \cup {None}]: receiver permit / turn lock
  sharedSlots,  \* Nat: used slots in shared pool (only constrained under Fault = "coupled_slots")
  memAppends,   \* Nat: total Memory.AppendDirect executions for b1 effect 1
  agentRuns,    \* Nat: total Agent executions for b1 effect 2
  applied,      \* [Batches -> Nat]: receiver state mutations for each batch's emit
  processed,    \* SUBSET Batches: receiver dedup set (stable emit envelope id)
  expiries      \* Nat: bounded lease expiry count to keep state space finite

vars == <<pending, cursor, holder, epoch, leaseLive, pc, myBatch, myEpoch, myIdx,
          actorBusy, sharedSlots, memAppends, agentRuns, applied, processed, expiries>>

MaxExpiries == 1
MaxSharedSlots == 1
MaxEpoch == 4

Init ==
  /\ pending = [b \in Batches |-> TRUE]
  /\ cursor = [b \in Batches |-> 0]
  /\ holder = [b \in Batches |-> None]
  /\ epoch = [b \in Batches |-> 0]
  /\ leaseLive = [b \in Batches |-> FALSE]
  /\ pc = [r \in Replicas |-> "idle"]
  /\ myBatch = [r \in Replicas |-> None]
  /\ myEpoch = [r \in Replicas |-> 0]
  /\ myIdx = [r \in Replicas |-> 0]
  /\ actorBusy = [a \in Actors |-> None]
  /\ sharedSlots = 0
  /\ memAppends = 0
  /\ agentRuns = 0
  /\ applied = [b \in Batches |-> 0]
  /\ processed = {}
  /\ expiries = 0

\* Under Fault = "index_emits_at_commit", emits are dispatched from an index at commit time
\* without waiting for earlier effects in the same batch.
CommitIndexedEmit(b) ==
  /\ Fault = "index_emits_at_commit"
  /\ pending[b]
  /\ b \notin processed
  /\ processed' = processed \cup {b}
  /\ applied' = [applied EXCEPT ![b] = @ + 1]
  /\ UNCHANGED <<pending, cursor, holder, epoch, leaseLive, pc, myBatch, myEpoch, myIdx,
                 actorBusy, sharedSlots, memAppends, agentRuns, expiries>>

\* Claim a pending batch lease and resume at its persisted delivered_through cursor.
Claim(r, b) ==
  /\ pc[r] = "idle"
  /\ pending[b]
  /\ holder[b] = None \/ ~leaseLive[b]
  /\ epoch[b] < MaxEpoch
  /\ (Fault = "coupled_slots" => sharedSlots < MaxSharedSlots)
  /\ (Fault = "blocking_bounded_lane" => actorBusy[OwnerActor(b)] = None)
  /\ holder' = [holder EXCEPT ![b] = r]
  /\ epoch' = [epoch EXCEPT ![b] = @ + 1]
  /\ leaseLive' = [leaseLive EXCEPT ![b] = TRUE]
  /\ pc' = [pc EXCEPT ![r] = "delivering"]
  /\ myBatch' = [myBatch EXCEPT ![r] = b]
  /\ myEpoch' = [myEpoch EXCEPT ![r] = epoch[b] + 1]
  /\ myIdx' = [myIdx EXCEPT ![r] = cursor[b]]
  /\ sharedSlots' = IF Fault = "coupled_slots" THEN sharedSlots + 1 ELSE sharedSlots
  /\ actorBusy' = IF Fault = "blocking_bounded_lane"
                  THEN [actorBusy EXCEPT ![OwnerActor(b)] = r]
                  ELSE actorBusy
  /\ UNCHANGED <<pending, cursor, memAppends, agentRuns, applied, processed, expiries>>

\* Execute effect 1 of b1 (append_memory) when local cursor is 0.
RunMemoryAppend(r) ==
  /\ pc[r] = "delivering"
  /\ myBatch[r] = "b1"
  /\ myIdx[r] = 0
  /\ holder["b1"] = r /\ myEpoch[r] = epoch["b1"] /\ leaseLive["b1"]
  /\ memAppends' = memAppends + 1
  /\ myIdx' = [myIdx EXCEPT ![r] = 1]
  /\ UNCHANGED <<pending, cursor, holder, epoch, leaseLive, pc, myBatch, myEpoch,
                 actorBusy, sharedSlots, agentRuns, applied, processed, expiries>>

\* Execute effect 2 of b1 (agent_run) when local cursor is 1.
RunAgent(r) ==
  /\ pc[r] = "delivering"
  /\ myBatch[r] = "b1"
  /\ myIdx[r] = 1
  /\ holder["b1"] = r /\ myEpoch[r] = epoch["b1"] /\ leaseLive["b1"]
  /\ agentRuns' = agentRuns + 1
  /\ myIdx' = [myIdx EXCEPT ![r] = 2]
  /\ UNCHANGED <<pending, cursor, holder, epoch, leaseLive, pc, myBatch, myEpoch,
                 actorBusy, sharedSlots, memAppends, applied, processed, expiries>>

\* Acquire receiver permit and deliver the emit effect when local cursor is at EmitIdx(b) - 1.
DeliverEmit(r) ==
  /\ pc[r] = "delivering"
  /\ LET b == myBatch[r]
         t == TargetActor(b)
     IN /\ myIdx[r] = EmitIdx(b) - 1
        /\ holder[b] = r /\ myEpoch[r] = epoch[b] /\ leaseLive[b]
        /\ actorBusy[t] = None
        /\ (Fault = "coupled_slots" => sharedSlots < MaxSharedSlots)
        /\ IF b \notin processed
             THEN /\ processed' = processed \cup {b}
                  /\ applied' = [applied EXCEPT ![b] = @ + 1]
             ELSE UNCHANGED <<processed, applied>>
        /\ myIdx' = [myIdx EXCEPT ![r] = EmitIdx(b)]
        /\ UNCHANGED <<pending, cursor, holder, epoch, leaseLive, pc, myBatch, myEpoch,
                       actorBusy, sharedSlots, memAppends, agentRuns, expiries>>

\* Receiver is contended (either another replica holds its permit, or transient contention triggers defer).
\* In the healthy protocol, checkpoint delivered_through = myIdx[r], release lease, and defer to retry pool.
\* Under Fault = "blocking_bounded_lane" or "coupled_slots", the deliverer does NOT defer — it blocks!
BeginDefer(r) ==
  /\ pc[r] = "delivering"
  /\ Fault \notin {"blocking_bounded_lane", "coupled_slots"}
  /\ LET b == myBatch[r]
     IN /\ myIdx[r] < BatchLen(b)
        /\ epoch[b] < MaxEpoch
        /\ IF Fault = "rejecting_internal_admit" /\ myIdx[r] = EmitIdx(b) - 1
             THEN \* Broken: drops the internal emit on capacity pressure and advances past it!
                  /\ myIdx' = [myIdx EXCEPT ![r] = EmitIdx(b)]
                  /\ UNCHANGED pc
             ELSE /\ pc' = [pc EXCEPT ![r] = "deferred_write"]
                  /\ UNCHANGED myIdx
  /\ UNCHANGED <<pending, cursor, holder, epoch, leaseLive, myBatch, myEpoch,
                 actorBusy, sharedSlots, memAppends, agentRuns, applied, processed, expiries>>

\* Lease-fenced conditional cursor write, then release the batch lease so retry pool / reaper can resume.
CheckpointAndRelease(r) ==
  /\ pc[r] = "deferred_write"
  /\ LET b == myBatch[r]
         fenced == holder[b] = r /\ myEpoch[r] = epoch[b] /\ leaseLive[b]
         newCursor == IF Fault = "defer_without_cursor" THEN cursor[b] ELSE myIdx[r]
     IN /\ IF fenced
             THEN /\ cursor' = [cursor EXCEPT ![b] = IF newCursor > @ THEN newCursor ELSE @]
                  /\ holder' = [holder EXCEPT ![b] = None]
                  /\ leaseLive' = [leaseLive EXCEPT ![b] = FALSE]
             ELSE IF Fault = "unfenced_cursor_write"
                    THEN \* Broken: stale holder writes its old cursor without checking lease fence!
                         /\ cursor' = [cursor EXCEPT ![b] = myIdx[r]]
                         /\ UNCHANGED <<holder, leaseLive>>
                    ELSE UNCHANGED <<cursor, holder, leaseLive>>
        /\ pc' = [pc EXCEPT ![r] = "idle"]
        /\ myBatch' = [myBatch EXCEPT ![r] = None]
        /\ myEpoch' = [myEpoch EXCEPT ![r] = 0]
        /\ myIdx' = [myIdx EXCEPT ![r] = 0]
  /\ UNCHANGED <<pending, epoch, actorBusy, sharedSlots, memAppends, agentRuns, applied, processed, expiries>>

\* Acknowledge a completed batch and release its lease/slot/lane.
Ack(r) ==
  /\ pc[r] = "delivering"
  /\ LET b == myBatch[r]
     IN /\ myIdx[r] = BatchLen(b)
        /\ holder[b] = r /\ myEpoch[r] = epoch[b] /\ leaseLive[b]
        /\ pending' = [pending EXCEPT ![b] = FALSE]
        /\ holder' = [holder EXCEPT ![b] = None]
        /\ leaseLive' = [leaseLive EXCEPT ![b] = FALSE]
        /\ pc' = [pc EXCEPT ![r] = "idle"]
        /\ myBatch' = [myBatch EXCEPT ![r] = None]
        /\ myEpoch' = [myEpoch EXCEPT ![r] = 0]
        /\ myIdx' = [myIdx EXCEPT ![r] = 0]
        /\ sharedSlots' = IF Fault = "coupled_slots" THEN sharedSlots - 1 ELSE sharedSlots
        /\ actorBusy' = IF Fault = "blocking_bounded_lane"
                        THEN [actorBusy EXCEPT ![OwnerActor(b)] = None]
                        ELSE actorBusy
  /\ UNCHANGED <<cursor, epoch, memAppends, agentRuns, applied, processed, expiries>>

\* A live lease expires (GC pause) while a replica is paused at its checkpoint write with no uncheckpointed
\* non-idempotent side effects yet (myIdx = cursor); the healthy protocol fences out its stale write.
ExpireLease(b) ==
  /\ pending[b] /\ leaseLive[b] /\ expiries < MaxExpiries /\ epoch[b] < MaxEpoch
  /\ holder[b] # None
  /\ pc[holder[b]] = "deferred_write"
  /\ myIdx[holder[b]] = cursor[b]
  /\ leaseLive' = [leaseLive EXCEPT ![b] = FALSE]
  /\ expiries' = expiries + 1
  /\ UNCHANGED <<pending, cursor, holder, epoch, pc, myBatch, myEpoch, myIdx,
                 actorBusy, sharedSlots, memAppends, agentRuns, applied, processed>>

\* A replica whose lease was lost aborts cleanly when it checks its lease token.
AbortLostLease(r) ==
  /\ pc[r] = "delivering"
  /\ LET b == myBatch[r]
     IN /\ ~(holder[b] = r /\ myEpoch[r] = epoch[b] /\ leaseLive[b])
        /\ pc' = [pc EXCEPT ![r] = "idle"]
        /\ myBatch' = [myBatch EXCEPT ![r] = None]
        /\ myEpoch' = [myEpoch EXCEPT ![r] = 0]
        /\ myIdx' = [myIdx EXCEPT ![r] = 0]
  /\ UNCHANGED <<pending, cursor, holder, epoch, leaseLive, actorBusy, sharedSlots,
                 memAppends, agentRuns, applied, processed, expiries>>

\* Terminal stuttering step once all batches are acknowledged (so TLC deadlock check only catches real deadlocks).
Done ==
  /\ \A b \in Batches : ~pending[b]
  /\ \A r \in Replicas : pc[r] = "idle"
  /\ UNCHANGED vars

Next ==
  \/ Done
  \/ \E b \in Batches : CommitIndexedEmit(b) \/ ExpireLease(b)
  \/ \E r \in Replicas :
       \/ \E b \in Batches : Claim(r, b)
       \/ RunMemoryAppend(r)
       \/ RunAgent(r)
       \/ DeliverEmit(r)
       \/ BeginDefer(r)
       \/ CheckpointAndRelease(r)
       \/ Ack(r)
       \/ AbortLostLease(r)

Spec == Init /\ [][Next]_vars

TypeOK ==
  /\ pending \in [Batches -> BOOLEAN]
  /\ cursor \in [Batches -> 0..3]
  /\ holder \in [Batches -> Replicas \cup {None}]
  /\ leaseLive \in [Batches -> BOOLEAN]
  /\ pc \in [Replicas -> {"idle", "delivering", "deferred_write"}]
  /\ memAppends \in Nat
  /\ agentRuns \in Nat
  /\ processed \subseteq Batches

\* Every acknowledged batch's emit was durably applied to its receiver.
NoLostEmit == \A b \in Batches : ~pending[b] => applied[b] >= 1

\* Receiver deduplication guarantees no emit is applied more than once.
NoDoubleApply == \A b \in Batches : applied[b] <= 1

\* Within batch b1 (1: mem, 2: agent, 3: emit), effects execute strictly in order.
EffectOrderWithinBatch ==
  /\ (agentRuns > 0 => memAppends >= 1)
  /\ (applied["b1"] > 0 => memAppends >= 1 /\ agentRuns >= 1)

\* Agent runs are never duplicated by deferral or stale cursor writes (0 crashes modeled here).
AgentRunsBounded == agentRuns <= 1

\* Memory.AppendDirect is never duplicated by deferral or stale cursor writes.
MemoryAppendOnce == memAppends <= 1
====
