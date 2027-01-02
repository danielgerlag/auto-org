------------------------------ MODULE Crash ------------------------------
EXTENDS Naturals, Sequences
CONSTANT Fault
VARIABLES trace, phase, value, seen, pending, applied
vars == <<trace, phase, value, seen, pending, applied>>
Record(input, output) == trace' = Append(trace, <<input, output>>)
Digit(n) == IF n = 0 THEN "0" ELSE IF n = 1 THEN "1" ELSE "2"
Snapshot(v, s, p, a) == Digit(v) \o ":" \o Digit(s) \o ":" \o Digit(p) \o ":" \o Digit(a)

Init ==
    /\ phase = "start" /\ trace = <<>>
    /\ value = 0 /\ seen = 0 /\ pending = 0 /\ applied = 0

\* A is one command with one irreversible write. The destination deduplicates
\* by operation ID, even if the acknowledgement never reached the actor.
Kill(point) ==
    /\ phase = "start" /\ phase' = "killed"
    /\ value' = IF point = "precommit" THEN 0 ELSE 1
    /\ seen' = IF Fault = "torn" THEN 0 ELSE value'
    /\ pending' = value'
    /\ applied' = IF point = "postapply" THEN 1 ELSE 0
    /\ Record(point, IF applied' = 1 THEN "A killed" ELSE "killed")

Restart ==
    /\ phase = "killed" /\ phase' = "running"
    /\ pending' = 0
    /\ LET send == pending = 1 /\ Fault # "lost"
       IN /\ applied' = IF send THEN 1 ELSE applied
          /\ Record("restart", Snapshot(value, seen, pending, applied) \o (IF send THEN " A" ELSE ""))
    /\ UNCHANGED <<value, seen>>

Submit ==
    /\ phase \in {"running", "replayed"}
    /\ phase' = IF phase = "running" THEN "replayed" ELSE "done"
    /\ LET run == seen = 0 \/ Fault = "duplicate"
       IN /\ value' = IF run THEN value + 1 ELSE value
          /\ seen' = 1 /\ pending' = 0 /\ applied' = IF run THEN 1 ELSE applied
          /\ Record(IF phase = "running" THEN "redeliver" ELSE "duplicate",
                    (IF run THEN "A " ELSE "") \o Snapshot(value', seen', pending', applied'))

Next == (\E p \in {"precommit", "postcommit", "postapply"} : Kill(p)) \/ Restart \/ Submit
Spec == Init /\ [][Next]_vars
Atomic == phase = "killed" => value = seen /\ seen = pending
Delivered == phase = "running" => applied = value /\ pending = 0
Once == value <= 1
===========================================================================
