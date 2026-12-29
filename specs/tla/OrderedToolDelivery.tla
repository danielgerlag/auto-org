---- MODULE OrderedToolDelivery ----
EXTENDS Integers

\* Two committed batches of one stateful instance, numbered in commit order.
\* An acknowledgement can be lost after application. A destination that
\* deduplicates stable operation IDs treats a replay as the same write.
CONSTANT Fault
Batches == 1..2
Workers == {"dispatcher", "reaper"}
VARIABLES committed, owner, applied, acked, dead, discarded
vars == <<committed, owner, applied, acked, dead, discarded>>

Init ==
    /\ committed = 0
    /\ owner = [b \in Batches |-> "none"]
    /\ applied = {}
    /\ acked = {}
    /\ dead = {}
    /\ discarded = {}

Commit ==
    /\ committed < 2
    /\ committed' = committed + 1
    /\ UNCHANGED <<owner, applied, acked, dead, discarded>>

Claim(b, w) ==
    /\ b <= committed /\ b \notin (acked \cup dead \cup discarded)
    /\ owner[b] = "none"
    /\ \/ Fault = "recovery_overtakes" /\ w = "reaper"
       \/ \A i \in 1..(b-1) : i \in (acked \cup discarded)
    /\ owner' = [owner EXCEPT ![b] = w]
    /\ UNCHANGED <<committed, applied, acked, dead, discarded>>

Apply(b) ==
    /\ owner[b] \in Workers
    /\ applied' = applied \cup {b}
    /\ UNCHANGED <<committed, owner, acked, dead, discarded>>

\* Lease expiry, failure before applying, and lost acknowledgement all
\* release the claim. Only an acknowledgement removes a delivered batch.
Finish(b, result) ==
    /\ owner[b] \in Workers
    /\ result = "ack" => b \in applied
    /\ owner' = [owner EXCEPT ![b] = "none"]
    /\ acked' = IF result = "ack" THEN acked \cup {b} ELSE acked
    /\ dead' = IF result = "dead" THEN dead \cup {b} ELSE dead
    /\ UNCHANGED <<committed, applied, discarded>>

Resolve(b, drop) ==
    /\ b \in dead
    /\ dead' = dead \ {b}
    /\ discarded' = IF drop THEN discarded \cup {b} ELSE discarded
    /\ UNCHANGED <<committed, owner, applied, acked>>

Next ==
    \/ Commit
    \/ \E b \in Batches :
        \/ \E w \in Workers : Claim(b, w)
        \/ Apply(b)
        \/ \E result \in {"ack", "retry", "dead"} : Finish(b, result)
        \/ \E drop \in BOOLEAN : Resolve(b, drop)

Spec == Init /\ [][Next]_vars
TypeOK ==
    /\ committed \in 0..2
    /\ owner \in [Batches -> Workers \cup {"none"}]
    /\ applied \subseteq 1..committed /\ acked \subseteq applied
    /\ dead \subseteq 1..committed /\ discarded \subseteq 1..committed

ToolOrderAcrossBatches == 2 \in applied => 1 \in (acked \cup discarded)
====
