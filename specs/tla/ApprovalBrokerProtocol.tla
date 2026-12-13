---- MODULE ApprovalBrokerProtocol ----
\* Formal TLA+ specification of `WebhookHumanApprovalBroker` & `InteractiveApprovalBroker`
\* concurrency lifecycle (`src/core/AutoOrg.Runtime/IngressAndApprovals.cs` &
\* `src/core/AutoOrg.Visualizer/InteractiveApprovalBroker.cs`):
\*   - Racing approvers (Approve vs. Reject arriving simultaneously)
\*   - Stale-hash approval submissions (must return 409 Conflict without resolving TCS)
\*   - SLA `timeoutCts` firing concurrently with an approver click
\*   - Awaiting HTTP caller disconnecting (`CancellationToken` canceled) mid-wait
\*   - Guaranteed `finally { _pending.TryRemove(...) }` cleanup with zero map leaks!
EXTENDS Integers, FiniteSets

CONSTANTS
  ValidHash,  \* e.g. "h1"
  StaleHash   \* e.g. "h_stale"

Hashes == {ValidHash, StaleHash}
TcsStates == {"OPEN", "APPROVED", "REJECTED", "TIMEOUT", "CANCELED"}

VARIABLES
  callerState,       \* "INIT" | "WAITING" | "DONE"
  inPendingMap,      \* BOOLEAN: whether correlation entry is currently in `_pending`
  pendingHash,       \* BoundHash stored in `_pending` entry
  tcsState,          \* Single-shot TaskCompletionSource state \in TcsStates
  winningOutcomes,   \* Count of transitions that actually won `TrySetResult` / `TrySetCanceled`
  staleHashAccepted  \* Safety latch: TRUE if a StaleHash ever resolved `tcsState`

vars == <<callerState, inPendingMap, pendingHash, tcsState, winningOutcomes, staleHashAccepted>>

Init ==
  /\ callerState = "INIT"
  /\ inPendingMap = FALSE
  /\ pendingHash = ValidHash
  /\ tcsState = "OPEN"
  /\ winningOutcomes = 0
  /\ staleHashAccepted = FALSE

\* Broker inserts `(correlationId, (request, tcs))` into `_pending` and awaits `tcs.Task`
ParkRequest ==
  /\ callerState = "INIT"
  /\ callerState' = "WAITING"
  /\ inPendingMap' = TRUE
  /\ pendingHash' = ValidHash
  /\ UNCHANGED <<tcsState, winningOutcomes, staleHashAccepted>>

\* Two human approvers may race submitting APPROVED or REJECTED (with ValidHash or StaleHash!)
SubmitDecision(outcome, hash) ==
  /\ inPendingMap
  /\ outcome \in {"APPROVED", "REJECTED"}
  /\ hash \in Hashes
  /\ IF hash /= pendingHash THEN
       \* BoundHash mismatch -> 409 Conflict, ZERO effect on TCS!
       /\ UNCHANGED vars
     ELSE IF tcsState = "OPEN" THEN
       \* First valid winner resolves the single-shot TaskCompletionSource atomically!
       /\ tcsState' = outcome
       /\ winningOutcomes' = winningOutcomes + 1
       /\ IF hash = StaleHash THEN staleHashAccepted' = TRUE ELSE UNCHANGED staleHashAccepted
       /\ UNCHANGED <<callerState, inPendingMap, pendingHash>>
     ELSE
       \* Losing racer (another approver, timeout, or disconnect already won) -> TrySetResult returns FALSE!
       /\ UNCHANGED vars

\* Broker SLA timeout timer (`timeoutCts`) fires concurrently!
TimeoutFires ==
  /\ inPendingMap
  /\ IF tcsState = "OPEN" THEN
       /\ tcsState' = "TIMEOUT"
       /\ winningOutcomes' = winningOutcomes + 1
       /\ UNCHANGED <<callerState, inPendingMap, pendingHash, staleHashAccepted>>
     ELSE
       /\ UNCHANGED vars

\* Awaiting HTTP client disconnects (`ct.Register(() => tcs.TrySetCanceled(ct))`)!
ClientDisconnects ==
  /\ callerState = "WAITING"
  /\ IF tcsState = "OPEN" THEN
       /\ tcsState' = "CANCELED"
       /\ winningOutcomes' = winningOutcomes + 1
       /\ UNCHANGED <<callerState, inPendingMap, pendingHash, staleHashAccepted>>
     ELSE
       /\ UNCHANGED vars

\* `finally { _pending.TryRemove(...) }` runs once `tcs.Task` completes (approved, rejected, timeout, or canceled!)
FinallyCleanup ==
  /\ callerState = "WAITING"
  /\ tcsState /= "OPEN"
  /\ callerState' = "DONE"
  /\ inPendingMap' = FALSE
  /\ UNCHANGED <<pendingHash, tcsState, winningOutcomes, staleHashAccepted>>

Next ==
  \/ ParkRequest
  \/ \E o \in {"APPROVED", "REJECTED"}, h \in Hashes : SubmitDecision(o, h)
  \/ TimeoutFires
  \/ ClientDisconnects
  \/ FinallyCleanup

Fairness ==
  /\ WF_vars(ParkRequest)
  /\ WF_vars(TimeoutFires)
  /\ WF_vars(FinallyCleanup)

Spec == Init /\ [][Next]_vars /\ Fairness

\* ==================== SAFETY INVARIANTS ====================

TypeOK ==
  /\ callerState \in {"INIT", "WAITING", "DONE"}
  /\ inPendingMap \in BOOLEAN
  /\ tcsState \in TcsStates

\* Single-shot mutual exclusion: AT MOST ONE of (Approve, Reject, Timeout, Cancel) EVER wins!
SingleWinningOutcome ==
  winningOutcomes <= 1

NoStaleHashResolution ==
  ~staleHashAccepted

\* Zero `_pending` dictionary leaks once the awaiting request returns or cancels!
NoPendingMapLeak ==
  callerState = "DONE" => (~inPendingMap /\ tcsState /= "OPEN" /\ winningOutcomes = 1)

\* ==================== TEMPORAL LIVENESS ====================

\* Every parked approval request eventually resolves to a single outcome and removes itself from `_pending`
EventualResolutionAndCleanup ==
  <>(callerState = "DONE" /\ ~inPendingMap /\ winningOutcomes = 1)

====
