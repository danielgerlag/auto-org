---- MODULE ClusterOutboxProtocol ----
\* Formal TLA+ specification of auto-org's Horizontal Clustering, Scale-Up/Scale-Down,
\* Distributed Advisory Locking, and SIGKILL-Safe Two-Phase Outbox Recovery protocol
\* (implemented in `OrgClusterRouter`, `PostgresActorStateStore`, `OrgFabricEngine`,
\*  and `AutoOrgLangGraphEngine`).
\*
\* Models:
\*   - Dynamic Kubernetes pod membership: ScaleUp, ScaleDown, SigkillPod, ReplacePod
\*   - Transient Headless DNS ring skew (each pod holds a potentially stale cached peer ring)
\*   - Rendezvous owner routing with retry on stale/dead peer + cross-pod HTTP forwarding
\*   - Session-level PostgreSQL `pg_advisory_lock` (auto-released on pod SIGKILL) + fresh DB reload
\*   - Phase 2A durable commit (`dbState` + `dbProcessed` + `dbOutbox`)
\*   - Phase 2C lock-released remote `emit` delivery with deterministic `emit_*` envelope ID
\*   - Atomic `jsonb_set` outbox clearing ONLY after downstream actor commits
\*   - Autonomous background stale-outbox reaper on surviving pods after SIGKILL
\*   - At-least-once external client retries to any live pod behind a Load Balancer
EXTENDS Integers, FiniteSets

CONSTANTS
  Pods,          \* Finite pool of pod identities, e.g. {"p1", "p2", "p3"}
  InitPods,      \* Initial live pod subset, e.g. {"p1", "p2"}
  Orders,        \* Finite set of order correlation IDs, e.g. {"o1", "o2"}
  MaxClusterOps  \* Finite bound on scale-up / scale-down / SIGKILL events so liveness holds

Actors == {"A", "B"}
None == "NONE"
IdleSlot == [kind |-> "IDLE", order |-> None]

\* Deterministic Rendezvous owner pick over any non-empty peer ring `S \subseteq Pods`:
\* Models consistent hashing (minimal churn: adding/removing a pod only moves keys to/from that pod).
\* For Actor "A" we pick the smallest pod in S; for Actor "B" the largest, forcing cross-pod hops
\* whenever Cardinality(S) >= 2 while preserving single-pod fallback when scaled down to 1 pod.
PickOwner(actor, S) ==
  IF actor = "A" THEN
    CHOOSE p \in S : \A q \in S : p = q \/ (p = "p1") \/ (p = "p2" /\ q = "p3")
  ELSE
    CHOOSE p \in S : \A q \in S : p = q \/ (p = "p3") \/ (p = "p2" /\ q = "p1")

VARIABLES
  livePods,        \* Set of currently Running/Ready pods in Kubernetes
  podRing,         \* [p \in Pods -> SUBSET Pods]: each pod's cached DNS view (may lag livePods!)
  opsRemaining,    \* Remaining budget for ScaleUp / ScaleDown / SigkillPod events

  pgLock,          \* [a \in Actors -> Pods \cup {None}]: Postgres session pg_advisory_lock holder
  dbProcessed,     \* [a \in Actors -> SUBSET Orders]: durably committed processed envelope IDs
  dbAppliedCount,  \* [a \in Actors -> Nat]: durably committed actor state counter (detects lost updates!)
  dbOutbox,        \* SUBSET Orders: Actor A's durable pending_outbox (`emit` to Actor B)
  extCaptureCount, \* [o \in Orders -> Nat]: irreversible external side-effect count on Actor B

  \* Volatile per-pod, per-actor async execution slot (wiped completely on SigkillPod!)
  podSlot,         \* [p \in Pods -> [a \in Actors -> [kind |-> ..., order |-> ...]]]

  \* Volatile in-flight cross-pod HTTP emits (lost if sender/receiver dies; recovered from dbOutbox)
  pendingForwards  \* SUBSET [actor |-> a, order |-> o]

vars == <<livePods, podRing, opsRemaining, pgLock, dbProcessed, dbAppliedCount,
          dbOutbox, extCaptureCount, podSlot, pendingForwards>>

Init ==
  /\ livePods = InitPods
  /\ podRing = [p \in Pods |-> InitPods]
  /\ opsRemaining = MaxClusterOps
  /\ pgLock = [a \in Actors |-> None]
  /\ dbProcessed = [a \in Actors |-> {}]
  /\ dbAppliedCount = [a \in Actors |-> 0]
  /\ dbOutbox = {}
  /\ extCaptureCount = [o \in Orders |-> 0]
  /\ podSlot = [p \in Pods |-> [a \in Actors |-> IdleSlot]]
  /\ pendingForwards = {}

\* ==================== KUBERNETES ELASTICITY & DNS SKEW ====================

\* ScaleUp (or Kubernetes replacing a killed pod): adds pod `p` to livePods;
\* existing pods retain stale podRing until RefreshDns fires!
ScaleUp(p) ==
  /\ opsRemaining > 0
  /\ p \in Pods \ livePods
  /\ livePods' = livePods \cup {p}
  /\ podRing' = [podRing EXCEPT ![p] = livePods \cup {p}]
  /\ opsRemaining' = opsRemaining - 1
  /\ UNCHANGED <<pgLock, dbProcessed, dbAppliedCount, dbOutbox, extCaptureCount, podSlot, pendingForwards>>

\* ScaleDown: gracefully drain & remove an idle pod while keeping >= 1 pod alive;
\* surviving pods may still hold stale podRing including `p` until RefreshDns!
ScaleDown(p) ==
  /\ opsRemaining > 0
  /\ p \in livePods
  /\ Cardinality(livePods) > 1
  /\ podSlot[p]["A"].kind = "IDLE"
  /\ podSlot[p]["B"].kind = "IDLE"
  /\ pgLock["A"] /= p /\ pgLock["B"] /= p
  /\ livePods' = livePods \ {p}
  /\ opsRemaining' = opsRemaining - 1
  /\ UNCHANGED <<podRing, pgLock, dbProcessed, dbAppliedCount, dbOutbox, extCaptureCount, podSlot, pendingForwards>>

\* SigkillPod: ungracefully kill ANY live pod mid-flight (even while holding pg_advisory_lock or mid-emit!).
\* Postgres drops the dead TCP session and releases pg_advisory_lock; volatile podSlot is wiped!
SigkillPod(p) ==
  /\ opsRemaining > 0
  /\ p \in livePods
  /\ Cardinality(livePods) > 1
  /\ livePods' = livePods \ {p}
  /\ pgLock' = [a \in Actors |-> IF pgLock[a] = p THEN None ELSE pgLock[a]]
  /\ podSlot' = [podSlot EXCEPT ![p] = [a \in Actors |-> IdleSlot]]
  /\ opsRemaining' = opsRemaining - 1
  /\ UNCHANGED <<podRing, dbProcessed, dbAppliedCount, dbOutbox, extCaptureCount, pendingForwards>>

\* RefreshDns: a live pod refreshes its Headless Service DNS cache to match current livePods
RefreshDns(p) ==
  /\ p \in livePods
  /\ podRing[p] /= livePods
  /\ podRing' = [podRing EXCEPT ![p] = livePods]
  /\ UNCHANGED <<livePods, opsRemaining, pgLock, dbProcessed, dbAppliedCount, dbOutbox, extCaptureCount, podSlot, pendingForwards>>

\* ==================== ACTOR A: INGRESS, LOCK, COMMIT, RELEASE, DELIVER, CLEAR ====================

\* External client submits (or retries!) order `o` to a live pod `p` that (possibly via stale DNS)
\* believes it owns Actor A; acquires Postgres pg_advisory_lock("A").
AcquireActorA(p, o) ==
  /\ p \in livePods
  /\ podSlot[p]["A"].kind = "IDLE"
  /\ pgLock["A"] = None
  /\ podRing[p] /= {}
  /\ PickOwner("A", podRing[p]) = p
  /\ pgLock' = [pgLock EXCEPT !["A"] = p]
  /\ podSlot' = [podSlot EXCEPT ![p]["A"] = [kind |-> "EXEC_A", order |-> o]]
  /\ UNCHANGED <<livePods, podRing, opsRemaining, dbProcessed, dbAppliedCount, dbOutbox, extCaptureCount, pendingForwards>>

\* Phase 2A: Under pg_advisory_lock, reload fresh DB state, commit Actor A + durable dbOutbox, and RELEASE lock!
CommitActorAAndReleaseLock(p) ==
  /\ p \in livePods
  /\ podSlot[p]["A"].kind = "EXEC_A"
  /\ pgLock["A"] = p
  /\ LET o == podSlot[p]["A"].order IN
     IF o \in dbProcessed["A"] THEN
       \* Idempotent deduplication of client retry -> release lock & return 200 OK
       /\ pgLock' = [pgLock EXCEPT !["A"] = None]
       /\ podSlot' = [podSlot EXCEPT ![p]["A"] = IdleSlot]
       /\ UNCHANGED <<livePods, podRing, opsRemaining, dbProcessed, dbAppliedCount, dbOutbox, extCaptureCount, pendingForwards>>
     ELSE
       \* Atomic DB commit: state + processed envelope + pending_outbox; release lock BEFORE remote emit!
       /\ dbProcessed' = [dbProcessed EXCEPT !["A"] = @ \cup {o}]
       /\ dbAppliedCount' = [dbAppliedCount EXCEPT !["A"] = @ + 1]
       /\ dbOutbox' = dbOutbox \cup {o}
       /\ pgLock' = [pgLock EXCEPT !["A"] = None]
       /\ podSlot' = [podSlot EXCEPT ![p]["A"] = [kind |-> "DELIVER_EMIT", order |-> o]]
       /\ UNCHANGED <<livePods, podRing, opsRemaining, extCaptureCount, pendingForwards>>

\* Phase 2C (outside lock!): Pod `p` forwards deterministic emit(o) toward Actor B's owner pod.
\* If `p` gets SIGKILLed before this completes, `o` remains durably in `dbOutbox` for the reaper!
ForwardEmitToB(p) ==
  /\ p \in livePods
  /\ podSlot[p]["A"].kind = "DELIVER_EMIT"
  /\ LET o == podSlot[p]["A"].order IN
     /\ pendingForwards' = pendingForwards \cup {[actor |-> "B", order |-> o]}
     /\ podSlot' = [podSlot EXCEPT ![p]["A"] = [kind |-> "CLEAR_OUTBOX", order |-> o]]
     /\ UNCHANGED <<livePods, podRing, opsRemaining, pgLock, dbProcessed, dbAppliedCount, dbOutbox, extCaptureCount>>

\* ==================== ACTOR B: RECEIVE EMIT, LOCK, COMMIT, IRREVERSIBLE EFFECT ====================

\* Any live pod `q` that believes (even with stale DNS!) it owns Actor B picks up an in-flight emit
\* OR a reaper-triggered emit from `dbOutbox`, acquires pg_advisory_lock("B"), and executes.
AcquireActorBFromEmit(q, o) ==
  /\ q \in livePods
  /\ podSlot[q]["B"].kind = "IDLE"
  /\ pgLock["B"] = None
  /\ podRing[q] /= {}
  /\ PickOwner("B", podRing[q]) = q
  /\ ([actor |-> "B", order |-> o] \in pendingForwards) \/ (o \in dbOutbox)
  /\ pgLock' = [pgLock EXCEPT !["B"] = q]
  /\ podSlot' = [podSlot EXCEPT ![q]["B"] = [kind |-> "EXEC_B", order |-> o]]
  /\ UNCHANGED <<livePods, podRing, opsRemaining, dbProcessed, dbAppliedCount, dbOutbox, extCaptureCount, pendingForwards>>

\* Actor B commits idempotently under pg_advisory_lock("B") using deterministic `emit_*` envelope ID `o`!
CommitActorBAndReleaseLock(q) ==
  /\ q \in livePods
  /\ podSlot[q]["B"].kind = "EXEC_B"
  /\ pgLock["B"] = q
  /\ LET o == podSlot[q]["B"].order IN
     IF o \in dbProcessed["B"] THEN
       \* Deterministic emit_* ID deduplicates reaper/retry replays -> ZERO duplicate side effects!
       /\ pgLock' = [pgLock EXCEPT !["B"] = None]
       /\ podSlot' = [podSlot EXCEPT ![q]["B"] = IdleSlot]
       /\ pendingForwards' = pendingForwards \ {[actor |-> "B", order |-> o]}
       /\ UNCHANGED <<livePods, podRing, opsRemaining, dbProcessed, dbAppliedCount, dbOutbox, extCaptureCount>>
     ELSE
       /\ dbProcessed' = [dbProcessed EXCEPT !["B"] = @ \cup {o}]
       /\ dbAppliedCount' = [dbAppliedCount EXCEPT !["B"] = @ + 1]
       /\ extCaptureCount' = [extCaptureCount EXCEPT ![o] = @ + 1]
       /\ pgLock' = [pgLock EXCEPT !["B"] = None]
       /\ podSlot' = [podSlot EXCEPT ![q]["B"] = IdleSlot]
       /\ pendingForwards' = pendingForwards \ {[actor |-> "B", order |-> o]}
       /\ UNCHANGED <<livePods, podRing, opsRemaining, dbOutbox>>

\* ==================== POST-DELIVERY ATOMIC OUTBOX CLEAR & AUTONOMOUS REAPER ====================

\* Normal post-delivery clear: ONLY enabled AFTER Actor B has durably committed `o` (HTTP 200 returned)!
\* Uses atomic `jsonb_set(payload_json, '{pending_outbox}', '[]')` so concurrent Actor A commits are untouched.
ClearOutboxAfterRemoteAck(p) ==
  /\ p \in livePods
  /\ podSlot[p]["A"].kind = "CLEAR_OUTBOX"
  /\ LET o == podSlot[p]["A"].order IN
     /\ o \in dbProcessed["B"]
     /\ dbOutbox' = dbOutbox \ {o}
     /\ podSlot' = [podSlot EXCEPT ![p]["A"] = IdleSlot]
     /\ UNCHANGED <<livePods, podRing, opsRemaining, pgLock, dbProcessed, dbAppliedCount, extCaptureCount, pendingForwards>>

\* Autonomous background stale-outbox reaper on ANY surviving live pod `r`:
\* If the original sender pod died via SIGKILL, once Actor B has committed `o` (via reaper delivery),
\* the reaper clears `o` atomically from `dbOutbox`.
ReaperClearDeliveredOutbox(r, o) ==
  /\ r \in livePods
  /\ o \in dbOutbox
  /\ o \in dbProcessed["B"]
  /\ dbOutbox' = dbOutbox \ {o}
  /\ UNCHANGED <<livePods, podRing, opsRemaining, pgLock, dbProcessed, dbAppliedCount, extCaptureCount, podSlot, pendingForwards>>

Next ==
  \/ \E p \in Pods : ScaleUp(p)
  \/ \E p \in Pods : ScaleDown(p)
  \/ \E p \in Pods : SigkillPod(p)
  \/ \E p \in Pods : RefreshDns(p)
  \/ \E p \in Pods, o \in Orders : AcquireActorA(p, o)
  \/ \E p \in Pods : CommitActorAAndReleaseLock(p)
  \/ \E p \in Pods : ForwardEmitToB(p)
  \/ \E q \in Pods, o \in Orders : AcquireActorBFromEmit(q, o)
  \/ \E q \in Pods : CommitActorBAndReleaseLock(q)
  \/ \E p \in Pods : ClearOutboxAfterRemoteAck(p)
  \/ \E r \in Pods, o \in Orders : ReaperClearDeliveredOutbox(r, o)

\* Fairness: DNS propagation, in-progress steps, and reaper recovery are weakly fair;
\* per-order lock acquisitions are strongly fair (non-starving queue under concurrent retries
\* of already-processed orders). ScaleUp / ScaleDown / SigkillPod have NO fairness!
Fairness ==
  /\ WF_vars(\E p \in Pods : RefreshDns(p))
  /\ WF_vars(\E p \in Pods : CommitActorAAndReleaseLock(p))
  /\ WF_vars(\E p \in Pods : ForwardEmitToB(p))
  /\ WF_vars(\E q \in Pods : CommitActorBAndReleaseLock(q))
  /\ WF_vars(\E p \in Pods : ClearOutboxAfterRemoteAck(p))
  /\ \A o \in Orders :
       /\ SF_vars(\E p \in Pods : AcquireActorA(p, o))
       /\ SF_vars(\E q \in Pods : AcquireActorBFromEmit(q, o))
       /\ WF_vars(\E r \in Pods : ReaperClearDeliveredOutbox(r, o))

Spec == Init /\ [][Next]_vars /\ Fairness

\* ==================== SAFETY INVARIANTS ====================

TypeOK ==
  /\ livePods \subseteq Pods
  /\ livePods /= {}
  /\ opsRemaining \in 0..MaxClusterOps
  /\ \A a \in Actors : pgLock[a] \in livePods \cup {None}
  /\ \A a \in Actors : dbProcessed[a] \subseteq Orders
  /\ dbOutbox \subseteq dbProcessed["A"]

\* Dead pods NEVER hold a Postgres advisory lock (session drop releases lock immediately)
NoDeadPodHoldsLock ==
  \A a \in Actors : pgLock[a] /= None => pgLock[a] \in livePods

\* Linearizable actor state even under DNS ring split-view & concurrent retries:
\* Zero lost updates and zero double-commits on both Actor A and Actor B!
NoSplitBrainOrLostUpdate ==
  /\ dbAppliedCount["A"] = Cardinality(dbProcessed["A"])
  /\ dbAppliedCount["B"] = Cardinality(dbProcessed["B"])

\* Actor B never commits an order unless Actor A durably committed it first
CausalDeliveryOrder ==
  dbProcessed["B"] \subseteq dbProcessed["A"]

\* Every order executes its irreversible capture at most once even under SIGKILL + reaper replays
ExactlyOnceCapture ==
  \A o \in Orders : extCaptureCount[o] <= 1

\* The exact invariant violated by premature outbox clearing under SIGKILL:
\* Once an order is committed on A and removed from dbOutbox, B MUST have durably committed it!
NoOutboxClearedBeforeDelivery ==
  \A o \in Orders : (o \in dbProcessed["A"] /\ o \notin dbOutbox) => o \in dbProcessed["B"]

\* ==================== TEMPORAL LIVENESS ====================

\* Despite arbitrary ScaleUp, ScaleDown, DNS ring skew, and pod SIGKILLs,
\* every order eventually completes end-to-end with exactly 1 capture and empty outbox!
EventualEndToEndDelivery ==
  <>(\A o \in Orders :
       /\ o \in dbProcessed["A"]
       /\ o \in dbProcessed["B"]
       /\ extCaptureCount[o] = 1
       /\ dbOutbox = {})

====
