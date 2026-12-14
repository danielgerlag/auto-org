---- MODULE IngressInbox ----
\* Durable ingress inbox (`src/core/AutoOrg.Runtime/IngressInbox.cs`, stores in `InboxStores.cs` and
\* `PostgresPersistence.cs`). Clients submit envelopes (retrying with the same key, possibly with a different body);
\* admission writes an entry to one FIFO lane; dispatcher replicas lease the lane head with an epoch, run it against a
\* stateful actor that dedups on the envelope id, and release the lane at the durable receiver point (handoff).
\* Leases expire (GC pause) and pods crash; every transition after a claim is fenced on (holder, epoch).
\*
\* Fault switches, each of which must produce a counterexample (`scripts/verify_persistence_tla.py`):
\*   ack_before_persist    2xx before the entry is durable          -> AckImpliesPersisted
\*   no_admission_dedup    same key, different body accepted        -> AdmissionIdempotent
\*   delete_on_claim       entry removed when claimed (H9)          -> NoAcceptedLost
\*   release_before_commit lane released before the receiver commit -> AckRequiresDurableReceiver
\*   claim_non_head        any queued entry may be claimed          -> LaneFifo
\*   no_fencing            stale holder may transition the head     -> FencedTransitions
\*   fresh_id_on_retry     redelivery mints a new envelope id       -> NoDoubleApply
\*   reset_seq_on_recreate a recreated lane restarts at seq 1       -> SeqUnique
\*   delete_nonempty_lane  a lane is deleted while it still holds entries -> OpenEntriesHaveLane
\*
\* Lane records are garbage-collected: the transition that empties a lane (head past tail, unclaimed) deletes it, and
\* the next admission recreates it after the highest sequence number a retained entry still uses (its epoch restarts).
EXTENDS Naturals, FiniteSets

CONSTANTS Pods, Envs, Bodies, MaxLaneDepth, MaxAttempts, MaxFaults, Fault

None == "none"
Open == {"queued", "leased"}
Terminal == {"completed", "dead"}
Statuses == {None, "queued", "leased", "handed_off", "completed", "dead"}

VARIABLES
  status,       \* entry status per envelope id
  body,         \* admitted body per envelope id
  seq,          \* lane sequence number per envelope id
  attempts,     \* claims per entry
  everAdmitted, \* entries that were durably written
  accepted,     \* <<envelope, body>> pairs a client received a 2xx for
  unpersisted,  \* acknowledged but not yet written (fault ack_before_persist only)
  head, tail,   \* lane head / tail sequence numbers
  laneExists,   \* the lane record exists (deleted once empty)
  holder,       \* pod holding the lane lease
  leaseLive,    \* FALSE once the lease expired
  epoch,        \* lane lease epoch (incremented on every claim)
  alive, pc, mine, myEpoch,
  processed,    \* receiver actor's ProcessedEnvelopeIds
  applied,      \* receiver state mutations per entry
  committed,    \* receiver reached its durable receiver point
  staleWrite,   \* a transition was applied by a holder whose epoch is no longer current
  faults

vars == <<status, body, seq, attempts, everAdmitted, accepted, unpersisted, head, tail, laneExists, holder, leaseLive, epoch,
          alive, pc, mine, myEpoch, processed, applied, committed, staleWrite, faults>>
laneVars == <<status, body, seq, attempts, everAdmitted, accepted, unpersisted, head, tail, laneExists>>
leaseVars == <<holder, leaseLive, epoch>>
podVars == <<alive, pc, mine, myEpoch>>
receiverVars == <<processed, applied, committed>>

Init ==
  /\ status = [e \in Envs |-> None]
  /\ body = [e \in Envs |-> None]
  /\ seq = [e \in Envs |-> 0]
  /\ attempts = [e \in Envs |-> 0]
  /\ everAdmitted = {}
  /\ accepted = {}
  /\ unpersisted = {}
  /\ head = 1
  /\ tail = 0
  /\ laneExists = FALSE
  /\ holder = None
  /\ leaseLive = FALSE
  /\ epoch = 0
  /\ alive = [p \in Pods |-> TRUE]
  /\ pc = [p \in Pods |-> "idle"]
  /\ mine = [p \in Pods |-> None]
  /\ myEpoch = [p \in Pods |-> 0]
  /\ processed = {}
  /\ applied = [e \in Envs |-> 0]
  /\ committed = [e \in Envs |-> FALSE]
  /\ staleWrite = FALSE
  /\ faults = 0

Depth == IF tail >= head THEN tail - head + 1 ELSE 0
Min(S) == CHOOSE s \in S : \A t \in S : s <= t
Max(S) == CHOOSE s \in S : \A t \in S : s >= t

\* Sequence numbers still used by stored entries; a recreated lane continues after them.
Retained == {e \in Envs : status[e] # None /\ seq[e] > 0}
RetainedMax == IF Retained = {} THEN 0 ELSE Max({seq[e] : e \in Retained})
Base ==
  IF laneExists THEN tail
  ELSE IF Fault = "reset_seq_on_recreate" THEN 0 ELSE RetainedMax

\* The next queued entry after e, or one past the tail (empty lane).
NextHead(e) ==
  LET later == {seq[f] : f \in {g \in Envs : status[g] = "queued" /\ seq[g] > seq[e]}}
  IN IF later = {} THEN tail + 1 ELSE Min(later)

\* Durable admission write: dedup by envelope id, append to the lane tail (recreating a deleted lane).
Write(e, b) ==
  /\ status' = [status EXCEPT ![e] = "queued"]
  /\ body' = [body EXCEPT ![e] = b]
  /\ seq' = [seq EXCEPT ![e] = Base + 1]
  /\ tail' = Base + 1
  /\ head' = IF ~laneExists \/ head > tail THEN Base + 1 ELSE head
  /\ laneExists' = TRUE
  /\ epoch' = IF laneExists THEN epoch ELSE 0
  /\ everAdmitted' = everAdmitted \cup {e}

\* A client submission or retry. A different body under an admitted key is a 409 (no step) unless dedup is broken.
Admit(e, b) ==
  /\ e \notin unpersisted
  /\ IF e \notin everAdmitted
       THEN /\ Depth < MaxLaneDepth
            /\ IF Fault = "ack_before_persist"
                 THEN /\ accepted' = accepted \cup {<<e, b>>}
                      /\ unpersisted' = unpersisted \cup {e}
                      /\ body' = [body EXCEPT ![e] = b]
                      /\ UNCHANGED <<status, seq, attempts, everAdmitted, head, tail, laneExists, epoch>>
                 ELSE /\ Write(e, b)
                      /\ accepted' = accepted \cup {<<e, b>>}
                      /\ UNCHANGED <<attempts, unpersisted>>
       ELSE /\ body[e] = b \/ Fault = "no_admission_dedup"
            /\ <<e, b>> \notin accepted
            /\ accepted' = accepted \cup {<<e, b>>}
            /\ body' = [body EXCEPT ![e] = b]
            /\ UNCHANGED <<status, seq, attempts, everAdmitted, unpersisted, head, tail, laneExists, epoch>>
  /\ UNCHANGED <<holder, leaseLive, podVars, receiverVars, staleWrite, faults>>

Persist(e) ==
  /\ e \in unpersisted
  /\ Write(e, body[e])
  /\ unpersisted' = unpersisted \ {e}
  /\ UNCHANGED <<attempts, accepted, holder, leaseLive, podVars, receiverVars, staleWrite, faults>>

Claimable(e) ==
  /\ status[e] \in Open
  /\ \/ seq[e] = head
     \/ Fault = "claim_non_head" /\ status[e] = "queued"

ClaimHead(p) ==
  /\ alive[p] /\ pc[p] = "idle"
  /\ laneExists
  /\ holder = None \/ ~leaseLive
  /\ \E e \in Envs :
       /\ Claimable(e)
       /\ epoch' = epoch + 1
       /\ holder' = p
       /\ leaseLive' = TRUE
       /\ pc' = [pc EXCEPT ![p] = "claimed"]
       /\ mine' = [mine EXCEPT ![p] = e]
       /\ myEpoch' = [myEpoch EXCEPT ![p] = epoch + 1]
       /\ attempts' = [attempts EXCEPT ![e] = IF @ > MaxAttempts THEN @ ELSE @ + 1]
       /\ status' = [status EXCEPT ![e] = IF Fault = "delete_on_claim" THEN None ELSE "leased"]
  /\ UNCHANGED <<body, seq, everAdmitted, accepted, unpersisted, head, tail, laneExists, alive, receiverVars, staleWrite, faults>>

\* The engine turn. A stale holder may still run it: actor locks serialize it and the receiver dedups the id.
Dispatch(p) ==
  /\ alive[p] /\ pc[p] = "claimed"
  /\ LET e == mine[p]
         id == IF Fault = "fresh_id_on_retry" THEN <<e, attempts[e]>> ELSE <<e, 0>>
     IN /\ IF id \in processed
             THEN UNCHANGED <<processed, applied>>
             ELSE /\ processed' = processed \cup {id}
                  /\ applied' = [applied EXCEPT ![e] = @ + 1]
        /\ committed' = [committed EXCEPT ![e] = TRUE]
  /\ pc' = [pc EXCEPT ![p] = "dispatched"]
  /\ UNCHANGED <<laneVars, leaseVars, alive, mine, myEpoch, staleWrite, faults>>

\* Fenced on the lease (holder, epoch). A recreated lane restarts its epoch; the stores also fence on the leased head
\* sequence number and envelope id, which never repeat while a stale claim's entry is stored.
Holds(p) == laneExists /\ holder = p /\ myEpoch[p] = epoch
MayTransition(p) == IF Fault = "no_fencing" THEN status[mine[p]] \in Open ELSE Holds(p)

Release(p) ==
  /\ holder' = None
  /\ leaseLive' = FALSE
  /\ pc' = [pc EXCEPT ![p] = "idle"]
  /\ mine' = [mine EXCEPT ![p] = None]
  /\ staleWrite' = (staleWrite \/ ~Holds(p))

\* Durable receiver point reached: the lane advances; the cascade continues outside the lane.
HandOff(p) ==
  /\ alive[p]
  /\ \/ pc[p] = "dispatched"
     \/ Fault = "release_before_commit" /\ pc[p] = "claimed"
  /\ MayTransition(p)
  /\ status' = [status EXCEPT ![mine[p]] = "handed_off"]
  /\ head' = NextHead(mine[p])
  /\ laneExists' = (NextHead(mine[p]) <= tail)
  /\ Release(p)
  /\ UNCHANGED <<body, seq, attempts, everAdmitted, accepted, unpersisted, tail, epoch, alive, myEpoch, receiverVars, faults>>

\* Retryable failure before or after the receiver committed: the head stays and keeps blocking its lane.
RetryLater(p) ==
  /\ alive[p] /\ pc[p] \in {"claimed", "dispatched"}
  /\ attempts[mine[p]] < MaxAttempts
  /\ MayTransition(p)
  /\ status' = [status EXCEPT ![mine[p]] = "queued"]
  /\ Release(p)
  /\ UNCHANGED <<body, seq, attempts, everAdmitted, accepted, unpersisted, head, tail, laneExists, epoch, alive, myEpoch, receiverVars, faults>>

\* Attempts exhausted, on_poison = "skip": the entry is dead and the lane moves on.
DeadLetter(p) ==
  /\ alive[p] /\ pc[p] \in {"claimed", "dispatched"}
  /\ attempts[mine[p]] >= MaxAttempts
  /\ MayTransition(p)
  /\ status' = [status EXCEPT ![mine[p]] = "dead"]
  /\ head' = NextHead(mine[p])
  /\ laneExists' = (NextHead(mine[p]) <= tail)
  /\ Release(p)
  /\ UNCHANGED <<body, seq, attempts, everAdmitted, accepted, unpersisted, tail, epoch, alive, myEpoch, receiverVars, faults>>

\* A fenced-out dispatcher notices the lost lease and drops the entry; the new holder owns it.
Abandon(p) ==
  /\ alive[p] /\ pc[p] # "idle" /\ ~Holds(p)
  /\ pc' = [pc EXCEPT ![p] = "idle"]
  /\ mine' = [mine EXCEPT ![p] = None]
  /\ UNCHANGED <<laneVars, leaseVars, alive, myEpoch, receiverVars, staleWrite, faults>>

\* The holder stalls past its lease (GC pause, partition); another pod may claim the head.
LeaseExpire ==
  /\ holder # None /\ leaseLive /\ faults < MaxFaults
  /\ leaseLive' = FALSE
  /\ faults' = faults + 1
  /\ UNCHANGED <<laneVars, holder, epoch, podVars, receiverVars, staleWrite>>

Crash(p) ==
  /\ alive[p] /\ faults < MaxFaults
  /\ alive' = [alive EXCEPT ![p] = FALSE]
  /\ pc' = [pc EXCEPT ![p] = "idle"]
  /\ mine' = [mine EXCEPT ![p] = None]
  /\ leaseLive' = IF holder = p THEN FALSE ELSE leaseLive
  /\ faults' = faults + 1
  /\ UNCHANGED <<laneVars, holder, epoch, myEpoch, receiverVars, staleWrite>>

Recover(p) ==
  /\ ~alive[p]
  /\ alive' = [alive EXCEPT ![p] = TRUE]
  /\ UNCHANGED <<laneVars, leaseVars, pc, mine, myEpoch, receiverVars, staleWrite, faults>>

\* Broken lane GC (fault delete_nonempty_lane only): the record is dropped while entries still wait in it.
DeleteNonEmptyLane ==
  /\ Fault = "delete_nonempty_lane"
  /\ laneExists /\ Depth > 0 /\ (holder = None \/ ~leaseLive)
  /\ laneExists' = FALSE
  /\ holder' = None
  /\ leaseLive' = FALSE
  /\ UNCHANGED <<status, body, seq, attempts, everAdmitted, accepted, unpersisted, head, tail, epoch, podVars, receiverVars, staleWrite, faults>>

\* The post-handoff cascade (or the handed-off sweep after a crash) completes the entry.
CascadeDeliver(e) ==
  /\ status[e] = "handed_off"
  /\ status' = [status EXCEPT ![e] = "completed"]
  /\ UNCHANGED <<body, seq, attempts, everAdmitted, accepted, unpersisted, head, tail, laneExists, leaseVars, podVars, receiverVars, staleWrite, faults>>

Next ==
  \/ \E e \in Envs, b \in Bodies : Admit(e, b)
  \/ \E e \in Envs : Persist(e) \/ CascadeDeliver(e)
  \/ \E p \in Pods : ClaimHead(p) \/ Dispatch(p) \/ HandOff(p) \/ RetryLater(p) \/ DeadLetter(p)
                     \/ Abandon(p) \/ Crash(p) \/ Recover(p)
  \/ LeaseExpire
  \/ DeleteNonEmptyLane

Fairness ==
  /\ \A p \in Pods : WF_vars(ClaimHead(p)) /\ WF_vars(Dispatch(p)) /\ WF_vars(HandOff(p))
                     /\ WF_vars(DeadLetter(p)) /\ WF_vars(Abandon(p)) /\ WF_vars(Recover(p))
  /\ \A e \in Envs : WF_vars(CascadeDeliver(e)) /\ WF_vars(Persist(e))

Spec == Init /\ [][Next]_vars /\ Fairness

TypeOK ==
  /\ status \in [Envs -> Statuses]
  /\ body \in [Envs -> Bodies \cup {None}]
  /\ seq \in [Envs -> 0..MaxLaneDepth + 2]
  /\ attempts \in [Envs -> 0..MaxAttempts + 1]
  /\ everAdmitted \subseteq Envs
  /\ accepted \subseteq Envs \X Bodies
  /\ unpersisted \subseteq Envs
  /\ laneExists \in BOOLEAN
  /\ holder \in Pods \cup {None}
  /\ leaseLive \in BOOLEAN
  /\ alive \in [Pods -> BOOLEAN]
  /\ pc \in [Pods -> {"idle", "claimed", "dispatched"}]
  /\ mine \in [Pods -> Envs \cup {None}]
  /\ processed \subseteq Envs \X (0..MaxAttempts + 1)
  /\ committed \in [Envs -> BOOLEAN]
  /\ staleWrite \in BOOLEAN

\* Every 2xx has a durable entry.
AckImpliesPersisted == \A pair \in accepted : pair[1] \in everAdmitted

\* One entry per envelope id; a conflicting body is never accepted.
AdmissionIdempotent == \A e \in Envs : Cardinality({b \in Bodies : <<e, b>> \in accepted}) <= 1

\* Admitted entries are never removed before a terminal status.
NoAcceptedLost == \A e \in everAdmitted : status[e] # None

\* The lane is released only at the durable receiver point.
AckRequiresDurableReceiver == \A e \in Envs : status[e] \in {"handed_off", "completed"} => committed[e]

SingleInFlightPerLane == Cardinality({e \in Envs : status[e] = "leased"}) <= 1

\* Handoffs follow lane order; only dead-lettered entries (on_poison = "skip") may be overtaken.
LaneFifo ==
  \A e, f \in Envs :
    (e \in everAdmitted /\ status[f] \in {"handed_off", "completed"} /\ seq[e] < seq[f]) => status[e] \notin Open

\* Only the current-epoch holder changes the lane head.
FencedTransitions == ~staleWrite

\* The stateful receiver applies each admitted envelope at most once.
NoDoubleApply == \A e \in Envs : applied[e] <= 1

DepthBound == Depth <= MaxLaneDepth

\* No two stored entries share a lane sequence number (`UNIQUE (scope, lane_key, lane_seq)`), even across lane recreation.
SeqUnique == \A e, f \in Retained : e # f => seq[e] # seq[f]

\* Every waiting entry is inside an existing lane, so lane GC never strands one.
OpenEntriesHaveLane == \A e \in Envs : status[e] \in Open => laneExists /\ head <= seq[e] /\ seq[e] <= tail

EventuallyTerminal == \A e \in Envs : (e \in everAdmitted) ~> (status[e] \in Terminal)

====
