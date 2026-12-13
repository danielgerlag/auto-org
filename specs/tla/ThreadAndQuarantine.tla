---- MODULE ThreadAndQuarantine ----
\* Formal TLA+ specification of Multi-Pod AI Agent `thread_by` Serialization +
\* Memory Quarantine Curation (`propose` -> `curate`) + `git_memory_graph` Branch/Main Sync.
\*
\* Models:
\*   - Multiple pods handling concurrent turns for the SAME `(AgentName, threadKey)`
\*     serialized via distributed thread lock (or Rendezvous owner) so zero turns are lost!
\*   - Agents proposing BOTH `Public` and `Restricted` entries into quarantine staging
\*   - Static/runtime taint firewall: `Restricted` entries are NEVER promoted into `Public` canonical memory
\*   - Curate serialization (`pg_advisory_xact_lock("curate:Store")`): no double-promotion of staged items
\*   - `git_memory_graph` proposal-branch publish -> main merge -> pod cold-fetch monotonic sync
EXTENDS Integers, FiniteSets

CONSTANTS
  Pods,         \* e.g. {"p1", "p2"}
  Turns,        \* Concurrent conversation turns for one thread_by key, e.g. {"t1", "t2"}
  PublicItems,  \* Public knowledge items proposed to quarantine, e.g. {"pub1"}
  SecretItems   \* Restricted items (MUST NEVER leak into Public canonical store!), e.g. {"sec1"}

AllItems == PublicItems \cup SecretItems
None == "NONE"

VARIABLES
  \* --- Multi-pod thread_by conversation state ---
  threadLock,      \* Pods \cup {None}: distributed lock on (AgentName, threadKey)
  threadHistory,   \* SUBSET Turns: durably persisted conversation turns in [threads]
  threadTurnCount, \* Nat: monotonic counter detecting lost updates on concurrent thread writes!
  podThreadBuf,    \* [p \in Pods -> SUBSET Turns]: pod p's loaded thread snapshot while holding threadLock
  podActiveTurn,   \* [p \in Pods -> Turns \cup {None}]: turn currently being processed by pod p

  \* --- Quarantine curation & git_memory_graph state ---
  staged,          \* SUBSET AllItems: quarantine staging sidecar (untrusted proposals)
  curatedOnce,     \* SUBSET AllItems: items already processed by curator (prevents double-promotion)
  promotedCount,   \* [x \in AllItems -> Nat]: count of canonical promotions per item
  gitMainGraph,    \* SUBSET AllItems: accepted canonical `main` branch in git_memory_graph (Public store)
  podLocalClone    \* [p \in Pods -> SUBSET AllItems]: each pod's local clone view of `main`

vars == <<threadLock, threadHistory, threadTurnCount, podThreadBuf, podActiveTurn,
          staged, curatedOnce, promotedCount, gitMainGraph, podLocalClone>>

Init ==
  /\ threadLock = None
  /\ threadHistory = {}
  /\ threadTurnCount = 0
  /\ podThreadBuf = [p \in Pods |-> {}]
  /\ podActiveTurn = [p \in Pods |-> None]
  /\ staged = {}
  /\ curatedOnce = {}
  /\ promotedCount = [x \in AllItems |-> 0]
  /\ gitMainGraph = {}
  /\ podLocalClone = [p \in Pods |-> {}]

\* ==================== MULTI-POD `thread_by` SERIALIZATION ====================

\* Pod `p` acquires distributed thread lock for `(AgentName, threadKey)` and loads fresh `threadHistory`
BeginThreadTurn(p, t) ==
  /\ threadLock = None
  /\ podActiveTurn[p] = None
  /\ t \notin threadHistory
  /\ threadLock' = p
  /\ podActiveTurn' = [podActiveTurn EXCEPT ![p] = t]
  /\ podThreadBuf' = [podThreadBuf EXCEPT ![p] = threadHistory]
  /\ UNCHANGED <<threadHistory, threadTurnCount, staged, curatedOnce, promotedCount, gitMainGraph, podLocalClone>>

\* Pod `p` commits its updated thread history back to `[threads]` and releases `threadLock`
CommitThreadTurn(p) ==
  /\ threadLock = p
  /\ podActiveTurn[p] /= None
  /\ LET t == podActiveTurn[p] IN
     /\ threadHistory' = podThreadBuf[p] \cup {t}
     /\ threadTurnCount' = threadTurnCount + 1
     /\ threadLock' = None
     /\ podActiveTurn' = [podActiveTurn EXCEPT ![p] = None]
     /\ podThreadBuf' = [podThreadBuf EXCEPT ![p] = {}]
     /\ UNCHANGED <<staged, curatedOnce, promotedCount, gitMainGraph, podLocalClone>>

\* ==================== QUARANTINE `propose` -> `curate` -> `git_memory_graph` SYNC ====================

\* Any pod proposes a Public or Restricted item into the quarantine sidecar (NEVER directly to canonical!)
ProposeItem(x) ==
  /\ x \in AllItems
  /\ x \notin staged
  /\ x \notin curatedOnce
  /\ staged' = staged \cup {x}
  /\ UNCHANGED <<threadLock, threadHistory, threadTurnCount, podThreadBuf, podActiveTurn,
                 curatedOnce, promotedCount, gitMainGraph, podLocalClone>>

\* Curator atomically pops one staged item under `pg_advisory_xact_lock("curate:Store")`:
\* - Public items are promoted once to canonical `gitMainGraph` (proposal branch merged to `main`)
\* - Restricted items are REJECTED by the taint firewall (never enter Public `gitMainGraph`!)
CurateStagedItem(x) ==
  /\ x \in staged
  /\ staged' = staged \ {x}
  /\ curatedOnce' = curatedOnce \cup {x}
  /\ IF x \in PublicItems THEN
       /\ gitMainGraph' = gitMainGraph \cup {x}
       /\ promotedCount' = [promotedCount EXCEPT ![x] = @ + 1]
     ELSE
       \* Taint wall rejects Restricted item from entering Public canonical memory!
       /\ UNCHANGED <<gitMainGraph, promotedCount>>
  /\ UNCHANGED <<threadLock, threadHistory, threadTurnCount, podThreadBuf, podActiveTurn, podLocalClone>>

\* Pod `p` cold-fetches / pulls canonical `main` from `git_memory_graph` remote (monotonic fast-forward!)
PodFetchGitMain(p) ==
  /\ podLocalClone[p] /= gitMainGraph
  /\ podLocalClone' = [podLocalClone EXCEPT ![p] = gitMainGraph]
  /\ UNCHANGED <<threadLock, threadHistory, threadTurnCount, podThreadBuf, podActiveTurn,
                 staged, curatedOnce, promotedCount, gitMainGraph>>

Next ==
  \/ \E p \in Pods, t \in Turns : BeginThreadTurn(p, t)
  \/ \E p \in Pods : CommitThreadTurn(p)
  \/ \E x \in AllItems : ProposeItem(x)
  \/ \E x \in AllItems : CurateStagedItem(x)
  \/ \E p \in Pods : PodFetchGitMain(p)

Fairness ==
  /\ \A t \in Turns : WF_vars(\E p \in Pods : BeginThreadTurn(p, t))
  /\ WF_vars(\E p \in Pods : CommitThreadTurn(p))
  /\ \A x \in AllItems :
       /\ WF_vars(ProposeItem(x))
       /\ WF_vars(CurateStagedItem(x))
  /\ \A p \in Pods : WF_vars(PodFetchGitMain(p))

Spec == Init /\ [][Next]_vars /\ Fairness

\* ==================== SAFETY INVARIANTS ====================

TypeOK ==
  /\ threadLock \in Pods \cup {None}
  /\ threadHistory \subseteq Turns
  /\ staged \subseteq AllItems
  /\ gitMainGraph \subseteq AllItems
  /\ \A p \in Pods : podLocalClone[p] \subseteq gitMainGraph

\* Zero lost updates on multi-pod `thread_by` conversations!
NoLostThreadTurn ==
  threadTurnCount = Cardinality(threadHistory)

\* STRICT TAINT NON-INTERFERENCE: Restricted items NEVER appear in Public canonical memory or any pod clone!
RestrictedNeverLeaksToPublic ==
  /\ (gitMainGraph \cap SecretItems) = {}
  /\ \A p \in Pods : (podLocalClone[p] \cap SecretItems) = {}

\* No staged item is ever promoted more than once
NoDoublePromotion ==
  \A x \in AllItems : promotedCount[x] <= 1

\* ==================== TEMPORAL LIVENESS ====================

\* All conversation turns persist without loss, all Public proposals promote & sync to every pod,
\* and quarantine drains cleanly with zero Restricted leaks!
EventualThreadAndCurationConvergence ==
  <>( /\ threadHistory = Turns
      /\ staged = {}
      /\ gitMainGraph = PublicItems
      /\ \A p \in Pods : podLocalClone[p] = PublicItems )

====
