---- MODULE OrleansFlushChain ----
EXTENDS Integers, FiniteSets

\* Models Orleans OrgActorGrain two-phase outbox flushing for:
\*  1. Self-emit cycle A -> A (self_root -> self_next)
\*  2. Mutual cycle A -> B -> A (cycle_root -> ping -> pong)
\*  3. Grain deactivation with a pending outbox, recovered by durable reminder + OnActivateAsync.
\*
\* Fault = "none"         : ReceiveEnvelopeAsync commits and releases turnLock; an interleaving
\*                          timer flushes PendingOutbox, OnActivateAsync flushes on activation,
\*                          and a durable reminder stays armed while PendingOutbox is non-empty.
\* Fault = "nested_flush" : ReceiveEnvelopeAsync awaits FlushPendingOutboxAsync while holding
\*                          turnLock (G4) -> deadlocks on A->A and A->B->A.
\* Fault = "no_reminder"  : No durable outbox reminder (G5) -> outbox strands after deactivation.

CONSTANT Fault

Grains == {"A", "B"}
Events == {"self_root", "self_next", "cycle_root", "ping", "pong"}
None == "none"

Owner(e) == IF e = "ping" THEN "B" ELSE "A"
Emits(e) == CASE e = "self_root"  -> {"self_next"}
              [] e = "cycle_root" -> {"ping"}
              [] e = "ping"       -> {"pong"}
              [] OTHER            -> {}

VARIABLES activated, turnLock, flushing, committed, outbox, reminder, inFlight, deactivationsLeft

vars == <<activated, turnLock, flushing, committed, outbox, reminder, inFlight, deactivationsLeft>>

Init ==
  /\ activated = {}
  /\ turnLock = [g \in Grains |-> None]
  /\ flushing = [g \in Grains |-> None]
  /\ committed = {}
  /\ outbox = [g \in Grains |-> {}]
  /\ reminder = [g \in Grains |-> FALSE]
  /\ inFlight = {}
  /\ deactivationsLeft = 1

\* ReceiveEnvelopeAsync begins on grain g when g is not holding a non-reentrant turn lock.
\* An interleaving flush timer (flushing[g]) does NOT block ReceiveEnvelopeAsync.
BeginReceive(e) ==
  LET g == Owner(e) IN
  /\ e \notin committed
  /\ turnLock[g] = None
  /\ e \in {"self_root", "cycle_root"} \/ e \in inFlight
  /\ activated' = activated \cup {g}
  /\ turnLock' = [turnLock EXCEPT ![g] = e]
  /\ UNCHANGED <<flushing, committed, outbox, reminder, inFlight, deactivationsLeft>>

\* Phase 2A WriteStateAsync commits state + PendingOutbox.
\* With Fault = "none", ReceiveEnvelopeAsync arms the durable reminder (when outbox non-empty)
\* and releases turnLock immediately; with Fault = "nested_flush", turnLock stays held until
\* the grain's emitted items finish.
CommitReceive(e) ==
  LET g == Owner(e)
      newOutbox == outbox[g] \cup Emits(e) IN
  /\ turnLock[g] = e
  /\ committed' = committed \cup {e}
  /\ outbox' = [outbox EXCEPT ![g] = newOutbox]
  /\ reminder' = [reminder EXCEPT ![g] =
        IF Fault = "no_reminder" THEN @ ELSE (newOutbox /= {})]
  /\ turnLock' = IF Fault = "nested_flush" /\ Emits(e) /= {}
                   THEN turnLock
                   ELSE [turnLock EXCEPT ![g] = None]
  /\ UNCHANGED <<activated, flushing, inFlight, deactivationsLeft>>

\* Start dispatching one pending outbox item on grain g.
\* In "none" mode, the interleaving timer can start whenever g is activated and not already flushing.
\* In "nested_flush" mode, it runs while turnLock[g] is held.
StartFlush(g, child) ==
  /\ g \in activated
  /\ child \in outbox[g]
  /\ flushing[g] = None
  /\ Fault /= "nested_flush" \/ turnLock[g] /= None
  /\ flushing' = [flushing EXCEPT ![g] = child]
  /\ inFlight' = inFlight \cup {child}
  /\ UNCHANGED <<activated, turnLock, committed, outbox, reminder, deactivationsLeft>>

\* Complete dispatching child once the target grain has committed it (and in nested_flush mode,
\* released its own turnLock, since ReceiveEnvelopeAsync only returns after its nested flush).
CompleteFlush(g, child) ==
  /\ flushing[g] = child
  /\ child \in committed
  /\ (Fault /= "nested_flush" \/ turnLock[Owner(child)] = None)
  /\ LET remaining == outbox[g] \ {child} IN
     /\ outbox' = [outbox EXCEPT ![g] = remaining]
     /\ flushing' = [flushing EXCEPT ![g] = None]
     /\ inFlight' = inFlight \ {child}
     /\ reminder' = [reminder EXCEPT ![g] =
           IF Fault = "no_reminder" THEN FALSE ELSE (remaining /= {})]
     /\ turnLock' = IF Fault = "nested_flush" /\ remaining = {}
                      THEN [turnLock EXCEPT ![g] = None]
                      ELSE turnLock
  /\ UNCHANGED <<activated, committed, deactivationsLeft>>

\* Idle grain deactivation / silo crash drops in-memory activation and in-flight flush,
\* while durable storage (committed, outbox) and durable reminder survive.
Deactivate(g) ==
  /\ g \in activated
  /\ deactivationsLeft > 0
  /\ turnLock[g] = None
  /\ activated' = activated \ {g}
  /\ flushing' = [flushing EXCEPT ![g] = None]
  /\ inFlight' = IF flushing[g] /= None THEN inFlight \ {flushing[g]} ELSE inFlight
  /\ deactivationsLeft' = deactivationsLeft - 1
  /\ UNCHANGED <<turnLock, committed, outbox, reminder>>

\* Durable outbox reminder wakes a deactivated grain; OnActivateAsync schedules flush.
WakeByReminder(g) ==
  /\ g \notin activated
  /\ reminder[g]
  /\ activated' = activated \cup {g}
  /\ UNCHANGED <<turnLock, flushing, committed, outbox, reminder, inFlight, deactivationsLeft>>

Next ==
  \/ \E e \in Events : BeginReceive(e) \/ CommitReceive(e)
  \/ \E g \in Grains, c \in Events : StartFlush(g, c) \/ CompleteFlush(g, c)
  \/ \E g \in Grains : Deactivate(g) \/ WakeByReminder(g)

Spec ==
  Init /\ [][Next]_vars
  /\ \A e \in Events : WF_vars(BeginReceive(e)) /\ WF_vars(CommitReceive(e))
  /\ \A g \in Grains, c \in Events : WF_vars(StartFlush(g, c)) /\ WF_vars(CompleteFlush(g, c))
  /\ \A g2 \in Grains : WF_vars(WakeByReminder(g2))

TypeOK ==
  /\ activated \subseteq Grains
  /\ turnLock \in [Grains -> Events \cup {None}]
  /\ flushing \in [Grains -> Events \cup {None}]
  /\ committed \subseteq Events
  /\ outbox \in [Grains -> SUBSET Events]
  /\ reminder \in [Grains -> BOOLEAN]
  /\ inFlight \subseteq Events
  /\ deactivationsLeft \in 0..1

NoStrandedOutboxWithoutReminder ==
  Fault = "none" => (\A g \in Grains : outbox[g] /= {} => reminder[g])

AllMessagesEventuallyCommitted == <>(committed = Events)
AllOutboxesEventuallyDrained == <>(\A g \in Grains : outbox[g] = {} /\ ~reminder[g])
====
