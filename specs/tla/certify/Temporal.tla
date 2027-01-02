------------------------------- MODULE Temporal -------------------------------
EXTENDS Naturals, Sequences
CONSTANT Fault
VARIABLES trace, phase, owner, armed, cancelled, delivered, stashed, queued, hits
vars == <<trace, phase, owner, armed, cancelled, delivered, stashed, queued, hits>>
alarm == <<owner, armed, cancelled, delivered>>
work == <<stashed, queued, hits>>

Record(input, output) == trace' = Append(trace, <<input, output>>)
Init ==
    /\ trace = <<>> /\ phase = "start"
    /\ owner = "" /\ armed = FALSE /\ cancelled = FALSE /\ delivered = ""
    /\ stashed = FALSE /\ queued = FALSE /\ hits = 0

\* The most recent owner survives restart. A cancelled registration produces no tick.
Schedule ==
    /\ phase \in {"start", "armed"}
    /\ owner' = IF phase = "start" THEN "first" ELSE "second"
    /\ phase' = IF phase = "start" THEN "armed" ELSE "replaced"
    /\ armed' = TRUE
    /\ Record(IF phase = "start" THEN "arm" ELSE "replace", "active")
    /\ UNCHANGED <<cancelled, delivered, work>>

Cancel ==
    /\ phase \in {"armed", "replaced"} /\ phase' = "cancelled"
    /\ cancelled' = TRUE /\ armed' = (Fault = "cancel")
    /\ Record("cancel", IF armed' THEN "active" ELSE "idle")
    /\ UNCHANGED <<owner, delivered, work>>

RestartAlarm ==
    /\ phase \in {"armed", "replaced", "cancelled"} /\ phase' = "loaded"
    /\ Record("restart", IF armed THEN "active" ELSE "idle")
    /\ UNCHANGED <<alarm, work>>

Tick ==
    /\ phase = "loaded" /\ phase' = "done" /\ armed' = FALSE
    /\ delivered' = IF ~armed THEN "" ELSE IF Fault = "correlation" THEN "K" ELSE owner
    /\ Record("tick", IF armed THEN delivered' \o " idle ticks=1" ELSE "idle ticks=0")
    /\ UNCHANGED <<owner, cancelled, work>>

\* Open commits the released envelope before delivery. Recovery loses the handoff.
Stash ==
    /\ phase = "start" /\ phase' = "waiting" /\ stashed' = TRUE
    /\ Record("stash", "stash=1:0:0:0")
    /\ UNCHANGED <<alarm, queued, hits>>

RestartStash ==
    /\ phase = "waiting" /\ phase' = "restored"
    /\ Record("restart", "stash=1:0:0:0")
    /\ UNCHANGED <<alarm, work>>

Open ==
    /\ phase \in {"waiting", "restored"} /\ phase' = "queued"
    /\ stashed' = FALSE /\ queued' = stashed
    /\ Record("open", "stash=0:1:0:0")
    /\ UNCHANGED <<alarm, hits>>

Recover ==
    /\ phase = "queued" /\ phase' = "processed" /\ queued' = FALSE
    /\ hits' = IF queued /\ Fault # "lost" THEN 1 ELSE 0
    /\ Record("recover", IF hits' = 1 THEN "stash=0:0:1:1" ELSE "stash=0:0:0:0")
    /\ UNCHANGED <<alarm, stashed>>

Replay ==
    /\ phase = "processed" /\ phase' = "done"
    /\ hits' = IF Fault = "duplicate" THEN hits + 1 ELSE hits
    /\ Record("replay", IF hits' = 2 THEN "stash=0:0:2:1" ELSE "stash=0:0:1:1")
    /\ UNCHANGED <<alarm, stashed, queued>>

Next == Schedule \/ Cancel \/ RestartAlarm \/ Tick \/ Stash \/ RestartStash \/ Open \/ Recover \/ Replay
Spec == Init /\ [][Next]_vars
Correlated == phase = "done" /\ owner # "" /\ ~cancelled => delivered = owner
Cancelled == cancelled => ~armed /\ delivered = ""
Preserved == phase = "processed" => hits = 1
Once == hits <= 1
=============================================================================
