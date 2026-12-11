---- MODULE StashAndApprovalGate ----
\* Formal TLA+ specification of auto-org's `stash_until(...)` message stashing,
\* out-of-order replay, and hash-bound human approval gates (`request_approval ... on_hash H`).
EXTENDS Integers, FiniteSets

CONSTANTS Hashes

VARIABLES
  network,       \* Pending messages in transit
  stash,         \* Actor's stashed messages waiting on `stash_until initialized`
  initialized,   \* Actor state: whether WorkInitialized was processed
  activeHash,    \* Actor state: latest artifact hash ("none" or \in Hashes)
  approvedHash,  \* Actor state: hash approved by human role ("none" or \in Hashes)
  publishedHash, \* Final published hash ("none" or \in Hashes)
  pendingApprovals \* In-flight human approval prompts (set of hashes)

vars == <<network, stash, initialized, activeHash, approvedHash, publishedHash, pendingApprovals>>

Init ==
  /\ network = {[kind |-> "InitWork", hash |-> "none"]}
               \cup {[kind |-> "SubmitArtifact", hash |-> h] : h \in Hashes}
  /\ stash = {}
  /\ initialized = FALSE
  /\ activeHash = "none"
  /\ approvedHash = "none"
  /\ publishedHash = "none"
  /\ pendingApprovals = {}

\* Receiving InitWork initializes the actor
HandleInitWork ==
  /\ [kind |-> "InitWork", hash |-> "none"] \in network
  /\ ~initialized
  /\ initialized' = TRUE
  /\ network' = network \ {[kind |-> "InitWork", hash |-> "none"]}
  /\ UNCHANGED <<stash, activeHash, approvedHash, publishedHash, pendingApprovals>>

\* SubmitArtifact arriving BEFORE InitWork is stashed (`stash_until initialized`)
StashEarlySubmit(h) ==
  /\ [kind |-> "SubmitArtifact", hash |-> h] \in network
  /\ ~initialized
  /\ network' = network \ {[kind |-> "SubmitArtifact", hash |-> h]}
  /\ stash' = stash \cup {[kind |-> "SubmitArtifact", hash |-> h]}
  /\ UNCHANGED <<initialized, activeHash, approvedHash, publishedHash, pendingApprovals>>

\* Once initialized, any stashed message is replayed into the actor (or directly from network)
HandleSubmitArtifact(h) ==
  LET msg == [kind |-> "SubmitArtifact", hash |-> h] IN
  /\ initialized
  /\ publishedHash = "none"
  /\ (msg \in network \/ msg \in stash)
  /\ network' = network \ {msg}
  /\ stash' = stash \ {msg}
  /\ activeHash' = h
  /\ pendingApprovals' = pendingApprovals \cup {h}
  /\ UNCHANGED <<initialized, approvedHash, publishedHash>>

\* Human approves an in-flight prompt for hash `h`, which may be STALE if a newer artifact arrived!
HumanApprovePrompt(h) ==
  /\ h \in pendingApprovals
  /\ pendingApprovals' = pendingApprovals \ {h}
  /\ network' = network \cup {[kind |-> "HumanApproval", hash |-> h]}
  /\ UNCHANGED <<stash, initialized, activeHash, approvedHash, publishedHash>>

\* Actor enforces bound-hash check (`require ev.payload_hash == activeHash`):
\* stale approvals are rejected/dropped, fresh matching approvals unlock publish!
HandleHumanApproval(h) ==
  LET msg == [kind |-> "HumanApproval", hash |-> h] IN
  /\ msg \in network
  /\ network' = network \ {msg}
  /\ IF initialized /\ publishedHash = "none" /\ h = activeHash THEN
       /\ approvedHash' = h
       /\ publishedHash' = h
     ELSE
       \* Stale hash approval safely rejected!
       /\ UNCHANGED <<approvedHash, publishedHash>>
  /\ UNCHANGED <<stash, initialized, activeHash, pendingApprovals>>

Next ==
  \/ HandleInitWork
  \/ \E h \in Hashes : StashEarlySubmit(h)
  \/ \E h \in Hashes : HandleSubmitArtifact(h)
  \/ \E h \in Hashes : HumanApprovePrompt(h)
  \/ \E h \in Hashes : HandleHumanApproval(h)

Fairness ==
  /\ WF_vars(HandleInitWork)
  /\ \A h \in Hashes :
       /\ WF_vars(HandleSubmitArtifact(h))
       /\ WF_vars(HumanApprovePrompt(h))
       /\ WF_vars(HandleHumanApproval(h))

Spec == Init /\ [][Next]_vars /\ Fairness

\* --- Safety Invariants ---
NeverPublishWithoutInit ==
  publishedHash # "none" => initialized

NeverPublishOnStaleHash ==
  publishedHash # "none" => (publishedHash = approvedHash /\ publishedHash = activeHash)

\* --- Temporal Liveness ---
StashedEventuallyDrained ==
  []((initialized /\ stash # {}) => <>(stash = {} \/ publishedHash # "none"))

EventualPublish ==
  <>(publishedHash # "none")

====
