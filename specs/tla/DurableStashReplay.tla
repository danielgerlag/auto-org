---- MODULE DurableStashReplay ----
EXTENDS Integers, FiniteSets

CONSTANT Fault
Replays == {"r1", "r2"}
ReplayIds == Replays \X (0..1)

VARIABLES alive, crashesLeft, epoch, prepared, released, stash, pending,
          recorded, queue, processedIds, applied, acknowledged, correlations

vars == <<alive, crashesLeft, epoch, prepared, released, stash, pending,
          recorded, queue, processedIds, applied, acknowledged, correlations>>

Init ==
  /\ alive = TRUE /\ crashesLeft = 1 /\ epoch = 0
  /\ prepared = FALSE /\ released = FALSE
  /\ stash = Replays /\ pending = FALSE /\ recorded = {}
  /\ queue = {} /\ processedIds = {}
  /\ applied = [r \in Replays |-> 0]
  /\ acknowledged = FALSE
  /\ correlations = [r \in Replays |-> r]

PrepareRelease ==
  /\ alive /\ ~released /\ ~prepared
  /\ prepared' = TRUE
  /\ UNCHANGED <<alive, crashesLeft, epoch, released, stash, pending,
                 recorded, queue, processedIds, applied, acknowledged, correlations>>

\* One commit removes the stash AND stores the complete original replay
\* envelopes inside the batch. A crash may happen before any enqueue.
CommitRelease ==
  /\ alive /\ prepared /\ ~released
  /\ released' = TRUE /\ stash' = {}
  /\ pending' = (Fault /= "volatile_replay")
  /\ recorded' = Replays
  /\ correlations' = [r \in Replays |-> IF Fault = "new_correlation" THEN "opener" ELSE r]
  /\ queue' = IF Fault = "volatile_replay" THEN Replays ELSE queue
  /\ prepared' = FALSE
  /\ UNCHANGED <<alive, crashesLeft, epoch, processedIds, applied,
                 acknowledged>>

Enqueue ==
  /\ alive /\ pending /\ queue /= recorded
  /\ queue' = recorded
  /\ UNCHANGED <<alive, crashesLeft, epoch, prepared, released, stash, pending,
                 recorded, processedIds, applied, acknowledged, correlations>>

ProcessReplay(r) ==
  /\ alive /\ r \in queue
  /\ LET id == <<r, IF Fault = "new_replay_id" THEN epoch ELSE 0>> IN
       /\ processedIds' = processedIds \cup {id}
       /\ applied' = IF id \in processedIds THEN applied
                      ELSE [applied EXCEPT ![r] = @ + 1]
  /\ queue' = queue \ {r}
  /\ UNCHANGED <<alive, crashesLeft, epoch, prepared, released, stash, pending,
                 recorded, acknowledged, correlations>>

Ack ==
  /\ alive /\ pending
  /\ IF Fault = "ack_on_enqueue" THEN queue = recorded
     ELSE \A r \in recorded : <<r, 0>> \in processedIds
  /\ pending' = FALSE /\ acknowledged' = TRUE
  /\ UNCHANGED <<alive, crashesLeft, epoch, prepared, released, stash,
                 recorded, queue, processedIds, applied, correlations>>

Crash ==
  /\ alive /\ crashesLeft > 0
  /\ alive' = FALSE /\ crashesLeft' = crashesLeft - 1
  /\ epoch' = epoch + 1
  /\ prepared' = FALSE /\ queue' = {}
  /\ UNCHANGED <<released, stash, pending, recorded, processedIds, applied,
                 acknowledged, correlations>>

Recover ==
  /\ ~alive /\ alive' = TRUE
  /\ UNCHANGED <<crashesLeft, epoch, prepared, released, stash, pending,
                 recorded, queue, processedIds, applied, acknowledged, correlations>>

Next ==
  \/ PrepareRelease \/ CommitRelease \/ Enqueue \/ Ack \/ Crash \/ Recover
  \/ \E r \in Replays : ProcessReplay(r)

Spec ==
  Init /\ [][Next]_vars
  /\ WF_vars(PrepareRelease) /\ WF_vars(CommitRelease)
  /\ WF_vars(Enqueue) /\ WF_vars(Ack) /\ WF_vars(Recover)
  /\ \A r \in Replays : SF_vars(ProcessReplay(r))

TypeOK ==
  /\ alive \in BOOLEAN /\ crashesLeft \in 0..1 /\ epoch \in 0..1
  /\ prepared \in BOOLEAN /\ released \in BOOLEAN /\ pending \in BOOLEAN
  /\ stash \subseteq Replays /\ recorded \subseteq Replays /\ queue \subseteq Replays
  /\ processedIds \subseteq ReplayIds /\ applied \in [Replays -> 0..2]
  /\ acknowledged \in BOOLEAN /\ correlations \in [Replays -> Replays \cup {"opener"}]

NoReplayLost ==
  \A r \in Replays :
    r \in stash \/ (pending /\ r \in recorded) \/ <<r, 0>> \in processedIds
NoReplayAppliedTwice == \A r \in Replays : applied[r] <= 1
AckOnlyAfterReplayCommit == acknowledged => \A r \in Replays : <<r, 0>> \in processedIds
OriginalCorrelationPreserved == \A r \in recorded : correlations[r] = r
EveryReplayEventuallyCommits == <>(acknowledged /\ \A r \in Replays : applied[r] = 1)
====
