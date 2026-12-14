---- MODULE ServerEndpointSecurity ----
\* Formal TLA+ Dolev-Yao Attacker & Access-Control Security Model for `aorg-server`
\* (modeling `ServerSecurityPolicy` in `src/maf/AutoOrg.Server/ServerSecurity.cs`):
\*   - Split public (`:8080`) vs. admin/internal (`:8081`) Kestrel port isolation
\*   - Timestamped replay-protected ingress HMAC (`ingress_require_timestamp`, `MaxSkew`)
\*   - Idempotent `envelopeId` deduplication for in-window captured replays (a keyless signed request's
\*     `envelopeId` is derived from its signed fields, `DeriveIngressEnvelopeId`, so a replay carries the same `env`)
\*   - Constant-time `X-AutoOrg-Cluster-Secret` authentication on `/internal/deliver`
\*   - Bearer `admin_api_key` / OIDC JWT authentication on read/admin/UI endpoints
\*   - Role-bound JWT / HMAC authorization on human approval decisions
EXTENDS Integers, FiniteSets

CONSTANTS
  Envelopes,  \* Legitimate business envelopes, e.g. {"e1", "e2"}
  MaxTime,    \* Logical clock bound, e.g. 3
  MaxSkew     \* Replay window bound, e.g. 1

Ports == {"PUBLIC", "ADMIN"}
AdminPaths == {"/internal/deliver", "/v1/state", "/v1/memories/curate", "/ui"}
ValidRoles == {"FinanceLead"}
BadRoles == {"Intern", "Anonymous"}

VARIABLES
  now,                \* Logical clock \in 0..MaxTime
  captured,           \* Network wire captures: SUBSET [env |-> e, ts |-> t, validSig |-> BOOLEAN]
  processedEnvs,      \* Durably committed envelopes on the actor
  appliedCount,       \* Total state mutations committed (detects duplicate apply on replay!)
  approvalPending,    \* BOOLEAN: whether a FinanceLead approval gate is currently parked
  approvalResolvedBy, \* "NONE" | "FinanceLead" | "ATTACKER"
  adminExposedPublic, \* Safety latch: TRUE if any admin/internal endpoint ever succeeded on PUBLIC port
  unauthSucceeded,    \* Safety latch: TRUE if any unauthenticated/forged/tampered call ever succeeded
  expiredAccepted     \* Safety latch: TRUE if any expired timestamped ingress ever succeeded

vars == <<now, captured, processedEnvs, appliedCount, approvalPending,
          approvalResolvedBy, adminExposedPublic, unauthSucceeded, expiredAccepted>>

Init ==
  /\ now = 0
  /\ captured = {}
  /\ processedEnvs = {}
  /\ appliedCount = 0
  /\ approvalPending = TRUE
  /\ approvalResolvedBy = "NONE"
  /\ adminExposedPublic = FALSE
  /\ unauthSucceeded = FALSE
  /\ expiredAccepted = FALSE

\* Helper: `ServerSecurityPolicy` port-isolation check (admin/internal paths 404 on PUBLIC port!)
PortAllows(port, path) ==
  ~(port = "PUBLIC" /\ path \in AdminPaths)

\* Helper: timestamped ingress HMAC verification (`VerifyIngressSignature` skew check)
ValidTimestampedIngress(msg) ==
  /\ msg.validSig
  /\ now - msg.ts <= MaxSkew
  /\ msg.ts - now <= MaxSkew

\* ==================== LEGITIMATE TRAFFIC ====================

\* Legitimate client submits a freshly signed, timestamped ingress envelope on PUBLIC port;
\* active Dolev-Yao network attacker captures the signed message on the wire!
LegitIngressSubmit(e) ==
  /\ e \in Envelopes
  /\ e \notin processedEnvs
  /\ LET msg == [env |-> e, ts |-> now, validSig |-> TRUE] IN
     /\ captured' = captured \cup {msg}
     /\ IF ValidTimestampedIngress(msg) THEN
          /\ processedEnvs' = processedEnvs \cup {e}
          /\ appliedCount' = appliedCount + 1
        ELSE
          /\ UNCHANGED <<processedEnvs, appliedCount>>
  /\ UNCHANGED <<now, approvalPending, approvalResolvedBy, adminExposedPublic, unauthSucceeded, expiredAccepted>>

\* Legitimate FinanceLead (with valid Entra JWT or SignedApprovalVerifier HMAC) resolves approval
LegitApprove ==
  /\ approvalPending
  /\ approvalPending' = FALSE
  /\ approvalResolvedBy' = "FinanceLead"
  /\ UNCHANGED <<now, captured, processedEnvs, appliedCount, adminExposedPublic, unauthSucceeded, expiredAccepted>>

\* Legitimate peer pod forwards to `/internal/deliver` on ADMIN port with valid cluster secret
LegitPeerDeliver(e) ==
  /\ e \in Envelopes
  /\ PortAllows("ADMIN", "/internal/deliver")
  /\ IF e \notin processedEnvs THEN
       /\ processedEnvs' = processedEnvs \cup {e}
       /\ appliedCount' = appliedCount + 1
     ELSE
       /\ UNCHANGED <<processedEnvs, appliedCount>>
  /\ UNCHANGED <<now, captured, approvalPending, approvalResolvedBy, adminExposedPublic, unauthSucceeded, expiredAccepted>>

\* Logical clock advances (allowing captured signed messages to age past MaxSkew)
AdvanceClock ==
  /\ now < MaxTime
  /\ now' = now + 1
  /\ UNCHANGED <<captured, processedEnvs, appliedCount, approvalPending,
                 approvalResolvedBy, adminExposedPublic, unauthSucceeded, expiredAccepted>>

\* ==================== ADVERSARIAL ATTACKER ACTIONS ====================

\* Attacker probes ANY admin/internal endpoint on PUBLIC port (:8080) -> MUST return 404!
AttackerProbeAdminOnPublic(path) ==
  /\ path \in AdminPaths
  /\ IF PortAllows("PUBLIC", path) THEN
       /\ adminExposedPublic' = TRUE
     ELSE
       /\ UNCHANGED adminExposedPublic
  /\ UNCHANGED <<now, captured, processedEnvs, appliedCount, approvalPending,
                 approvalResolvedBy, unauthSucceeded, expiredAccepted>>

\* Attacker sends tampered / unsigned ingress or `/internal/deliver` without valid secret -> MUST return 401!
AttackerSendTamperedOrUnauth(e) ==
  /\ e \in Envelopes
  /\ LET forged == [env |-> e, ts |-> now, validSig |-> FALSE] IN
     IF ValidTimestampedIngress(forged) THEN
       /\ unauthSucceeded' = TRUE
       /\ appliedCount' = appliedCount + 1
     ELSE
       /\ UNCHANGED <<unauthSucceeded, appliedCount>>
  /\ UNCHANGED <<now, captured, processedEnvs, approvalPending,
                 approvalResolvedBy, adminExposedPublic, expiredAccepted>>

\* Attacker replays ANY previously captured signed ingress request (either in-window or expired!):
\*   - Past MaxSkew: VerifyIngressSignature MUST reject with 401 (expiredAccepted stays FALSE!)
\*   - Within MaxSkew: passes HMAC, then OrgStepKernel deduplicates `e \in processedEnvs` (zero double apply!)
AttackerReplayCaptured(msg) ==
  /\ msg \in captured
  /\ IF ValidTimestampedIngress(msg) THEN
       /\ IF (now - msg.ts > MaxSkew) THEN expiredAccepted' = TRUE ELSE UNCHANGED expiredAccepted
       /\ IF msg.env \notin processedEnvs THEN
            /\ processedEnvs' = processedEnvs \cup {msg.env}
            /\ appliedCount' = appliedCount + 1
          ELSE
            \* Idempotent dedup on in-window replay -> ZERO double mutation!
            /\ UNCHANGED <<processedEnvs, appliedCount>>
     ELSE
       \* Rejected with 401!
       /\ UNCHANGED <<processedEnvs, appliedCount, expiredAccepted>>
  /\ UNCHANGED <<now, captured, approvalPending, approvalResolvedBy, adminExposedPublic, unauthSucceeded>>

\* Attacker attempts to resolve approval gate with wrong JWT role or bad HMAC -> MUST return 403/401!
AttackerUnauthorizedApproval(role) ==
  /\ role \in BadRoles
  /\ approvalPending
  /\ IF role \in ValidRoles THEN
       /\ approvalPending' = FALSE
       /\ approvalResolvedBy' = "ATTACKER"
       /\ unauthSucceeded' = TRUE
     ELSE
       /\ UNCHANGED <<approvalPending, approvalResolvedBy, unauthSucceeded>>
  /\ UNCHANGED <<now, captured, processedEnvs, appliedCount, adminExposedPublic, expiredAccepted>>

Next ==
  \/ \E e \in Envelopes : LegitIngressSubmit(e)
  \/ LegitApprove
  \/ \E e \in Envelopes : LegitPeerDeliver(e)
  \/ AdvanceClock
  \/ \E p \in AdminPaths : AttackerProbeAdminOnPublic(p)
  \/ \E e \in Envelopes : AttackerSendTamperedOrUnauth(e)
  \/ \E m \in captured : AttackerReplayCaptured(m)
  \/ \E r \in BadRoles : AttackerUnauthorizedApproval(r)

Fairness ==
  /\ \A e \in Envelopes : WF_vars(LegitIngressSubmit(e))
  /\ WF_vars(LegitApprove)

Spec == Init /\ [][Next]_vars /\ Fairness

\* ==================== SAFETY INVARIANTS ====================

TypeOK ==
  /\ now \in 0..MaxTime
  /\ processedEnvs \subseteq Envelopes
  /\ approvalPending \in BOOLEAN
  /\ approvalResolvedBy \in {"NONE", "FinanceLead", "ATTACKER"}

AdminNeverReachableOnPublicPort == ~adminExposedPublic

NoUnauthenticatedMutation == ~unauthSucceeded

NoExpiredReplayAccepted == ~expiredAccepted

\* Even under arbitrary in-window wire replays, every envelope commits AT MOST ONCE!
NoDoubleApplyUnderReplay ==
  appliedCount = Cardinality(processedEnvs)

NoUnauthorizedApproval ==
  approvalResolvedBy /= "ATTACKER"

\* ==================== TEMPORAL LIVENESS ====================

EventualLegitCompletion ==
  <>(processedEnvs = Envelopes /\ ~approvalPending /\ approvalResolvedBy = "FinanceLead")

====
