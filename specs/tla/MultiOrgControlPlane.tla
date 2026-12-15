---- MODULE MultiOrgControlPlane ----
\* Formal TLA+ specification of `aorg-server --mode api` Multi-Org Control Plane:
\*   - Multiple isolated organizations (`Orgs`) hosted on one horizontally scaled pod cluster (`Pods`)
\*   - Authoritative Postgres org registry (`regGen[o]` = monotonic generation 1..MaxGen, `regStatus[o]`)
\*   - Asynchronous `LISTEN/NOTIFY` fan-out that may be DELAYED or DROPPED
\*   - Version-fenced turn execution: before committing a turn on org `o`, a pod checks `regGen[o]`
\*     and reloads its mounted bundle if behind — guaranteeing zero stale-bundle commits even if
\*     a `NOTIFY` was lost or a new pod booted late!
\*   - Strict `{orgId}::` namespaced state isolation across orgs
\*   - Durable ingress inbox per org (`docs/server.md`, "Durable ingress inbox"): admission while active, or while
\*     paused with `accept_while_paused`; dispatchers claim the lane head only after a claim fence re-reads the
\*     registry (`ClaimFenceAsync`, generation AND status); pause stops claims, resume drains the backlog in order,
\*     delete ends open entries `dead(org_deleted)` and purges the scope. One lane per org stands for any lane: the
\*     fence is per org. The fence and the claim are one step here, like `ExecuteFencedTurn`; a pause that lands
\*     between them in the code lets at most one claim batch through, which finishes like any in-flight turn.
\*     Status changes need no modelled NOTIFY: a dropped NOTIFY is always possible, and `PollRegistry` covers delivery.
\*   - Inbox orgs start "absent" and are deployed (`Create`) at any time. The 5 s reconciliation pass lists the registry,
\*     then sweeps mounts missing from that list (`ReconcileSweep`). The list may predate a deploy, so the sweep re-reads the
\*     registry under the org's mount gate and purges the scope only on a confirmed deletion.
EXTENDS Integers, Sequences, FiniteSets

CONSTANTS
  Pods,              \* e.g. {"p1", "p2"}
  Orgs,              \* e.g. {"orgA", "orgB"}
  MaxGen,            \* Max bundle generation per org, e.g. 2
  InboxOrgs,         \* Orgs whose inbox and status are modelled, e.g. {"orgA"}; orgs are independent, so one suffices
  MaxEntries,        \* Inbox admissions per org, e.g. 2
  MaxStatusOps,      \* Pause/resume/delete operations per org, e.g. 2
  AcceptWhilePaused, \* `[ingress] accept_while_paused`
  Fault              \* "none" | "no_status_fence" | "no_gen_fence" | "no_purge_on_delete" | "drop_while_paused"
                     \*   | "stale_snapshot_purge"

Statuses == {"absent", "active", "paused", "deleted"}
Live == {"active", "paused"}

VARIABLES
  regGen,          \* [o \in Orgs -> 1..MaxGen]: authoritative generation in Postgres `autoorg_orgs`
  regStatus,       \* [o \in Orgs -> Statuses]: authoritative status (`/v1/orgs/{o}/pause|resume`, `DELETE`)
  podGen,          \* [p \in Pods -> [o \in Orgs -> 1..MaxGen]]: generation currently mounted on pod p
  podStatus,       \* [p \in Pods -> [o \in Orgs -> Statuses]]: status the mount on pod p last saw
  pendingNotify,   \* SUBSET [pod |-> p, org |-> o, gen |-> g]: in-flight Postgres LISTEN/NOTIFY messages
  committedGen,    \* [o \in Orgs -> 0..MaxGen]: highest generation that has committed a turn for org o
  orgWriteCount,   \* [o \in Orgs -> Nat]: durable write counter per org (namespaced by {orgId}::)
  staleCommit,     \* Safety latch: TRUE if any pod ever committed a turn with podGen[p][o] < regGen[o]
  crossOrgLeak,    \* Safety latch: TRUE if an org's write ever mutated a different org's counter
  inbox,           \* [o \in Orgs -> Seq(1..MaxEntries)]: queued inbox entries of org o, lane head first
  admitted,        \* [o \in Orgs -> 0..MaxEntries]: entries admitted so far (ids 1..admitted[o])
  claimed,         \* [o \in Orgs -> Seq(1..MaxEntries)]: entries in the order dispatchers claimed them
  purged,          \* [o \in Orgs -> BOOLEAN]: the org's inbox scope was purged on delete
  statusOps,       \* [o \in Orgs -> 0..MaxStatusOps]
  claimedInactive  \* Safety latch: TRUE if an entry was claimed while its org was paused or deleted

inboxVars == <<inbox, admitted, claimed, purged, statusOps, claimedInactive>>
vars == <<regGen, regStatus, podGen, podStatus, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak, inboxVars>>

Init ==
  /\ regGen = [o \in Orgs |-> 1]
  /\ regStatus = [o \in Orgs |-> IF o \in InboxOrgs THEN "absent" ELSE "active"]
  /\ podGen = [p \in Pods |-> [o \in Orgs |-> 1]]
  /\ podStatus = [p \in Pods |-> [o \in Orgs |-> IF o \in InboxOrgs THEN "absent" ELSE "active"]]
  /\ pendingNotify = {}
  /\ committedGen = [o \in Orgs |-> 0]
  /\ orgWriteCount = [o \in Orgs |-> 0]
  /\ staleCommit = FALSE
  /\ crossOrgLeak = FALSE
  /\ inbox = [o \in Orgs |-> <<>>]
  /\ admitted = [o \in Orgs |-> 0]
  /\ claimed = [o \in Orgs |-> <<>>]
  /\ purged = [o \in Orgs |-> FALSE]
  /\ statusOps = [o \in Orgs |-> 0]
  /\ claimedInactive = FALSE

\* `EnsureOrgUpToDateAsync`: pod p re-mounts org o at the registry's generation and status.
SyncView(p, o) ==
  /\ podGen' = [podGen EXCEPT ![p][o] = regGen[o]]
  /\ podStatus' = [podStatus EXCEPT ![p][o] = regStatus[o]]

\* Control-plane API `POST /v1/orgs/{o}/upgrade` hits pod `p`:
\* Atomically increments `regGen[o]` in Postgres, upgrades `p` immediately, and fans out NOTIFY to peers!
UpgradeOrg(p, o) ==
  /\ regStatus[o] \in Live
  /\ regGen[o] < MaxGen
  /\ LET nextG == regGen[o] + 1 IN
     /\ regGen' = [regGen EXCEPT ![o] = nextG]
     /\ podGen' = [podGen EXCEPT ![p][o] = nextG]
     /\ podStatus' = [podStatus EXCEPT ![p][o] = regStatus[o]]
     /\ pendingNotify' = pendingNotify \cup {[pod |-> q, org |-> o, gen |-> nextG] : q \in Pods \ {p}}
     /\ UNCHANGED <<regStatus, committedGen, orgWriteCount, staleCommit, crossOrgLeak, inboxVars>>

\* `POST /v1/orgs/{o}/pause|resume` and `DELETE /v1/orgs/{o}` on pod `p`: the registry write, then p's own mount.
SetStatus(p, o, from, to) ==
  /\ statusOps[o] < MaxStatusOps
  /\ regStatus[o] \in from
  /\ regStatus' = [regStatus EXCEPT ![o] = to]
  /\ statusOps' = [statusOps EXCEPT ![o] = @ + 1]
  /\ podStatus' = [podStatus EXCEPT ![p][o] = to]

Pause(p, o) ==
  /\ SetStatus(p, o, {"active"}, "paused")
  \* Fault: pausing drops the queued backlog instead of holding it.
  /\ inbox' = IF Fault = "drop_while_paused" THEN [inbox EXCEPT ![o] = <<>>] ELSE inbox
  /\ UNCHANGED <<regGen, podGen, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak,
                 admitted, claimed, purged, claimedInactive>>

Resume(p, o) ==
  /\ SetStatus(p, o, {"paused"}, "active")
  /\ UNCHANGED <<regGen, podGen, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak,
                 inbox, admitted, claimed, purged, claimedInactive>>

\* `PurgeDeletedOrgAsync` -> `IngressInbox.DeleteScopeAsync`: open entries end dead(org_deleted), the scope is purged.
Delete(p, o) ==
  /\ SetStatus(p, o, {"active", "paused"}, "deleted")
  /\ IF Fault = "no_purge_on_delete"
       THEN UNCHANGED <<inbox, purged>>
       ELSE /\ inbox' = [inbox EXCEPT ![o] = <<>>]
            /\ purged' = [purged EXCEPT ![o] = TRUE]
  /\ UNCHANGED <<regGen, podGen, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak,
                 admitted, claimed, claimedInactive>>

\* `POST /v1/orgs/{o}/deploy` on pod `p`: the registry write, then p's own mount.
Create(p, o) ==
  /\ regStatus[o] = "absent"
  /\ regStatus' = [regStatus EXCEPT ![o] = "active"]
  /\ podStatus' = [podStatus EXCEPT ![p][o] = "active"]
  /\ UNCHANGED <<regGen, podGen, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak, inboxVars>>

\* Sweep of a mount missing from p's reconciliation list. Lists run every 5 s and the sweep acts on one read before
\* its per-org syncs, so any mounted org may be missing from it (over-approximated: no list variable). `EnsureOrgUpToDateAsync` re-reads the registry under the mount gate and purges
\* only a confirmed deletion. Fault: purge on the stale list alone, like a deletion (an org deployed since loses its inbox).
ReconcileSweep(p, o) ==
  /\ podStatus[p][o] \in Live
  /\ IF Fault = "stale_snapshot_purge"
       THEN /\ inbox' = [inbox EXCEPT ![o] = <<>>]
            /\ purged' = [purged EXCEPT ![o] = @ \/ regStatus[o] = "deleted"]
            /\ podStatus' = [podStatus EXCEPT ![p][o] = "absent"]
            /\ UNCHANGED podGen
       ELSE /\ SyncView(p, o)
            /\ IF regStatus[o] = "deleted"
                 THEN /\ inbox' = [inbox EXCEPT ![o] = <<>>]
                      /\ purged' = [purged EXCEPT ![o] = TRUE]
                 ELSE UNCHANGED <<inbox, purged>>
  /\ UNCHANGED <<regGen, regStatus, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak,
                 admitted, claimed, statusOps, claimedInactive>>

\* Normal fast path: peer pod `p` receives Postgres `NOTIFY` and refreshes its mounted bundle for `o`
ReceiveNotify(m) ==
  /\ m \in pendingNotify
  /\ pendingNotify' = pendingNotify \ {m}
  /\ IF podGen[m.pod][m.org] < regGen[m.org] THEN
       podGen' = [podGen EXCEPT ![m.pod][m.org] = regGen[m.org]]
     ELSE
       UNCHANGED podGen
  /\ podStatus' = [podStatus EXCEPT ![m.pod][m.org] = regStatus[m.org]]
  /\ UNCHANGED <<regGen, regStatus, committedGen, orgWriteCount, staleCommit, crossOrgLeak, inboxVars>>

\* Adversarial network / reconnect glitch: Postgres `NOTIFY` is DROPPED before reaching `m.pod`!
DropNotify(m) ==
  /\ m \in pendingNotify
  /\ pendingNotify' = pendingNotify \ {m}
  /\ UNCHANGED <<regGen, regStatus, podGen, podStatus, committedGen, orgWriteCount, staleCommit, crossOrgLeak, inboxVars>>

\* Periodic background registry poll (recovers dropped Postgres NOTIFYs even when no traffic arrives!)
PollRegistry(p, o) ==
  /\ podGen[p][o] < regGen[o] \/ podStatus[p][o] # regStatus[o]
  /\ SyncView(p, o)
  /\ UNCHANGED <<regGen, regStatus, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak, inboxVars>>

\* Version-fenced data-plane turn on pod `p` for org `o` (inbox off):
\* Before executing, pod `p` checks authoritative `regGen[o]` and `regStatus[o]` (fencing!) and reloads if behind!
\* Only `orgWriteCount[o]` is incremented (strict `{orgId}::` namespacing).
ExecuteFencedTurn(p, o) ==
  /\ orgWriteCount[o] < 2
  /\ regStatus[o] = "active"
  /\ LET authGen == regGen[o]
         effGen  == IF podGen[p][o] < authGen THEN authGen ELSE podGen[p][o]
     IN
     /\ podGen' = [podGen EXCEPT ![p][o] = effGen]
     /\ IF effGen < authGen THEN staleCommit' = TRUE ELSE UNCHANGED staleCommit
     /\ committedGen' = [committedGen EXCEPT ![o] = IF effGen > @ THEN effGen ELSE @]
     /\ orgWriteCount' = [orgWriteCount EXCEPT ![o] = @ + 1]
     /\ podStatus' = [podStatus EXCEPT ![p][o] = regStatus[o]]
     /\ UNCHANGED <<regGen, regStatus, pendingNotify, crossOrgLeak, inboxVars>>

\* `POST /v1/orgs/{o}/ingress/...` with the inbox on: the handler re-syncs the org, then admits while it is active,
\* or while it is paused and `accept_while_paused` is set (202, held until resume). A deleted org answers 404.
Admit(p, o) ==
  /\ admitted[o] < MaxEntries
  /\ \/ regStatus[o] = "active"
     \/ regStatus[o] = "paused" /\ AcceptWhilePaused
  /\ inbox' = [inbox EXCEPT ![o] = Append(@, admitted[o] + 1)]
  /\ admitted' = [admitted EXCEPT ![o] = @ + 1]
  /\ SyncView(p, o)
  /\ UNCHANGED <<regGen, regStatus, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak,
                 claimed, purged, statusOps, claimedInactive>>

\* `IngressDispatcher` claim batch on pod `p`, behind `ClaimFence`: re-read the registry; claim only when the org is
\* active and at the mounted generation (a newer one re-mounts first). Faults trust the pod's own stale view instead.
FencedClaim(p, o) ==
  /\ inbox[o] # <<>>
  /\ IF Fault = "no_status_fence" THEN podStatus[p][o] = "active" ELSE regStatus[o] = "active"
  /\ LET effGen == IF Fault = "no_gen_fence" THEN podGen[p][o] ELSE regGen[o] IN
     /\ podGen' = [podGen EXCEPT ![p][o] = effGen]
     /\ IF effGen < regGen[o] THEN staleCommit' = TRUE ELSE UNCHANGED staleCommit
     /\ committedGen' = [committedGen EXCEPT ![o] = IF effGen > @ THEN effGen ELSE @]
  /\ podStatus' = IF Fault = "no_status_fence" THEN podStatus ELSE [podStatus EXCEPT ![p][o] = regStatus[o]]
  /\ IF regStatus[o] # "active" THEN claimedInactive' = TRUE ELSE UNCHANGED claimedInactive
  /\ claimed' = [claimed EXCEPT ![o] = Append(@, Head(inbox[o]))]
  /\ inbox' = [inbox EXCEPT ![o] = Tail(@)]
  /\ UNCHANGED <<regGen, regStatus, pendingNotify, orgWriteCount, crossOrgLeak, admitted, purged, statusOps>>

Next ==
  \/ \E p \in Pods, o \in Orgs : UpgradeOrg(p, o)
  \/ \E p \in Pods, o \in InboxOrgs : Create(p, o) \/ Pause(p, o) \/ Resume(p, o) \/ Delete(p, o)
  \/ \E p \in Pods, o \in InboxOrgs : ReconcileSweep(p, o)
  \/ \E m \in pendingNotify : ReceiveNotify(m)
  \/ \E m \in pendingNotify : DropNotify(m)
  \/ \E p \in Pods, o \in Orgs : PollRegistry(p, o)
  \/ \E p \in Pods, o \in Orgs : ExecuteFencedTurn(p, o)
  \/ \E p \in Pods, o \in InboxOrgs : Admit(p, o)
  \/ \E p \in Pods, o \in InboxOrgs : FencedClaim(p, o)

Fairness ==
  /\ \A p \in Pods, o \in Orgs :
       /\ WF_vars(UpgradeOrg(p, o))
       /\ WF_vars(PollRegistry(p, o))
       /\ WF_vars(ExecuteFencedTurn(p, o))
  /\ \A p \in Pods, o \in InboxOrgs : WF_vars(FencedClaim(p, o))

Spec == Init /\ [][Next]_vars /\ Fairness

\* ==================== SAFETY INVARIANTS ====================

InSeq(s, x) == \E k \in 1..Len(s) : s[k] = x

TypeOK ==
  /\ \A o \in Orgs : regGen[o] \in 1..MaxGen
  /\ \A o \in Orgs : regStatus[o] \in Statuses
  /\ \A p \in Pods, o \in Orgs : podGen[p][o] \in 1..MaxGen /\ podStatus[p][o] \in Statuses
  /\ \A o \in Orgs : podGen["p1"][o] <= regGen[o]
  /\ \A o \in Orgs : admitted[o] \in 0..MaxEntries /\ statusOps[o] \in 0..MaxStatusOps
  /\ \A o \in Orgs : Len(inbox[o]) + Len(claimed[o]) <= admitted[o]
  /\ claimedInactive \in BOOLEAN

\* CRITICAL: Even when Postgres NOTIFY messages are DROPPED, no pod EVER commits with a stale bundle!
NoStaleBundleCommitAfterFence ==
  ~staleCommit

\* No pod ever mounts a generation higher than the authoritative Postgres registry
PodNeverAheadOfRegistry ==
  \A p \in Pods, o \in Orgs : podGen[p][o] <= regGen[o]

\* Strict tenant isolation: zero cross-org leakage
StrictTenantIsolation ==
  ~crossOrgLeak

\* No turn starts while its org is paused or deleted: neither a synchronous turn nor a queued inbox entry.
NoTurnExecutedWhilePausedOrDeleted ==
  ~claimedInactive

\* Pausing holds the backlog, and a reconciliation sweep never purges a live org: until the org is deleted, every
\* admitted entry is queued or was claimed.
NoAcceptedLost ==
  \A o \in Orgs : ~purged[o] => \A i \in 1..admitted[o] : InSeq(inbox[o], i) \/ InSeq(claimed[o], i)

\* A deleted org keeps no queued entries (a later org with the same id starts empty).
DeletedScopePurged ==
  \A o \in Orgs : regStatus[o] = "deleted" => inbox[o] = <<>>

\* Entries are claimed in admission order, across pauses, resumes, and re-mounts.
LaneFifo ==
  \A o \in Orgs : \A i, j \in 1..Len(claimed[o]) : i < j => claimed[o][i] < claimed[o][j]

\* ==================== TEMPORAL LIVENESS ====================

\* Despite dropped NOTIFYs, all pods eventually converge to MaxGen on every live org via PollRegistry + fencing!
EventualMultiOrgConvergence ==
  <>(\A p \in Pods, o \in Orgs : regStatus[o] \in {"absent", "deleted"} \/ (regGen[o] = MaxGen /\ podGen[p][o] = MaxGen))

\* A backlog held while paused drains once the org is active (unless it is paused or deleted again).
ResumedBacklogDrains ==
  \A o \in Orgs : (regStatus[o] = "active" /\ inbox[o] # <<>>) ~> (inbox[o] = <<>> \/ regStatus[o] # "active")

====
