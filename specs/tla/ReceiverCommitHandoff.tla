---- MODULE ReceiverCommitHandoff ----
EXTENDS Integers, FiniteSets

CONSTANTS Fault, SinkHealthy

Events == {"root", "first", "second", "callback"}
Actors == {"A", "B"}
None == "none"
Owner(e) == IF e \in {"root", "callback"} THEN "A" ELSE "B"
Children(e) == CASE e = "root" -> {"first", "second"}
                [] e = "first" -> {"callback"}
                [] OTHER -> {}
Edges == {<<p, c>> \in Events \X Events : c \in Children(p)}
\* first/second abstract identical payloads at different effect ordinals.
WireId(e) == IF Fault = "same_emit_id" /\ e = "second" THEN "first" ELSE e

VARIABLES alive, crashesLeft, active, processedIds, committed, pending,
          running, calls, receipts, externalDone, acknowledged

vars == <<alive, crashesLeft, active, processedIds, committed, pending,
          running, calls, receipts, externalDone, acknowledged>>

Init ==
  /\ alive = TRUE /\ crashesLeft = 1
  /\ active = [a \in Actors |-> None]
  /\ processedIds = {} /\ committed = {} /\ pending = {}
  /\ running = {} /\ calls = {} /\ receipts = {}
  /\ externalDone = {} /\ acknowledged = {}

BeginTurn(e) ==
  /\ alive /\ e \notin committed /\ active[Owner(e)] = None
  /\ e = "root" \/ \E p \in Events : <<p, e>> \in calls
  /\ active' = [active EXCEPT ![Owner(e)] = e]
  /\ UNCHANGED <<alive, crashesLeft, processedIds, committed, pending,
                 running, calls, receipts, externalDone, acknowledged>>

CommitTurn(e) ==
  /\ alive /\ active[Owner(e)] = e
  /\ IF WireId(e) \notin processedIds THEN
       /\ processedIds' = processedIds \cup {WireId(e)}
       /\ committed' = committed \cup {e}
       /\ pending' = pending \cup {e}
     ELSE
       /\ UNCHANGED <<processedIds, committed, pending>>
  /\ active' = IF Fault = "hold_turn_lock" THEN active
                ELSE [active EXCEPT ![Owner(e)] = None]
  /\ UNCHANGED <<alive, crashesLeft, running, calls, receipts,
                 externalDone, acknowledged>>

\* A reaper or the original dispatcher may start any durable batch. Neither
\* holds the source turn lock; a callback can commit to A while root is pending.
StartDelivery(e) ==
  /\ alive /\ e \in pending /\ e \notin running
  /\ running' = running \cup {e}
  /\ UNCHANGED <<alive, crashesLeft, active, processedIds, committed, pending,
                 calls, receipts, externalDone, acknowledged>>

Send(p, c) ==
  /\ alive /\ p \in running /\ <<p, c>> \notin calls \cup receipts
  /\ calls' = calls \cup {<<p, c>>}
  /\ UNCHANGED <<alive, crashesLeft, active, processedIds, committed, pending,
                 running, receipts, externalDone, acknowledged>>

ReturnReceiverCommit(p, c) ==
  /\ alive /\ <<p, c>> \in calls /\ WireId(c) \in processedIds
  /\ Fault /= "wait_descendants" \/ c \in acknowledged
  /\ calls' = calls \ {<<p, c>>}
  /\ receipts' = receipts \cup {<<p, c>>}
  /\ UNCHANGED <<alive, crashesLeft, active, processedIds, committed, pending,
                 running, externalDone, acknowledged>>

\* A permanently failed external sink is allowed. Upstream durable handoff
\* must still complete, without claiming the descendant's effect succeeded.
ExecuteExternal(e) ==
  /\ alive /\ SinkHealthy /\ e \in running /\ Children(e) = {}
  /\ e \notin externalDone
  /\ externalDone' = externalDone \cup {e}
  /\ UNCHANGED <<alive, crashesLeft, active, processedIds, committed, pending,
                 running, calls, receipts, acknowledged>>

Ack(e) ==
  /\ alive /\ e \in running
  /\ Fault = "ack_before_commit" \/
       ((\A c \in Children(e) : <<e, c>> \in receipts)
         /\ (Children(e) /= {} \/ e \in externalDone))
  /\ pending' = pending \ {e}
  /\ running' = running \ {e}
  /\ acknowledged' = acknowledged \cup {e}
  /\ active' = IF active[Owner(e)] = e THEN [active EXCEPT ![Owner(e)] = None] ELSE active
  /\ UNCHANGED <<alive, crashesLeft, processedIds, committed,
                 calls, receipts, externalDone>>

Crash ==
  /\ alive /\ crashesLeft > 0
  /\ alive' = FALSE /\ crashesLeft' = crashesLeft - 1
  /\ active' = [a \in Actors |-> None]
  /\ running' = {} /\ calls' = {} /\ receipts' = {}
  /\ UNCHANGED <<processedIds, committed, pending, externalDone, acknowledged>>

Recover ==
  /\ ~alive /\ alive' = TRUE
  /\ UNCHANGED <<crashesLeft, active, processedIds, committed, pending,
                 running, calls, receipts, externalDone, acknowledged>>

Next ==
  \/ \E e \in Events :
       BeginTurn(e) \/ CommitTurn(e) \/ StartDelivery(e) \/ ExecuteExternal(e) \/ Ack(e)
  \/ \E edge \in Edges : Send(edge[1], edge[2]) \/ ReturnReceiverCommit(edge[1], edge[2])
  \/ Crash \/ Recover

Spec ==
  Init /\ [][Next]_vars
  /\ WF_vars(Recover)
  /\ \A e \in Events :
       /\ SF_vars(BeginTurn(e))
       /\ WF_vars(CommitTurn(e))
       /\ WF_vars(StartDelivery(e))
       /\ WF_vars(ExecuteExternal(e))
       /\ WF_vars(Ack(e))
  /\ \A edge \in Edges :
       /\ WF_vars(Send(edge[1], edge[2]))
       /\ WF_vars(ReturnReceiverCommit(edge[1], edge[2]))

TypeOK ==
  /\ alive \in BOOLEAN /\ crashesLeft \in 0..1
  /\ active \in [Actors -> Events \cup {None}]
  /\ committed \subseteq Events /\ pending \subseteq committed
  /\ running \subseteq pending /\ processedIds \subseteq Events
  /\ acknowledged \subseteq committed /\ externalDone \subseteq committed
  /\ calls \subseteq Edges /\ receipts \subseteq Edges

NoLostPending == pending = committed \ acknowledged
AckRequiresDurableReceiver ==
  \A p \in acknowledged : \A c \in Children(p) : c \in committed
NoPhantomExternalCompletion ==
  \A e \in acknowledged : Children(e) = {} => e \in externalDone
AllReceiversEventuallyCommit == <>(committed = Events)
UpstreamCompletesWithoutDescendantDrain == <>("root" \in acknowledged)
HealthySinkEventuallyDrains == SinkHealthy => <>(acknowledged = Events)
====
