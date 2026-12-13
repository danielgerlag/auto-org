---- MODULE CurationCrashRetry ----
EXTENDS Integers, FiniteSets

CONSTANTS Fault, Atomic
Stores == {"s1", "s2"}
Items == {"accept", "reject"}
Entries == Stores \X Items
None == <<"none", "none">>
Accepted(e) == e[2] = "accept"
Key(e) == IF Fault = "shared_namespace" THEN <<"s1", e[2]>> ELSE e

VARIABLES alive, crashesLeft, failuresLeft, staged, canonical, promotions,
          rejected, current, phase

vars == <<alive, crashesLeft, failuresLeft, staged, canonical, promotions,
          rejected, current, phase>>

Init ==
  /\ alive = TRUE /\ crashesLeft = 1 /\ failuresLeft = 1
  /\ staged = Entries
  /\ canonical = [e \in Entries |-> None]
  /\ promotions = [e \in Entries |-> 0]
  /\ rejected = {}
  /\ current = [s \in Stores |-> None]
  /\ phase = [s \in Stores |-> "idle"]

Select(s, e) ==
  /\ alive /\ phase[s] = "idle" /\ e \in staged /\ e[1] = s
  /\ current' = [current EXCEPT ![s] = e]
  /\ phase' = [phase EXCEPT ![s] = "filter"]
  /\ staged' = IF Fault = "delete_first" THEN staged \ {e} ELSE staged
  /\ UNCHANGED <<alive, crashesLeft, failuresLeft, canonical, promotions, rejected>>

Filter(s) ==
  /\ alive /\ phase[s] = "filter"
  /\ phase' = [phase EXCEPT ![s] = IF Accepted(current[s]) THEN "write" ELSE "reject"]
  /\ UNCHANGED <<alive, crashesLeft, failuresLeft, staged, canonical, promotions,
                 rejected, current>>

\* Atomic stores combine this write with staging removal. Other stores use a
\* stable proposal-derived key, then delete staging in a separate operation.
WriteCanonical(s) ==
  /\ alive /\ phase[s] = "write"
  /\ LET e == current[s] IN
       /\ canonical' = [canonical EXCEPT ![Key(e)] = e]
       /\ promotions' = [promotions EXCEPT
            ![e] = IF Fault = "fresh_identity" THEN @ + 1 ELSE 1]
       /\ staged' = IF Atomic THEN staged \ {e} ELSE staged
  /\ phase' = [phase EXCEPT ![s] = IF Atomic THEN "idle" ELSE "delete"]
  /\ current' = IF Atomic THEN [current EXCEPT ![s] = None] ELSE current
  /\ UNCHANGED <<alive, crashesLeft, failuresLeft, rejected>>

RemoveStaging(s) ==
  /\ alive /\ phase[s] \in {"delete", "reject"}
  /\ LET e == current[s] IN
       /\ staged' = staged \ {e}
       /\ rejected' = IF phase[s] = "reject" THEN rejected \cup {e} ELSE rejected
  /\ phase' = [phase EXCEPT ![s] = "idle"]
  /\ current' = [current EXCEPT ![s] = None]
  /\ UNCHANGED <<alive, crashesLeft, failuresLeft, canonical, promotions>>

\* Predicate, embedding or persistence errors leave the failed/unprocessed
\* proposal staged. A failure at "delete" includes ambiguous canonical success.
Fail(s) ==
  /\ alive /\ failuresLeft > 0 /\ phase[s] /= "idle"
  /\ failuresLeft' = failuresLeft - 1
  /\ phase' = [phase EXCEPT ![s] = "idle"]
  /\ current' = [current EXCEPT ![s] = None]
  /\ UNCHANGED <<alive, crashesLeft, staged, canonical, promotions, rejected>>

Crash ==
  /\ alive /\ crashesLeft > 0
  /\ alive' = FALSE /\ crashesLeft' = crashesLeft - 1
  /\ phase' = [s \in Stores |-> "idle"]
  /\ current' = [s \in Stores |-> None]
  /\ UNCHANGED <<failuresLeft, staged, canonical, promotions, rejected>>

Recover ==
  /\ ~alive /\ alive' = TRUE
  /\ UNCHANGED <<crashesLeft, failuresLeft, staged, canonical, promotions,
                 rejected, current, phase>>

Next ==
  \/ \E s \in Stores, e \in Entries : Select(s, e)
  \/ \E s \in Stores : Filter(s) \/ WriteCanonical(s) \/ RemoveStaging(s) \/ Fail(s)
  \/ Crash \/ Recover

Spec ==
  Init /\ [][Next]_vars
  /\ WF_vars(Recover)
  /\ \A s \in Stores :
       /\ WF_vars(\E e \in Entries : Select(s, e))
       /\ WF_vars(Filter(s))
       /\ WF_vars(WriteCanonical(s))
       /\ WF_vars(RemoveStaging(s))

TypeOK ==
  /\ alive \in BOOLEAN /\ crashesLeft \in 0..1 /\ failuresLeft \in 0..1
  /\ staged \subseteq Entries /\ rejected \subseteq Entries
  /\ canonical \in [Entries -> Entries \cup {None}]
  /\ promotions \in [Entries -> 0..2]
  /\ current \in [Stores -> Entries \cup {None}]
  /\ phase \in [Stores -> {"idle", "filter", "write", "delete", "reject"}]

NoProposalLost ==
  \A e \in Entries : e \in staged \/ canonical[Key(e)] = e \/ e \in rejected
NoDuplicatePromotion == \A e \in Entries : promotions[e] <= 1
StoreIsolation == \A e \in Entries : canonical[e] = None \/ canonical[e] = e
RejectedNeverCanonical == \A e \in Entries : ~Accepted(e) => promotions[e] = 0
EveryProposalEventuallyDecided ==
  <>(staged = {} /\ \A e \in Entries : Accepted(e) => promotions[e] = 1)
====
