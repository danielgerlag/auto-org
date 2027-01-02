-------------------------- MODULE RuntimeCompliance --------------------------
EXTENDS Naturals, Sequences
CONSTANT Fault
VARIABLES trace, phase, recovered, applied, pending, value, commits, upgraded
vars == <<trace, phase, recovered, applied, pending, value, commits, upgraded>>

\* Finite observable projection of OrderedToolDelivery and a suspended
\* ReentrantRebase turn overlapping LiveBundleUpgrade. A step records the
\* environment input followed by the ordered observations at its barrier.
Record(input, output) == trace' = Append(trace, <<input, output>>)
Init ==
    /\ trace = <<>>
    /\ phase = "start"
    /\ recovered = FALSE /\ applied = {} /\ pending = FALSE
    /\ value = 0 /\ commits = 0 /\ upgraded = FALSE

Park(lostAck) ==
    /\ phase = "start" /\ phase' = "dead"
    /\ applied' = IF lostAck THEN {"A"} ELSE {}
    /\ Record(IF lostAck THEN "lose" ELSE "park", "A held")
    /\ UNCHANGED <<recovered, pending, value, commits, upgraded>>

Queue ==
    /\ phase = "dead" /\ phase' = "blocked"
    /\ Record("queue", "held")
    /\ UNCHANGED <<applied, recovered, pending, value, commits, upgraded>>

Recover ==
    /\ phase = "blocked" /\ ~recovered /\ recovered' = TRUE
    /\ applied' = IF Fault = "overtake" THEN applied \cup {"B"} ELSE applied
    /\ Record("recover", IF "B" \in applied' THEN "B held" ELSE "held")
    /\ UNCHANGED <<phase, pending, value, commits, upgraded>>

Resolve(retry) ==
    /\ phase = "blocked" /\ phase' = "done"
    /\ applied' = applied \cup (IF retry THEN {"A", "B"} ELSE {"B"})
    /\ Record(IF retry THEN "retry" ELSE "release",
              IF retry THEN "A B clear" ELSE "B clear")
    /\ UNCHANGED <<recovered, pending, value, commits, upgraded>>

Initialize ==
    /\ phase = "start" /\ phase' = "ready" /\ value' = 7
    /\ Record("init", "amount=7")
    /\ UNCHANGED <<recovered, applied, pending, commits, upgraded>>

Suspend ==
    /\ phase = "ready" /\ phase' = "waiting"
    /\ Record("suspend", "suspended")
    /\ UNCHANGED <<recovered, applied, pending, value, commits, upgraded>>

Snapshot(v, n, migrated) ==
    (IF migrated THEN "total=" ELSE "amount=") \o
    (IF v = 12 THEN "12" ELSE "7") \o (IF n = 1 THEN ":1" ELSE ":2")

Migrate ==
    /\ phase \in {"waiting", "committed"} /\ ~pending
    /\ pending' = (phase = "waiting") /\ upgraded' = ~pending'
    /\ phase' = IF pending' THEN phase ELSE "renamed"
    /\ Record("migrate", IF pending' THEN "pending" ELSE Snapshot(value, commits, TRUE))
    /\ UNCHANGED <<recovered, applied, value, commits>>

Resume ==
    /\ phase = "waiting" /\ commits' = commits + 1
    /\ upgraded' = pending /\ pending' = FALSE
    /\ phase' = IF pending THEN "renamed" ELSE "committed"
    /\ value' = IF pending /\ Fault = "stale" THEN value ELSE 12
    /\ Record("resume", Snapshot(value', commits', upgraded'))
    /\ UNCHANGED <<recovered, applied>>

Replay ==
    /\ phase = "renamed" /\ phase' = "done"
    /\ commits' = IF Fault = "duplicate" THEN commits + 1 ELSE commits
    /\ Record("replay", Snapshot(value, commits', upgraded))
    /\ UNCHANGED <<recovered, applied, pending, value, upgraded>>

Next == Park(TRUE) \/ Park(FALSE) \/ Queue \/ Recover \/ Resolve(TRUE)
        \/ Resolve(FALSE) \/ Initialize \/ Suspend \/ Migrate \/ Resume \/ Replay
Spec == Init /\ [][Next]_vars
Ordered == phase \in {"dead", "blocked"} => "B" \notin applied
Preserved == upgraded => value = 12
Once == commits <= 1
=============================================================================
