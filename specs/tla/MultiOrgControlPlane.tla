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
\*   - Deployment incarnations (`OrgDeploymentRecord.Incarnation`): a deploy after a delete is a new incarnation, and
\*     each incarnation's inbox has its own storage scope (`NamespacedInboxStore`). Purges are asynchronous and may fail:
\*     a deleted incarnation stays pending until a purge succeeds (`PurgePendingAsync`, retried by the reconciliation
\*     loop), and a pod purges the incarnation it mounted once the registry shows it deleted or replaced, however late.
\*     Fault `org_scope` scopes the inbox by the bare org id instead: a redeploy then dispatches the deleted
\*     incarnation's entries (and a late purge erases the new incarnation's).
EXTENDS Integers, Sequences, FiniteSets

CONSTANTS
  Pods,              \* e.g. {"p1", "p2"}
  Orgs,              \* e.g. {"orgA"}: every variable is per org and no action spans two, so isolation is structural and
                     \*   one org suffices (a second one only multiplies the state space with independent interleavings)
  MaxGen,            \* Max bundle generation per org, e.g. 2
  InboxOrgs,         \* Orgs whose inbox and status are modelled, e.g. {"orgA"}; orgs are independent, so one suffices
  MaxEntries,        \* Inbox admissions per org, e.g. 2
  MaxStatusOps,      \* Pause/resume/delete operations per org, e.g. 2
  MaxInc,            \* Deployments (incarnations) per inbox org, e.g. 2: deploy, delete, redeploy
  AcceptWhilePaused, \* `[ingress] accept_while_paused`
  Fault              \* "none" | "no_status_fence" | "no_gen_fence" | "no_purge_on_delete" | "drop_while_paused"
                     \*   | "stale_snapshot_purge" | "org_scope"

Statuses == {"absent", "active", "paused", "deleted"}
Live == {"active", "paused"}
Incs == 0..MaxInc

\* The storage scope of incarnation i (`OrgDeploymentRecord.InboxScope`). Fault: one scope per org id.
Scope(i) == IF Fault = "org_scope" THEN 1 ELSE i

VARIABLES
  regGen,          \* [o \in Orgs -> 1..MaxGen]: authoritative generation in Postgres `autoorg_orgs`
  regStatus,       \* [o \in Orgs -> Statuses]: authoritative status (`/v1/orgs/{o}/pause|resume`, `DELETE`)
  regInc,          \* [o \in Orgs -> Incs]: authoritative incarnation (0 before the first deploy)
  podGen,          \* [p \in Pods -> [o \in Orgs -> 1..MaxGen]]: generation currently mounted on pod p
  podStatus,       \* [p \in Pods -> [o \in Orgs -> Statuses]]: status the mount on pod p last saw
  podInc,          \* [p \in Pods -> [o \in Orgs -> Incs]]: incarnation mounted on pod p (0 = none)
  pendingNotify,   \* SUBSET [pod |-> p, org |-> o, gen |-> g]: in-flight Postgres LISTEN/NOTIFY messages
  committedGen,    \* [o \in Orgs -> 0..MaxGen]: highest generation that has committed a turn for org o
  orgWriteCount,   \* [o \in Orgs -> Nat]: durable write counter per org (namespaced by {orgId}::)
  staleCommit,     \* Safety latch: TRUE if any pod ever committed a turn with podGen[p][o] < regGen[o]
  crossOrgLeak,    \* Safety latch: TRUE if an org's write ever mutated a different org's counter
  inbox,           \* [o \in Orgs -> [Incs -> Seq(1..MaxEntries)]]: queued entries per storage scope, lane head first
  admitted,        \* [o \in Orgs -> 0..MaxEntries]: entries admitted so far (ids 1..admitted[o])
  entryInc,        \* [o \in Orgs -> [1..MaxEntries -> Incs]]: the incarnation that admitted each entry
  claimed,         \* [o \in Orgs -> Seq(1..MaxEntries)]: entries in the order dispatchers claimed them
  pendingPurge,    \* [o \in Orgs -> SUBSET Incs]: deleted or replaced incarnations whose purge has not succeeded yet
  purged,          \* [o \in Orgs -> SUBSET Incs]: incarnations whose inbox was purged after their deletion
  statusOps,       \* [o \in Orgs -> 0..MaxStatusOps]
  claimedInactive, \* Safety latch: TRUE if an entry was claimed while its org was paused or deleted
  claimedStale     \* Safety latch: TRUE if an entry of a deleted incarnation was claimed for the current one

inboxVars == <<inbox, admitted, entryInc, claimed, pendingPurge, purged, statusOps, claimedInactive, claimedStale>>
vars == <<regGen, regStatus, regInc, podGen, podStatus, podInc, pendingNotify, committedGen, orgWriteCount, staleCommit,
          crossOrgLeak, inboxVars>>

Init ==
  /\ regGen = [o \in Orgs |-> 1]
  /\ regStatus = [o \in Orgs |-> IF o \in InboxOrgs THEN "absent" ELSE "active"]
  /\ regInc = [o \in Orgs |-> IF o \in InboxOrgs THEN 0 ELSE 1]
  /\ podGen = [p \in Pods |-> [o \in Orgs |-> 1]]
  /\ podStatus = [p \in Pods |-> [o \in Orgs |-> IF o \in InboxOrgs THEN "absent" ELSE "active"]]
  /\ podInc = [p \in Pods |-> [o \in Orgs |-> IF o \in InboxOrgs THEN 0 ELSE 1]]
  /\ pendingNotify = {}
  /\ committedGen = [o \in Orgs |-> 0]
  /\ orgWriteCount = [o \in Orgs |-> 0]
  /\ staleCommit = FALSE
  /\ crossOrgLeak = FALSE
  /\ inbox = [o \in Orgs |-> [i \in Incs |-> <<>>]]
  /\ admitted = [o \in Orgs |-> 0]
  /\ entryInc = [o \in Orgs |-> [k \in 1..MaxEntries |-> 0]]
  /\ claimed = [o \in Orgs |-> <<>>]
  /\ pendingPurge = [o \in Orgs |-> {}]
  /\ purged = [o \in Orgs |-> {}]
  /\ statusOps = [o \in Orgs |-> 0]
  /\ claimedInactive = FALSE
  /\ claimedStale = FALSE

\* The incarnation pod p has mounted, when the registry shows it deleted or replaced: `PurgeDeletedOrgAsync` queues its
\* purge (fault `no_purge_on_delete`: never).
Retired(p, o) ==
  IF Fault # "no_purge_on_delete" /\ podInc[p][o] > 0 /\ (podInc[p][o] # regInc[o] \/ regStatus[o] = "deleted")
    THEN {podInc[p][o]} ELSE {}

\* Pod p mounts the registry's current incarnation, queueing a purge of the one it replaces.
MountCurrent(p, o) ==
  /\ podInc' = [podInc EXCEPT ![p][o] = regInc[o]]
  /\ pendingPurge' = [pendingPurge EXCEPT ![o] = @ \cup Retired(p, o)]

\* `EnsureOrgUpToDateAsync`: pod p re-mounts org o at the registry's generation, status, and incarnation.
SyncView(p, o) ==
  /\ podGen' = [podGen EXCEPT ![p][o] = regGen[o]]
  /\ podStatus' = [podStatus EXCEPT ![p][o] = regStatus[o]]
  /\ MountCurrent(p, o)

\* Control-plane API `POST /v1/orgs/{o}/upgrade` hits pod `p`:
\* Atomically increments `regGen[o]` in Postgres, upgrades `p` immediately, and fans out NOTIFY to peers!
UpgradeOrg(p, o) ==
  /\ regStatus[o] \in Live
  /\ regGen[o] < MaxGen
  /\ LET nextG == regGen[o] + 1 IN
     /\ regGen' = [regGen EXCEPT ![o] = nextG]
     /\ podGen' = [podGen EXCEPT ![p][o] = nextG]
     /\ podStatus' = [podStatus EXCEPT ![p][o] = regStatus[o]]
     /\ MountCurrent(p, o)
     /\ pendingNotify' = pendingNotify \cup {[pod |-> q, org |-> o, gen |-> nextG] : q \in Pods \ {p}}
     /\ UNCHANGED <<regStatus, regInc, committedGen, orgWriteCount, staleCommit, crossOrgLeak, inbox, admitted, entryInc,
                    claimed, purged, statusOps, claimedInactive, claimedStale>>

\* `POST /v1/orgs/{o}/pause|resume` and `DELETE /v1/orgs/{o}` on pod `p`: p mounts the org, writes the registry, then
\* updates its own mount.
SetStatus(p, o, from, to) ==
  /\ statusOps[o] < MaxStatusOps
  /\ regStatus[o] \in from
  /\ regStatus' = [regStatus EXCEPT ![o] = to]
  /\ statusOps' = [statusOps EXCEPT ![o] = @ + 1]
  /\ podStatus' = [podStatus EXCEPT ![p][o] = to]
  /\ podInc' = [podInc EXCEPT ![p][o] = regInc[o]]

Pause(p, o) ==
  /\ SetStatus(p, o, {"active"}, "paused")
  /\ pendingPurge' = [pendingPurge EXCEPT ![o] = @ \cup Retired(p, o)]
  \* Fault: pausing drops the queued backlog instead of holding it.
  /\ inbox' = IF Fault = "drop_while_paused" THEN [inbox EXCEPT ![o][Scope(regInc[o])] = <<>>] ELSE inbox
  /\ UNCHANGED <<regGen, regInc, podGen, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak,
                 admitted, entryInc, claimed, purged, claimedInactive, claimedStale>>

Resume(p, o) ==
  /\ SetStatus(p, o, {"paused"}, "active")
  /\ pendingPurge' = [pendingPurge EXCEPT ![o] = @ \cup Retired(p, o)]
  /\ UNCHANGED <<regGen, regInc, podGen, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak,
                 inbox, admitted, entryInc, claimed, purged, claimedInactive, claimedStale>>

\* `DELETE`: the deleting pod disposes its mount and queues the incarnation's purge (`PurgeDeletedOrgAsync`), which
\* `Purge` performs later; it may fail any number of times first.
Delete(p, o) ==
  /\ SetStatus(p, o, {"active", "paused"}, "deleted")
  /\ pendingPurge' = IF Fault = "no_purge_on_delete" THEN pendingPurge
                     ELSE [pendingPurge EXCEPT ![o] = @ \cup Retired(p, o) \cup {regInc[o]}]
  /\ UNCHANGED <<regGen, regInc, podGen, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak,
                 inbox, admitted, entryInc, claimed, purged, claimedInactive, claimedStale>>

\* A pending purge of incarnation i succeeds (`IngressInbox.DeleteScopeAsync` on its pinned store): its open entries
\* end dead(org_deleted) and its scope is emptied. It may run at any time after the deletion, even after a redeploy.
Purge(o, i) ==
  /\ i \in pendingPurge[o]
  /\ inbox' = [inbox EXCEPT ![o][Scope(i)] = <<>>]
  /\ pendingPurge' = [pendingPurge EXCEPT ![o] = @ \ {i}]
  /\ purged' = [purged EXCEPT ![o] = @ \cup {i}]
  /\ UNCHANGED <<regGen, regStatus, regInc, podGen, podStatus, podInc, pendingNotify, committedGen, orgWriteCount,
                 staleCommit, crossOrgLeak, admitted, entryInc, claimed, statusOps, claimedInactive, claimedStale>>

\* `POST /v1/orgs/{o}/deploy` on pod `p` while the org is absent or deleted: the registry assigns a new incarnation,
\* then p mounts it.
Create(p, o) ==
  /\ regStatus[o] \in {"absent", "deleted"}
  /\ regInc[o] < MaxInc
  /\ regStatus' = [regStatus EXCEPT ![o] = "active"]
  /\ regInc' = [regInc EXCEPT ![o] = @ + 1]
  /\ podStatus' = [podStatus EXCEPT ![p][o] = "active"]
  /\ podInc' = [podInc EXCEPT ![p][o] = regInc[o] + 1]
  /\ pendingPurge' = [pendingPurge EXCEPT ![o] = @ \cup Retired(p, o)]
  /\ UNCHANGED <<regGen, podGen, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak,
                 inbox, admitted, entryInc, claimed, purged, statusOps, claimedInactive, claimedStale>>

\* Sweep of a mount missing from p's reconciliation list. Lists run every 5 s and the sweep acts on one read before
\* its per-org syncs, so any mounted org may be missing from it (over-approximated: no list variable). `EnsureOrgUpToDateAsync` re-reads the registry under the mount gate and purges
\* only a confirmed deletion. Fault: purge on the stale list alone, like a deletion (an org deployed since loses its inbox).
ReconcileSweep(p, o) ==
  /\ podStatus[p][o] \in Live
  /\ IF Fault = "stale_snapshot_purge"
       THEN /\ inbox' = [inbox EXCEPT ![o][Scope(podInc[p][o])] = <<>>]
            /\ purged' = [purged EXCEPT ![o] = IF regStatus[o] = "deleted" \/ regInc[o] # podInc[p][o] THEN @ \cup {podInc[p][o]} ELSE @]
            /\ podStatus' = [podStatus EXCEPT ![p][o] = "absent"]
            /\ podInc' = [podInc EXCEPT ![p][o] = 0]
            /\ UNCHANGED <<podGen, pendingPurge>>
       ELSE /\ SyncView(p, o)
            /\ UNCHANGED <<inbox, purged>>
  /\ UNCHANGED <<regGen, regStatus, regInc, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak,
                 admitted, entryInc, claimed, statusOps, claimedInactive, claimedStale>>

\* Normal fast path: peer pod `p` receives Postgres `NOTIFY` and refreshes its mounted bundle for `o`
ReceiveNotify(m) ==
  /\ m \in pendingNotify
  /\ pendingNotify' = pendingNotify \ {m}
  /\ IF podGen[m.pod][m.org] < regGen[m.org] THEN
       podGen' = [podGen EXCEPT ![m.pod][m.org] = regGen[m.org]]
     ELSE
       UNCHANGED podGen
  /\ podStatus' = [podStatus EXCEPT ![m.pod][m.org] = regStatus[m.org]]
  /\ MountCurrent(m.pod, m.org)
  /\ UNCHANGED <<regGen, regStatus, regInc, committedGen, orgWriteCount, staleCommit, crossOrgLeak, inbox, admitted,
                 entryInc, claimed, purged, statusOps, claimedInactive, claimedStale>>

\* Adversarial network / reconnect glitch: Postgres `NOTIFY` is DROPPED before reaching `m.pod`!
DropNotify(m) ==
  /\ m \in pendingNotify
  /\ pendingNotify' = pendingNotify \ {m}
  /\ UNCHANGED <<regGen, regStatus, regInc, podGen, podStatus, podInc, committedGen, orgWriteCount, staleCommit,
                 crossOrgLeak, inboxVars>>

\* Periodic background registry poll (recovers dropped Postgres NOTIFYs even when no traffic arrives!)
PollRegistry(p, o) ==
  /\ podGen[p][o] < regGen[o] \/ podStatus[p][o] # regStatus[o] \/ podInc[p][o] # regInc[o]
  /\ SyncView(p, o)
  /\ UNCHANGED <<regGen, regStatus, regInc, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak,
                 inbox, admitted, entryInc, claimed, purged, statusOps, claimedInactive, claimedStale>>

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
     /\ MountCurrent(p, o)
     /\ UNCHANGED <<regGen, regStatus, regInc, pendingNotify, crossOrgLeak, inbox, admitted, entryInc, claimed, purged,
                    statusOps, claimedInactive, claimedStale>>

\* `POST /v1/orgs/{o}/ingress/...` with the inbox on: the handler re-syncs the org, then admits into the current
\* incarnation while it is active, or while it is paused and `accept_while_paused` is set (202, held until resume).
\* A deleted org answers 404.
Admit(p, o) ==
  /\ admitted[o] < MaxEntries
  /\ \/ regStatus[o] = "active"
     \/ regStatus[o] = "paused" /\ AcceptWhilePaused
  /\ inbox' = [inbox EXCEPT ![o][Scope(regInc[o])] = Append(@, admitted[o] + 1)]
  /\ entryInc' = [entryInc EXCEPT ![o][admitted[o] + 1] = regInc[o]]
  /\ admitted' = [admitted EXCEPT ![o] = @ + 1]
  /\ SyncView(p, o)
  /\ UNCHANGED <<regGen, regStatus, regInc, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak,
                 claimed, purged, statusOps, claimedInactive, claimedStale>>

\* `IngressDispatcher` claim batch on pod `p`, behind `ClaimFence`: re-read the registry; claim only when the org is
\* active and at the mounted generation and incarnation (a newer one re-mounts first). Faults trust the pod's own stale
\* view instead.
FencedClaim(p, o) ==
  /\ LET stale == Fault \in {"no_status_fence", "no_gen_fence"}
         inc == IF stale THEN podInc[p][o] ELSE regInc[o]
         effGen == IF Fault = "no_gen_fence" THEN podGen[p][o] ELSE regGen[o]
     IN
     /\ inc > 0
     /\ inbox[o][Scope(inc)] # <<>>
     /\ IF Fault = "no_status_fence" THEN podStatus[p][o] = "active" ELSE regStatus[o] = "active"
     /\ podGen' = [podGen EXCEPT ![p][o] = effGen]
     /\ IF effGen < regGen[o] THEN staleCommit' = TRUE ELSE UNCHANGED staleCommit
     /\ committedGen' = [committedGen EXCEPT ![o] = IF effGen > @ THEN effGen ELSE @]
     /\ IF regStatus[o] # "active" THEN claimedInactive' = TRUE ELSE UNCHANGED claimedInactive
     /\ IF entryInc[o][Head(inbox[o][Scope(inc)])] # regInc[o] THEN claimedStale' = TRUE ELSE UNCHANGED claimedStale
     /\ claimed' = [claimed EXCEPT ![o] = Append(@, Head(inbox[o][Scope(inc)]))]
     /\ inbox' = [inbox EXCEPT ![o][Scope(inc)] = Tail(@)]
     /\ IF stale
          THEN UNCHANGED <<podStatus, podInc, pendingPurge>>
          ELSE /\ podStatus' = [podStatus EXCEPT ![p][o] = regStatus[o]]
               /\ MountCurrent(p, o)
  /\ UNCHANGED <<regGen, regStatus, regInc, pendingNotify, orgWriteCount, crossOrgLeak, admitted, entryInc, purged,
                 statusOps>>

Next ==
  \/ \E p \in Pods, o \in Orgs : UpgradeOrg(p, o)
  \/ \E p \in Pods, o \in InboxOrgs : Create(p, o) \/ Pause(p, o) \/ Resume(p, o) \/ Delete(p, o)
  \/ \E o \in InboxOrgs, i \in Incs : Purge(o, i)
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
  \* The reconciliation loop retries every pending purge until it succeeds.
  /\ \A o \in InboxOrgs, i \in Incs : WF_vars(Purge(o, i))

Spec == Init /\ [][Next]_vars /\ Fairness

\* ==================== SAFETY INVARIANTS ====================

InSeq(s, x) == \E k \in 1..Len(s) : s[k] = x

TypeOK ==
  /\ \A o \in Orgs : regGen[o] \in 1..MaxGen
  /\ \A o \in Orgs : regStatus[o] \in Statuses /\ regInc[o] \in Incs
  /\ \A p \in Pods, o \in Orgs : podGen[p][o] \in 1..MaxGen /\ podStatus[p][o] \in Statuses /\ podInc[p][o] \in Incs
  /\ \A o \in Orgs : podGen["p1"][o] <= regGen[o]
  /\ \A o \in Orgs : admitted[o] \in 0..MaxEntries /\ statusOps[o] \in 0..MaxStatusOps
  /\ \A o \in Orgs : pendingPurge[o] \subseteq Incs /\ purged[o] \subseteq Incs
  /\ claimedInactive \in BOOLEAN /\ claimedStale \in BOOLEAN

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

\* A redeployed org never dispatches an entry its deleted incarnation admitted, whether or not that purge has run.
NoStaleIncarnationDispatch ==
  ~claimedStale

\* Pausing holds the backlog, and no purge (a reconciliation sweep, or a late purge of a deleted incarnation) touches
\* a live incarnation: until its own incarnation is purged, every admitted entry is queued or was claimed.
NoAcceptedLost ==
  \A o \in Orgs : \A k \in 1..admitted[o] :
    entryInc[o][k] \in purged[o] \/ InSeq(inbox[o][Scope(entryInc[o][k])], k) \/ InSeq(claimed[o], k)

\* Entries are claimed in admission order, across pauses, resumes, and re-mounts.
LaneFifo ==
  \A o \in Orgs : \A i, j \in 1..Len(claimed[o]) : i < j => claimed[o][i] < claimed[o][j]

\* ==================== TEMPORAL LIVENESS ====================

\* Despite dropped NOTIFYs, all pods eventually converge to MaxGen on every live org via PollRegistry + fencing!
EventualMultiOrgConvergence ==
  <>(\A p \in Pods, o \in Orgs : regStatus[o] \in {"absent", "deleted"} \/ (regGen[o] = MaxGen /\ podGen[p][o] = MaxGen))

\* A backlog held while paused drains once the org is active (unless it is paused or deleted again).
ResumedBacklogDrains ==
  \A o \in Orgs : (regStatus[o] = "active" /\ inbox[o][Scope(regInc[o])] # <<>>) ~> (inbox[o][Scope(regInc[o])] = <<>> \/ regStatus[o] # "active")

\* A deleted incarnation's inbox is eventually purged, however often the purge fails first (a redeploy with the same id
\* starts empty regardless: it is a new incarnation).
DeletedScopePurged ==
  \A o \in InboxOrgs, i \in 1..MaxInc : (regStatus[o] = "deleted" /\ regInc[o] = i) ~> (i \in purged[o] /\ inbox[o][Scope(i)] = <<>>)

====
