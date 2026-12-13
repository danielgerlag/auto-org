---- MODULE DistributedBudget ----
\* Formal TLA+ specification of Multi-Pod Distributed Correlation Budget Enforcement
\* using atomic pre-call reservations, post-call actual-cost reconciliation, and
\* crash-safe lease expiry when a pod is SIGKILLed mid-LLM-call.
\*
\* Models:
\*   - Multiple pods executing concurrent LLM/tool steps for the SAME correlation ID
\*   - Shared atomic budget ledger (e.g. Postgres `SELECT ... FOR UPDATE` / conditional `UPDATE`)
\*   - Pre-call reservation (`reserve_cents`) before invoking Foundry LLM / tool
\*   - Post-call reconciliation: settles `actual <= reserved` and refunds `reserved - actual`
\*   - Mid-call pod `SIGKILL` (crashed pod cannot reconcile; lease reaper expires its stale reservation!)
\*   - Hard budget ceiling: `spent + totalReserved <= MaxBudget` ALWAYS holds across all pods!
EXTENDS Integers, FiniteSets

CONSTANTS
  Pods,        \* e.g. {"p1", "p2", "p3"}
  MaxBudget,   \* Hard correlation cost cap in cents, e.g. 5
  ReserveCost, \* Conservative worst-case pre-call reserve per step, e.g. 2
  MaxCrashes   \* Finite crash budget so liveness holds

RECURSIVE SumMap(_, _)
SumMap(f, S) ==
  IF S = {} THEN 0
  ELSE LET x == CHOOSE y \in S : TRUE IN f[x] + SumMap(f, S \ {x})

VARIABLES
  livePods,          \* Currently alive pods
  spent,             \* Durably committed actual cost spent so far
  reserved,          \* [p \in Pods -> Nat]: active pre-call budget reservation held by pod p
  podStep,           \* [p \in Pods -> "IDLE" | "CALLING" | "BREACHED"]
  completedCalls,    \* Count of completed LLM/tool calls
  actualSpentTotal,  \* Ghost variable summing actual cost of every invoked external call (detects overspend!)
  crashesRemaining   \* Remaining SIGKILL budget

vars == <<livePods, spent, reserved, podStep, completedCalls, actualSpentTotal, crashesRemaining>>

TotalReserved == SumMap(reserved, Pods)

Init ==
  /\ livePods = Pods
  /\ spent = 0
  /\ reserved = [p \in Pods |-> 0]
  /\ podStep = [p \in Pods |-> "IDLE"]
  /\ completedCalls = 0
  /\ actualSpentTotal = 0
  /\ crashesRemaining = MaxCrashes

\* Atomic DB check-and-reserve: succeeds iff `spent + TotalReserved + ReserveCost <= MaxBudget`.
\* Otherwise deterministically breaches/escalates WITHOUT invoking the LLM/tool!
TryReserveForCall(p) ==
  /\ p \in livePods
  /\ podStep[p] = "IDLE"
  /\ reserved[p] = 0
  /\ IF spent + TotalReserved + ReserveCost <= MaxBudget THEN
       /\ reserved' = [reserved EXCEPT ![p] = ReserveCost]
       /\ podStep' = [podStep EXCEPT ![p] = "CALLING"]
       /\ UNCHANGED <<livePods, spent, completedCalls, actualSpentTotal, crashesRemaining>>
     ELSE
       /\ podStep' = [podStep EXCEPT ![p] = "BREACHED"]
       /\ UNCHANGED <<livePods, spent, reserved, completedCalls, actualSpentTotal, crashesRemaining>>

\* Pod finishes LLM/tool call with `actual \in 1..ReserveCost`, settles `actual` into `spent`,
\* and atomically refunds unused `ReserveCost - actual` back to the correlation budget!
CompleteAndReconcile(p, actual) ==
  /\ p \in livePods
  /\ podStep[p] = "CALLING"
  /\ reserved[p] = ReserveCost
  /\ actual \in 1..ReserveCost
  /\ spent' = spent + actual
  /\ actualSpentTotal' = actualSpentTotal + actual
  /\ reserved' = [reserved EXCEPT ![p] = 0]
  /\ podStep' = [podStep EXCEPT ![p] = "IDLE"]
  /\ completedCalls' = completedCalls + 1
  /\ UNCHANGED <<livePods, crashesRemaining>>

\* Pod is SIGKILLed mid-LLM-call! Worst-case external provider may have charged up to `ReserveCost`,
\* so the lease reaper conservatively settles the expired reservation (never under-counting spent!).
SigkillCallingPod(p) ==
  /\ crashesRemaining > 0
  /\ p \in livePods
  /\ Cardinality(livePods) > 1
  /\ podStep[p] = "CALLING"
  /\ livePods' = livePods \ {p}
  /\ podStep' = [podStep EXCEPT ![p] = "IDLE"]
  /\ crashesRemaining' = crashesRemaining - 1
  \* Assume worst-case external charge occurred before SIGKILL
  /\ actualSpentTotal' = actualSpentTotal + reserved[p]
  /\ UNCHANGED <<spent, reserved, completedCalls>>

\* Surviving pod's lease reaper settles an expired reservation from a dead pod (conservative charge)
ReapExpiredReservation(p) ==
  /\ p \notin livePods
  /\ reserved[p] > 0
  /\ spent' = spent + reserved[p]
  /\ reserved' = [reserved EXCEPT ![p] = 0]
  /\ UNCHANGED <<livePods, podStep, completedCalls, actualSpentTotal, crashesRemaining>>

Next ==
  \/ \E p \in Pods : TryReserveForCall(p)
  \/ \E p \in Pods, a \in 1..ReserveCost : CompleteAndReconcile(p, a)
  \/ \E p \in Pods : SigkillCallingPod(p)
  \/ \E p \in Pods : ReapExpiredReservation(p)

Fairness ==
  /\ \A p \in Pods :
       /\ WF_vars(TryReserveForCall(p))
       /\ WF_vars(\E a \in 1..ReserveCost : CompleteAndReconcile(p, a))
       /\ WF_vars(ReapExpiredReservation(p))

Spec == Init /\ [][Next]_vars /\ Fairness

\* ==================== SAFETY INVARIANTS ====================

TypeOK ==
  /\ livePods \subseteq Pods
  /\ livePods /= {}
  /\ spent >= 0
  /\ \A p \in Pods : reserved[p] \in {0, ReserveCost}
  /\ \A p \in Pods : podStep[p] \in {"IDLE", "CALLING", "BREACHED"}

\* CRITICAL: Total committed spend + all active cross-pod reservations NEVER exceeds MaxBudget!
BudgetCeilingNeverExceeded ==
  /\ spent + TotalReserved <= MaxBudget
  /\ actualSpentTotal <= MaxBudget

\* Ledger NEVER under-counts actual external spend once dead reservations are accounted for
LedgerConservativeBound ==
  actualSpentTotal <= spent + TotalReserved

\* No live IDLE or BREACHED pod ever leaks a non-zero reservation
NoLeakedReservationOnLivePod ==
  \A p \in livePods : podStep[p] /= "CALLING" => reserved[p] = 0

\* ==================== TEMPORAL LIVENESS ====================

\* Eventually all reservations settle (including after SIGKILLs) and either budget is exhausted
\* (`spent + ReserveCost > MaxBudget`) with live pods cleanly BREACHED, zero leaked reservations!
EventualBudgetTerminationAndReap ==
  <>(TotalReserved = 0 /\ spent + ReserveCost > MaxBudget /\ \A p \in livePods : podStep[p] = "BREACHED")

====
