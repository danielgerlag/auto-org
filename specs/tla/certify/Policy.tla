------------------------------- MODULE Policy -------------------------------
EXTENDS Naturals, Sequences
CONSTANT Fault
\* Two actor keys compete for one correlation while a third key has its own
\* balance. Prices are in cents. This projects reservation and settlement
\* from DistributedBudget, excluding provider failures and lease recovery.
VARIABLES phase, trace, reserved, spent, control, tried, scores, roles
vars == <<phase, trace, reserved, spent, control, tried, scores, roles>>
Record(input, output) == trace' = Append(trace, <<input, output>>)
Init ==
    /\ phase = "start" /\ trace = <<>>
    /\ reserved = 0 /\ spent = 0 /\ control = 0 /\ tried = {}
    /\ scores = {} /\ roles = <<>>

Reserve ==
    /\ phase = "start" /\ phase' = "charging"
    /\ reserved' = 60
    /\ Record("reserve", "call=first reserved=60")
    /\ UNCHANGED <<spent, control, tried, scores, roles>>

Compete ==
    /\ phase = "charging" /\ "shared" \notin tried
    /\ tried' = tried \cup {"shared"}
    /\ LET allow == spent + (IF Fault = "overspend" THEN 0 ELSE reserved) + 60 <= 100
       IN /\ spent' = IF allow THEN spent + 60 ELSE spent
          /\ Record("compete", IF allow THEN "call=second allowed" ELSE "denied dead")
    /\ UNCHANGED <<phase, reserved, control, scores, roles>>

Control ==
    /\ phase = "charging" /\ "other" \notin tried
    /\ tried' = tried \cup {"other"}
    /\ control' = IF Fault = "scope" THEN 0 ELSE 60
    /\ Record("control", IF control' = 60 THEN "call=third independent=60" ELSE "denied")
    /\ UNCHANGED <<phase, reserved, spent, scores, roles>>

Settle ==
    /\ phase = "charging" /\ tried = {"shared", "other"}
    /\ spent' = spent + reserved /\ reserved' = 0 /\ phase' = "done"
    /\ Record("settle", "spent=60 reserved=0")
    /\ UNCHANGED <<control, tried, scores, roles>>

\* Integer millionths. The weight is one and the normalization range
\* is 0..2000000, so a score at n is n/2 before ties-to-even rounding.
Round(n) == IF n % 2 = 0 \/ n % 4 = 1 THEN n \div 2 ELSE (n+1) \div 2
Canonical == <<"Audit", "Finance", "Legal">>
Score(n) ==
    /\ IF phase = "start" THEN n = 5 ELSE phase = "scoring" /\ n \in {6, 7}
    /\ \A pair \in scores : pair[1] # n
    /\ roles' = IF Fault = "unordered" THEN <<"Finance", "Legal", "Audit">> ELSE Canonical
    /\ LET s == IF Fault = "rounding" /\ n = 5 THEN 3 ELSE Round(n)
           name == CASE n = 5 -> "midpoint" [] n = 6 -> "equal" [] n = 7 -> "above"
           result == CASE s = 2 -> "score=2" [] s = 3 -> "score=3" [] s = 4 -> "score=4"
       IN /\ scores' = scores \cup {<<n, s, s >= 3>>}
          /\ Record(name, result \o (IF s >= 3 THEN " ready " ELSE " waiting ") \o
                   roles'[1] \o " " \o roles'[2] \o " " \o roles'[3])
    /\ phase' = IF {6, 7} \subseteq {p[1] : p \in scores'} THEN "done" ELSE "scoring"
    /\ UNCHANGED <<reserved, spent, control, tried>>

Next == Reserve \/ Compete \/ Control \/ Settle \/ (\E n \in 5..7 : Score(n))
Spec == Init /\ [][Next]_vars
BudgetCap == reserved + spent <= 100
Independent == "other" \in tried => control = 60
Threshold == scores \subseteq {<<5,2,FALSE>>, <<6,3,TRUE>>, <<7,4,TRUE>>}
RoleOrder == scores # {} => roles = Canonical
=============================================================================
