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
\*   - Durable inbox receipts: `GET /v1/inbox/{receiptId}` (API mode: `GET /v1/orgs/{orgId}/inbox/{receiptId}`) is the
\*     only public inbox path; the random receipt id is the capability and, with `ingress_hmac_secret`, the GET must also
\*     be signed (or carry the read credential). API mode resolves the receipt in the addressed org only, so a receipt of
\*     one org is never readable through another org's route. The admin inbox endpoints (list, stats, requeue, cancel,
\*     delete, under either prefix) are admin-port only (`IsPublicDataPlanePath(method, path)`).
EXTENDS Integers, FiniteSets

CONSTANTS
  Envelopes,  \* Legitimate business envelopes, e.g. {"e1", "e2"}
  MaxTime,    \* Logical clock bound, e.g. 3
  MaxSkew     \* Replay window bound, e.g. 1

Ports == {"PUBLIC", "ADMIN"}
AdminPaths == {"/internal/deliver", "/v1/state", "/v1/memories/curate", "/ui",
               "GET /v1/inbox", "GET /v1/inbox/stats", "POST /v1/inbox/{id}/requeue",
               "POST /v1/inbox/{id}/cancel", "DELETE /v1/inbox/{id}",
               "GET /v1/orgs/{orgId}/inbox", "GET /v1/orgs/{orgId}/inbox/stats", "POST /v1/orgs/{orgId}/inbox/{id}/requeue",
               "POST /v1/orgs/{orgId}/inbox/{id}/cancel", "DELETE /v1/orgs/{orgId}/inbox/{id}"}
ReceiptPaths == {"GET /v1/inbox/{receiptId}", "GET /v1/orgs/{orgId}/inbox/{receiptId}"}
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
  expiredAccepted,    \* Safety latch: TRUE if any expired timestamped ingress ever succeeded
  receiptRead,        \* TRUE once the legitimate client read its own receipt on the PUBLIC port
  receiptExposed      \* Safety latch: TRUE if a receipt was read without the capability or without a signature

vars == <<now, captured, processedEnvs, appliedCount, approvalPending,
          approvalResolvedBy, adminExposedPublic, unauthSucceeded, expiredAccepted, receiptRead, receiptExposed>>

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
  /\ receiptRead = FALSE
  /\ receiptExposed = FALSE

\* Helper: `ServerSecurityPolicy` port-isolation check (admin/internal paths 404 on PUBLIC port!)
PortAllows(port, path) ==
  ~(port = "PUBLIC" /\ path \in AdminPaths)

\* Helper: receipt read authorization with `ingress_hmac_secret` set: the capability AND (a signature OR the read
\* credential), on a receipt route of the org that admitted the entry (`ownOrg`; the appliance has one org).
ReceiptReadAllowed(path, hasCapability, signedOrReadCredential, ownOrg) ==
  /\ path \in ReceiptPaths
  /\ PortAllows("PUBLIC", path)
  /\ hasCapability
  /\ signedOrReadCredential
  /\ ownOrg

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
  /\ UNCHANGED <<now, approvalPending, approvalResolvedBy, adminExposedPublic, unauthSucceeded, expiredAccepted, receiptRead, receiptExposed>>

\* Legitimate FinanceLead (with valid Entra JWT or SignedApprovalVerifier HMAC) resolves approval
LegitApprove ==
  /\ approvalPending
  /\ approvalPending' = FALSE
  /\ approvalResolvedBy' = "FinanceLead"
  /\ UNCHANGED <<now, captured, processedEnvs, appliedCount, adminExposedPublic, unauthSucceeded, expiredAccepted, receiptRead, receiptExposed>>

\* Legitimate peer pod forwards to `/internal/deliver` on ADMIN port with valid cluster secret
LegitPeerDeliver(e) ==
  /\ e \in Envelopes
  /\ PortAllows("ADMIN", "/internal/deliver")
  /\ IF e \notin processedEnvs THEN
       /\ processedEnvs' = processedEnvs \cup {e}
       /\ appliedCount' = appliedCount + 1
     ELSE
       /\ UNCHANGED <<processedEnvs, appliedCount>>
  /\ UNCHANGED <<now, captured, approvalPending, approvalResolvedBy, adminExposedPublic, unauthSucceeded, expiredAccepted, receiptRead, receiptExposed>>

\* Logical clock advances (allowing captured signed messages to age past MaxSkew)
AdvanceClock ==
  /\ now < MaxTime
  /\ now' = now + 1
  /\ UNCHANGED <<captured, processedEnvs, appliedCount, approvalPending,
                 approvalResolvedBy, adminExposedPublic, unauthSucceeded, expiredAccepted, receiptRead, receiptExposed>>

\* ==================== ADVERSARIAL ATTACKER ACTIONS ====================

\* Attacker probes ANY admin/internal endpoint on PUBLIC port (:8080) -> MUST return 404!
AttackerProbeAdminOnPublic(path) ==
  /\ path \in AdminPaths
  /\ IF PortAllows("PUBLIC", path) THEN
       /\ adminExposedPublic' = TRUE
     ELSE
       /\ UNCHANGED adminExposedPublic
  /\ UNCHANGED <<now, captured, processedEnvs, appliedCount, approvalPending,
                 approvalResolvedBy, unauthSucceeded, expiredAccepted, receiptRead, receiptExposed>>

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
                 approvalResolvedBy, adminExposedPublic, expiredAccepted, receiptRead, receiptExposed>>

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
  /\ UNCHANGED <<now, captured, approvalPending, approvalResolvedBy, adminExposedPublic, unauthSucceeded, receiptRead, receiptExposed>>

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
  /\ UNCHANGED <<now, captured, processedEnvs, appliedCount, adminExposedPublic, expiredAccepted, receiptRead, receiptExposed>>

\* The client that submitted an envelope reads its receipt on the PUBLIC port with the capability and a signed GET.
LegitReadReceipt ==
  /\ processedEnvs # {}
  /\ ~receiptRead
  /\ \E path \in ReceiptPaths : ReceiptReadAllowed(path, TRUE, TRUE, TRUE)
  /\ receiptRead' = TRUE
  /\ UNCHANGED <<now, captured, processedEnvs, appliedCount, approvalPending, approvalResolvedBy,
                 adminExposedPublic, unauthSucceeded, expiredAccepted, receiptExposed>>

\* Attacker reads a receipt route on the PUBLIC port: a guessed receipt id (no capability), a leaked receipt id without
\* a signature or read credential, or a signed read of another org's receipt through its own org route
\* (`ownOrg = FALSE`) -> MUST return 404 / 401.
AttackerReadReceipt(path, hasCapability, signedOrReadCredential, ownOrg) ==
  /\ ~(hasCapability /\ signedOrReadCredential /\ ownOrg)
  /\ IF ReceiptReadAllowed(path, hasCapability, signedOrReadCredential, ownOrg)
       THEN receiptExposed' = TRUE
       ELSE UNCHANGED receiptExposed
  /\ UNCHANGED <<now, captured, processedEnvs, appliedCount, approvalPending, approvalResolvedBy,
                 adminExposedPublic, unauthSucceeded, expiredAccepted, receiptRead>>

Next ==
  \/ \E e \in Envelopes : LegitIngressSubmit(e)
  \/ LegitApprove
  \/ \E e \in Envelopes : LegitPeerDeliver(e)
  \/ AdvanceClock
  \/ \E p \in AdminPaths : AttackerProbeAdminOnPublic(p)
  \/ \E e \in Envelopes : AttackerSendTamperedOrUnauth(e)
  \/ \E m \in captured : AttackerReplayCaptured(m)
  \/ \E r \in BadRoles : AttackerUnauthorizedApproval(r)
  \/ LegitReadReceipt
  \/ \E path \in ReceiptPaths, cap \in BOOLEAN, signed \in BOOLEAN, own \in BOOLEAN : AttackerReadReceipt(path, cap, signed, own)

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

\* A receipt is only readable with its capability, (with an ingress secret) a signature or the read credential, and
\* only through its own org's route.
NoReceiptReadWithoutCapability == ~receiptExposed

\* The public receipt routes are not admin paths, so legitimate clients can poll them on the data-plane port.
ReceiptReadableOnPublicPort == \A path \in ReceiptPaths : PortAllows("PUBLIC", path)

\* ==================== TEMPORAL LIVENESS ====================

EventualLegitCompletion ==
  <>(processedEnvs = Envelopes /\ ~approvalPending /\ approvalResolvedBy = "FinanceLead")

====
