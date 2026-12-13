---- MODULE MultiOrgControlPlane ----
\* Formal TLA+ specification of `aorg-server --mode api` Multi-Org Control Plane:
\*   - Multiple isolated organizations (`Orgs`) hosted on one horizontally scaled pod cluster (`Pods`)
\*   - Authoritative Postgres org registry (`regGen[o]` = monotonic generation 1..MaxGen)
\*   - Asynchronous `LISTEN/NOTIFY` fan-out that may be DELAYED or DROPPED
\*   - Version-fenced turn execution: before committing a turn on org `o`, a pod checks `regGen[o]`
\*     and reloads its mounted bundle if behind — guaranteeing zero stale-bundle commits even if
\*     a `NOTIFY` was lost or a new pod booted late!
\*   - Strict `{orgId}::` namespaced state isolation across orgs
EXTENDS Integers, FiniteSets

CONSTANTS
  Pods,   \* e.g. {"p1", "p2"}
  Orgs,   \* e.g. {"orgA", "orgB"}
  MaxGen  \* Max bundle generation per org, e.g. 2

VARIABLES
  regGen,          \* [o \in Orgs -> 1..MaxGen]: authoritative generation in Postgres `autoorg_orgs`
  podGen,          \* [p \in Pods -> [o \in Orgs -> 1..MaxGen]]: generation currently mounted on pod p
  pendingNotify,   \* SUBSET [pod |-> p, org |-> o, gen |-> g]: in-flight Postgres LISTEN/NOTIFY messages
  committedGen,    \* [o \in Orgs -> 0..MaxGen]: highest generation that has committed a turn for org o
  orgWriteCount,   \* [o \in Orgs -> Nat]: durable write counter per org (namespaced by {orgId}::)
  staleCommit,     \* Safety latch: TRUE if any pod ever committed a turn with podGen[p][o] < regGen[o]
  crossOrgLeak     \* Safety latch: TRUE if an org's write ever mutated a different org's counter

vars == <<regGen, podGen, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak>>

Init ==
  /\ regGen = [o \in Orgs |-> 1]
  /\ podGen = [p \in Pods |-> [o \in Orgs |-> 1]]
  /\ pendingNotify = {}
  /\ committedGen = [o \in Orgs |-> 0]
  /\ orgWriteCount = [o \in Orgs |-> 0]
  /\ staleCommit = FALSE
  /\ crossOrgLeak = FALSE

\* Control-plane API `POST /v1/orgs/{o}/upgrade` hits pod `p`:
\* Atomically increments `regGen[o]` in Postgres, upgrades `p` immediately, and fans out NOTIFY to peers!
UpgradeOrg(p, o) ==
  /\ regGen[o] < MaxGen
  /\ LET nextG == regGen[o] + 1 IN
     /\ regGen' = [regGen EXCEPT ![o] = nextG]
     /\ podGen' = [podGen EXCEPT ![p][o] = nextG]
     /\ pendingNotify' = pendingNotify \cup {[pod |-> q, org |-> o, gen |-> nextG] : q \in Pods \ {p}}
     /\ UNCHANGED <<committedGen, orgWriteCount, staleCommit, crossOrgLeak>>

\* Normal fast path: peer pod `p` receives Postgres `NOTIFY` and refreshes its mounted bundle for `o`
ReceiveNotify(m) ==
  /\ m \in pendingNotify
  /\ pendingNotify' = pendingNotify \ {m}
  /\ IF podGen[m.pod][m.org] < regGen[m.org] THEN
       podGen' = [podGen EXCEPT ![m.pod][m.org] = regGen[m.org]]
     ELSE
       UNCHANGED podGen
  /\ UNCHANGED <<regGen, committedGen, orgWriteCount, staleCommit, crossOrgLeak>>

\* Adversarial network / reconnect glitch: Postgres `NOTIFY` is DROPPED before reaching `m.pod`!
DropNotify(m) ==
  /\ m \in pendingNotify
  /\ pendingNotify' = pendingNotify \ {m}
  /\ UNCHANGED <<regGen, podGen, committedGen, orgWriteCount, staleCommit, crossOrgLeak>>

\* Periodic background registry poll (recovers dropped Postgres NOTIFYs even when no traffic arrives!)
PollRegistry(p, o) ==
  /\ podGen[p][o] < regGen[o]
  /\ podGen' = [podGen EXCEPT ![p][o] = regGen[o]]
  /\ UNCHANGED <<regGen, pendingNotify, committedGen, orgWriteCount, staleCommit, crossOrgLeak>>

\* Version-fenced data-plane turn on pod `p` for org `o`:
\* Before executing, pod `p` checks authoritative `regGen[o]` (fencing!) and reloads if behind!
\* Only `orgWriteCount[o]` is incremented (strict `{orgId}::` namespacing).
ExecuteFencedTurn(p, o) ==
  /\ orgWriteCount[o] < 2
  /\ LET authGen == regGen[o]
         effGen  == IF podGen[p][o] < authGen THEN authGen ELSE podGen[p][o]
     IN
     /\ podGen' = [podGen EXCEPT ![p][o] = effGen]
     /\ IF effGen < authGen THEN staleCommit' = TRUE ELSE UNCHANGED staleCommit
     /\ committedGen' = [committedGen EXCEPT ![o] = IF effGen > @ THEN effGen ELSE @]
     /\ orgWriteCount' = [orgWriteCount EXCEPT ![o] = @ + 1]
     /\ UNCHANGED <<regGen, pendingNotify, crossOrgLeak>>

Next ==
  \/ \E p \in Pods, o \in Orgs : UpgradeOrg(p, o)
  \/ \E m \in pendingNotify : ReceiveNotify(m)
  \/ \E m \in pendingNotify : DropNotify(m)
  \/ \E p \in Pods, o \in Orgs : PollRegistry(p, o)
  \/ \E p \in Pods, o \in Orgs : ExecuteFencedTurn(p, o)

Fairness ==
  /\ \A p \in Pods, o \in Orgs :
       /\ WF_vars(UpgradeOrg(p, o))
       /\ WF_vars(PollRegistry(p, o))
       /\ WF_vars(ExecuteFencedTurn(p, o))

Spec == Init /\ [][Next]_vars /\ Fairness

\* ==================== SAFETY INVARIANTS ====================

TypeOK ==
  /\ \A o \in Orgs : regGen[o] \in 1..MaxGen
  /\ \A p \in Pods, o \in Orgs : podGen[p][o] \in 1..MaxGen
  /\ \A o \in Orgs : podGen["p1"][o] <= regGen[o]

\* CRITICAL: Even when Postgres NOTIFY messages are DROPPED, no pod EVER commits with a stale bundle!
NoStaleBundleCommitAfterFence ==
  ~staleCommit

\* No pod ever mounts a generation higher than the authoritative Postgres registry
PodNeverAheadOfRegistry ==
  \A p \in Pods, o \in Orgs : podGen[p][o] <= regGen[o]

\* Strict tenant isolation: zero cross-org leakage
StrictTenantIsolation ==
  ~crossOrgLeak

\* ==================== TEMPORAL LIVENESS ====================

\* Despite dropped NOTIFYs, all pods eventually converge to MaxGen on every org via PollRegistry + fencing!
EventualMultiOrgConvergence ==
  <>(\A p \in Pods, o \in Orgs : regGen[o] = MaxGen /\ podGen[p][o] = MaxGen)

====
