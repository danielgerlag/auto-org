-------------------------- MODULE Interleaving --------------------------
EXTENDS Naturals, Sequences, FiniteSets
CONSTANT Fault
VARIABLES trace, phase, started, finished, copies, ids, hits, outputs
vars == <<trace, phase, started, finished, copies, ids, hits, outputs>>

\* Two callers of a reentrant counter. Each blocks once inside a read.
\* Copies have the same envelope and payload. Distinct requests add 1 and 2.
Callers == {"left", "right"}
Digit(n) == <<"0","1","2","3","4">>[n+1]
Init ==
    /\ phase = "start" /\ trace = <<>> /\ started = {} /\ finished = {}
    /\ copies = FALSE /\ ids = {} /\ hits = 0 /\ outputs = 0

Begin(c) ==
    /\ phase = "start" /\ phase' = "running" /\ copies' = c
    /\ trace' = Append(trace, <<IF c THEN "copies" ELSE "distinct", "outputs=0">>)
    /\ UNCHANGED <<started, finished, ids, hits, outputs>>

Start(i) ==
    /\ phase = "running" /\ i \notin started /\ started' = started \cup {i}
    /\ outputs' = IF Fault = "premature" THEN outputs + 1 ELSE outputs
    /\ trace' = Append(trace, <<i, "outputs=" \o Digit(outputs')>>)
    /\ UNCHANGED <<phase, finished, copies, ids, hits>>

Finish(i) ==
    /\ phase = "running" /\ i \in started \ finished
    \* Sequential redelivery is checked in the recovery profile. Here both
    \* copies must reach the tool before either can commit.
    /\ copies => started = Callers
    /\ finished' = finished \cup {i}
    /\ phase' = IF finished' = Callers THEN "done" ELSE phase
    /\ LET id == IF copies THEN "left" ELSE i
           commit == id \notin ids \/ Fault = "duplicate"
           base == IF Fault = "stale" THEN 0 ELSE hits
       IN /\ ids' = ids \cup {id}
          /\ hits' = IF commit THEN base + (IF id = "left" THEN 1 ELSE 2) ELSE hits
          /\ outputs' = IF commit THEN outputs + 1 ELSE outputs
    /\ trace' = Append(trace, <<IF i = "left" THEN "finishleft" ELSE "finishright",
          "hits=" \o Digit(hits') \o ":ids=" \o Digit(Cardinality(ids')) \o ":outputs=" \o Digit(outputs')>>)
    /\ UNCHANGED <<started, copies>>

Next == Begin(TRUE) \/ Begin(FALSE) \/ (\E i \in Callers : Start(i) \/ Finish(i))
Spec == Init /\ [][Next]_vars
AfterCommit == outputs <= Cardinality(finished)
ExactlyOnce == outputs <= Cardinality(finished) => outputs = Cardinality(ids)
Rebased == outputs = Cardinality(ids) => hits = (IF "left" \in ids THEN 1 ELSE 0) + (IF "right" \in ids THEN 2 ELSE 0)
=============================================================================
