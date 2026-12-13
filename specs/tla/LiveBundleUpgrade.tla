---- MODULE LiveBundleUpgrade ----
\* Formal TLA+ specification of auto-org's Zero-Downtime Bundle Upgrade protocol
\* (`OrgFabricEngine.UpgradeBundleAsync`, `AutoOrgLangGraphEngine.upgrade_bundle`,
\*  and Orleans `OrgActorGrain.MigrateStateAsync`).
\*
\* Models:
\*   - Chained live upgrades v1 -> v2 -> v3 using EITHER `MigrateInPlace` OR `DrainInFlight`
\*   - Atomic read/write upgrade gate (blocks new turns during upgrade; waits for active turns to drain)
\*   - `TryAdd` pinning for `DrainInFlight` so a chained v2 -> v3 upgrade NEVER overwrites a v1-pinned instance
\*   - Pending outbox preservation across in-place state migrations
\*   - Completion / unpinning of drained instances once their in-flight work finishes
EXTENDS Integers, FiniteSets

CONSTANTS Keys \* Finite actor entity keys, e.g. {"k1", "k2"}

Versions == {1, 2, 3}
None == 0

VARIABLES
  activeVersion,   \* Current cluster/engine active bundle version \in Versions
  upgradeWaiting,  \* TRUE while UpgradeBundleAsync holds the write gate waiting for active turns to drain
  inFlightTurn,    \* [k \in Keys -> {None} \cup Versions]: version currently executing a turn on key k
  stateVersion,    \* [k \in Keys -> Versions]: durable schema version of key k's persisted state
  pinnedVersion,   \* [k \in Keys -> {None} \cup Versions]: DrainInFlight pinned version (TryAdd semantics!)
  pendingOutbox,   \* [k \in Keys -> BOOLEAN]: whether key k has an unflushed post-commit outbox
  outboxCreated,   \* [k \in Keys -> BOOLEAN]: latch tracking if an outbox was created on k
  outboxFlushed,   \* [k \in Keys -> BOOLEAN]: latch tracking if k's outbox was actually flushed
  schemaMismatch   \* Safety violation flag: TRUE if any turn ever ran with handlerVersion /= stateVersion[k]

vars == <<activeVersion, upgradeWaiting, inFlightTurn, stateVersion, pinnedVersion,
          pendingOutbox, outboxCreated, outboxFlushed, schemaMismatch>>

EffectiveVersion(k) ==
  IF pinnedVersion[k] /= None THEN pinnedVersion[k] ELSE activeVersion

Init ==
  /\ activeVersion = 1
  /\ upgradeWaiting = FALSE
  /\ inFlightTurn = [k \in Keys |-> None]
  /\ stateVersion = [k \in Keys |-> 1]
  /\ pinnedVersion = [k \in Keys |-> None]
  /\ pendingOutbox = [k \in Keys |-> FALSE]
  /\ outboxCreated = [k \in Keys |-> FALSE]
  /\ outboxFlushed = [k \in Keys |-> FALSE]
  /\ schemaMismatch = FALSE

\* Start an actor turn on key `k`: blocked while `upgradeWaiting` holds the exclusive upgrade gate
StartTurn(k) ==
  /\ ~upgradeWaiting
  /\ inFlightTurn[k] = None
  /\ LET v == EffectiveVersion(k) IN
     /\ inFlightTurn' = [inFlightTurn EXCEPT ![k] = v]
     /\ schemaMismatch' = (schemaMismatch \/ (v /= stateVersion[k]))
     /\ UNCHANGED <<activeVersion, upgradeWaiting, stateVersion, pinnedVersion,
                    pendingOutbox, outboxCreated, outboxFlushed>>

\* Complete an actor turn on key `k`: commits state + produces pendingOutbox (if not yet created), exits read gate
FinishTurn(k) ==
  /\ inFlightTurn[k] /= None
  /\ inFlightTurn' = [inFlightTurn EXCEPT ![k] = None]
  /\ IF ~outboxCreated[k] THEN
       /\ pendingOutbox' = [pendingOutbox EXCEPT ![k] = TRUE]
       /\ outboxCreated' = [outboxCreated EXCEPT ![k] = TRUE]
     ELSE
       /\ UNCHANGED <<pendingOutbox, outboxCreated>>
  /\ UNCHANGED <<activeVersion, upgradeWaiting, stateVersion, pinnedVersion, outboxFlushed, schemaMismatch>>

\* Flush pending outbox for key `k` (can run before or after MigrateInPlace — outbox MUST survive migration!)
FlushOutbox(k) ==
  /\ ~upgradeWaiting
  /\ inFlightTurn[k] = None
  /\ pendingOutbox[k]
  /\ pendingOutbox' = [pendingOutbox EXCEPT ![k] = FALSE]
  /\ outboxFlushed' = [outboxFlushed EXCEPT ![k] = TRUE]
  /\ UNCHANGED <<activeVersion, upgradeWaiting, inFlightTurn, stateVersion, pinnedVersion, outboxCreated, schemaMismatch>>

\* Step 1 of UpgradeBundleAsync: acquire exclusive upgrade gate (blocks new turns while active turns finish)
BeginUpgrade ==
  /\ ~upgradeWaiting
  /\ activeVersion < 3
  /\ upgradeWaiting' = TRUE
  /\ UNCHANGED <<activeVersion, inFlightTurn, stateVersion, pinnedVersion,
                 pendingOutbox, outboxCreated, outboxFlushed, schemaMismatch>>

\* Step 2A: Complete upgrade using `MigrateInPlace` once all active turns have drained (`\A k: inFlightTurn[k] = None`).
\* Migrates all unpinned instances to `nextV` while PRESERVING `pendingOutbox`!
\* Pinned instances (from an earlier DrainInFlight) stay pinned at their original version!
CommitMigrateInPlace ==
  /\ upgradeWaiting
  /\ activeVersion < 3
  /\ \A k \in Keys : inFlightTurn[k] = None
  /\ LET nextV == activeVersion + 1 IN
     /\ activeVersion' = nextV
     /\ stateVersion' = [k \in Keys |-> IF pinnedVersion[k] = None THEN nextV ELSE stateVersion[k]]
     /\ upgradeWaiting' = FALSE
     \* Notice pendingOutbox is UNCHANGED (preserved across migration!)
     /\ UNCHANGED <<inFlightTurn, pinnedVersion, pendingOutbox, outboxCreated, outboxFlushed, schemaMismatch>>

\* Step 2B: Complete upgrade using `DrainInFlight` once all active turns have drained.
\* Uses `TryAdd` semantics: only pins instances not already pinned (preserves v1 pin during v2 -> v3)!
CommitDrainInFlight ==
  /\ upgradeWaiting
  /\ activeVersion < 3
  /\ \A k \in Keys : inFlightTurn[k] = None
  /\ LET nextV == activeVersion + 1 IN
     /\ activeVersion' = nextV
     /\ pinnedVersion' = [k \in Keys |->
          IF pinnedVersion[k] = None /\ pendingOutbox[k]
          THEN activeVersion
          ELSE pinnedVersion[k]]
     /\ stateVersion' = [k \in Keys |->
          IF pinnedVersion[k] = None /\ ~pendingOutbox[k]
          THEN nextV
          ELSE stateVersion[k]]
     /\ upgradeWaiting' = FALSE
     /\ UNCHANGED <<inFlightTurn, pendingOutbox, outboxCreated, outboxFlushed, schemaMismatch>>

\* Once a DrainInFlight-pinned instance has flushed its pending outbox, migrate & unpin it to `activeVersion`!
CompleteDrainedPin(k) ==
  /\ ~upgradeWaiting
  /\ inFlightTurn[k] = None
  /\ pinnedVersion[k] /= None
  /\ ~pendingOutbox[k]
  /\ pinnedVersion' = [pinnedVersion EXCEPT ![k] = None]
  /\ stateVersion' = [stateVersion EXCEPT ![k] = activeVersion]
  /\ UNCHANGED <<activeVersion, upgradeWaiting, inFlightTurn, pendingOutbox, outboxCreated, outboxFlushed, schemaMismatch>>

Next ==
  \/ BeginUpgrade
  \/ CommitMigrateInPlace
  \/ CommitDrainInFlight
  \/ \E k \in Keys : StartTurn(k)
  \/ \E k \in Keys : FinishTurn(k)
  \/ \E k \in Keys : FlushOutbox(k)
  \/ \E k \in Keys : CompleteDrainedPin(k)

Fairness ==
  /\ WF_vars(CommitMigrateInPlace \/ CommitDrainInFlight)
  /\ \A k \in Keys :
       /\ WF_vars(FinishTurn(k))
       /\ SF_vars(FlushOutbox(k))
       /\ SF_vars(CompleteDrainedPin(k))

Spec == Init /\ [][Next]_vars /\ Fairness

\* ==================== SAFETY INVARIANTS ====================

TypeOK ==
  /\ activeVersion \in Versions
  /\ upgradeWaiting \in BOOLEAN
  /\ \A k \in Keys : stateVersion[k] \in Versions
  /\ \A k \in Keys : pinnedVersion[k] \in Versions \cup {None}
  /\ \A k \in Keys : inFlightTurn[k] \in Versions \cup {None}

\* CRITICAL: No actor turn EVER executes with a handler version mismatched to its persisted state schema!
NoSchemaVersionMismatch ==
  ~schemaMismatch

\* Pinned version ALWAYS matches the instance's actual persisted schema version (TryAdd invariant!)
PinMatchesStateSchema ==
  \A k \in Keys : pinnedVersion[k] /= None => pinnedVersion[k] = stateVersion[k]

\* Unpinned instances ALWAYS match the active bundle version
UnpinnedMatchesActiveVersion ==
  \A k \in Keys : pinnedVersion[k] = None => stateVersion[k] = activeVersion

\* Pending outboxes are NEVER dropped by any upgrade (MigrateInPlace or DrainInFlight)
NoPendingOutboxDropped ==
  \A k \in Keys : outboxCreated[k] => (pendingOutbox[k] \/ outboxFlushed[k])

\* ==================== TEMPORAL LIVENESS ====================

\* Upgrade gate never wedges forever; every created outbox eventually flushes and every pin drains to activeVersion
UpgradeGateNeverStuck ==
  [](upgradeWaiting => <>(~upgradeWaiting))

EventualDrainAndUnpin ==
  \A k \in Keys : [](pinnedVersion[k] /= None => <>(pinnedVersion[k] = None /\ stateVersion[k] = activeVersion))

EventualOutboxFlush ==
  \A k \in Keys : [](pendingOutbox[k] => <>(outboxFlushed[k]))

====
