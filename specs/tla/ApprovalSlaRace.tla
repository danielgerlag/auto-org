---- MODULE ApprovalSlaRace ----
\* Formal TLA+ specification of Human Approval (`ApprovalGranted`) vs. Orleans SLA Reminder
\* (`ReceiveReminder` / `on_timeout -> default_reject | escalate`) mutual exclusion across
\* silo crashes, duplicate human clicks, stale payload hashes, and duplicate reminder ticks
\* (implemented in `AutoOrg.Runtime.Orleans.OrgActorGrain.ResolvedApprovalGates`).
EXTENDS Integers, FiniteSets

CONSTANTS
  ValidHash,  \* e.g. "h1"
  StaleHash   \* e.g. "h_old"

Hashes == {ValidHash, StaleHash}
Outcomes == {"PENDING", "APPROVED", "TIMED_OUT"}

VARIABLES
  gateState,           \* Durable ResolvedApprovalGates[gateId]: "PENDING" | "APPROVED" | "TIMED_OUT"
  reminderRegistered,  \* Durable Orleans Reminder table entry exists?
  siloAlive,           \* Whether current grain silo is up (may crash between WriteStateAsync & UnregisterReminder!)
  crashesRemaining,    \* Finite crash budget so liveness holds
  humanClicked,        \* Whether human submitted ApprovalGranted(ValidHash)
  approvedCount,       \* Count of irreversible approval commits (payment captures)
  escalatedCount       \* Count of SLA timeout rejections / escalations

vars == <<gateState, reminderRegistered, siloAlive, crashesRemaining,
          humanClicked, approvedCount, escalatedCount>>

Init ==
  /\ gateState = "PENDING"
  /\ reminderRegistered = TRUE
  /\ siloAlive = TRUE
  /\ crashesRemaining = 2
  /\ humanClicked = FALSE
  /\ approvedCount = 0
  /\ escalatedCount = 0

\* Human clicks Approve with a STALE hash (must ALWAYS be rejected with zero state change)
StaleHashApproval ==
  /\ siloAlive
  /\ UNCHANGED vars

\* Human clicks Approve with the ValidHash (may race with ReceiveReminder or be retried!)
ReceiveApprovalGranted ==
  /\ siloAlive
  /\ humanClicked' = TRUE
  /\ IF gateState = "PENDING" THEN
       \* Atomic WriteStateAsync: record APPROVED + commit irreversible approval
       \* Note: reminderRegistered stays TRUE until UnregisterReminder runs (silo may crash in between!)
       /\ gateState' = "APPROVED"
       /\ approvedCount' = approvedCount + 1
     ELSE
       \* Either already APPROVED (duplicate click) OR already TIMED_OUT ("ApprovalGateExpired") -> NO-OP!
       /\ UNCHANGED <<gateState, approvedCount>>
  /\ UNCHANGED <<reminderRegistered, siloAlive, crashesRemaining, escalatedCount>>

\* Orleans Reminder tick fires (`ReceiveReminder`) — may fire before approval, AFTER approval
\* (if silo crashed before UnregisterReminder!), or fire multiple duplicate ticks!
ReceiveSlaReminderTick ==
  /\ siloAlive
  /\ reminderRegistered
  /\ IF gateState = "PENDING" THEN
       \* Atomic WriteStateAsync: record TIMED_OUT + emit single SLA escalation/rejection
       /\ gateState' = "TIMED_OUT"
       /\ escalatedCount' = escalatedCount + 1
     ELSE
       \* Gate ALREADY resolved (APPROVED or TIMED_OUT) -> mutual exclusion & dedup guard blocks escalation!
       /\ UNCHANGED <<gateState, escalatedCount>>
  /\ UNCHANGED <<reminderRegistered, siloAlive, crashesRemaining, humanClicked, approvedCount>>

\* Post-commit UnregisterReminder cleans up the reminder entry once gateState /= PENDING
UnregisterReminder ==
  /\ siloAlive
  /\ reminderRegistered
  /\ gateState /= "PENDING"
  /\ reminderRegistered' = FALSE
  /\ UNCHANGED <<gateState, siloAlive, crashesRemaining, humanClicked, approvedCount, escalatedCount>>

\* Silo crashes at ANY moment (including right between WriteStateAsync and UnregisterReminder!)
SiloCrash ==
  /\ siloAlive
  /\ crashesRemaining > 0
  /\ siloAlive' = FALSE
  /\ crashesRemaining' = crashesRemaining - 1
  /\ UNCHANGED <<gateState, reminderRegistered, humanClicked, approvedCount, escalatedCount>>

\* Orleans cluster detects dead silo and reactivates grain on a surviving silo from durable storage
SiloReactivate ==
  /\ ~siloAlive
  /\ siloAlive' = TRUE
  /\ UNCHANGED <<gateState, reminderRegistered, crashesRemaining, humanClicked, approvedCount, escalatedCount>>

Next ==
  \/ StaleHashApproval
  \/ ReceiveApprovalGranted
  \/ ReceiveSlaReminderTick
  \/ UnregisterReminder
  \/ SiloCrash
  \/ SiloReactivate

Fairness ==
  /\ WF_vars(SiloReactivate)
  /\ WF_vars(ReceiveSlaReminderTick)
  /\ WF_vars(UnregisterReminder)

Spec == Init /\ [][Next]_vars /\ Fairness

\* ==================== SAFETY INVARIANTS ====================

TypeOK ==
  /\ gateState \in Outcomes
  /\ reminderRegistered \in BOOLEAN
  /\ siloAlive \in BOOLEAN

\* CRITICAL MUTUAL EXCLUSION: An order is NEVER both approved AND timed-out/escalated!
ApprovalAndTimeoutMutuallyExclusive ==
  ~(approvedCount > 0 /\ escalatedCount > 0)

\* At most one approval commit and at most one SLA timeout escalation ever occur
AtMostOnceResolution ==
  /\ approvedCount <= 1
  /\ escalatedCount <= 1
  /\ approvedCount + escalatedCount <= 1

\* Durable gateState matches exact side-effect counters
StateMatchesSideEffects ==
  /\ (gateState = "APPROVED") <=> (approvedCount = 1)
  /\ (gateState = "TIMED_OUT") <=> (escalatedCount = 1)

\* ==================== TEMPORAL LIVENESS ====================

\* Every parked gate eventually resolves to exactly ONE terminal outcome and unregisters its reminder
EventualSingleTerminalResolution ==
  <>(gateState \in {"APPROVED", "TIMED_OUT"} /\ approvedCount + escalatedCount = 1 /\ ~reminderRegistered)

====
