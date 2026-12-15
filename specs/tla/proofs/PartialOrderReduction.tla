------------------------- MODULE PartialOrderReduction -------------------------
(***************************************************************************)
(* Partial-order reduction in the `.aorg` model checker preserves safety   *)
(* verdicts.  Code: src/core/AutoOrg.Verify/OrgModelChecker.Reductions.cs  *)
(* (PartialOrderReduction.TryCreate, Select, WorldInputStillPossible) and  *)
(* the BFS loop in OrgModelChecker.Explore.cs.  The model is over abstract *)
(* states, not the .aorg language.                                         *)
(*                                                                         *)
(* Components (TryCreate).  POR is only on for safety-only checks (no      *)
(* temporals, no `__global__` invariants, no symmetry reduction) where     *)
(* every actor is keyed by one field, every message carries it as its      *)
(* first `Id` field, every emit copies it, agents pin it, and no budget    *)
(* coexists with priced tools.  A state s then has a local component       *)
(* Comp(s, k) per key k, and every step belongs to one key (ComponentOf).  *)
(* Step(k, s, l) is s after a k-step leaving k's component at l; it keeps  *)
(* other keys' components (StepFrame) and commutes with other keys' steps  *)
(* (StepCommute).  Intended instance: [Key -> Loc] with EXCEPT (theorem    *)
(* ProductInstance), plus global accumulators that steps only add to       *)
(* (AgentStepCount, CorrelationCostUsd/Tokens), which also commute.        *)
(*                                                                         *)
(* Shared summary.  G(s) is what steps can observe of other keys:          *)
(* PendingCount (world inputs and approval grants need it < MaxMailboxes;  *)
(* producing more is a MailboxLimitExceeded failure), AgentStepCount       *)
(* (agent steps need it < MaxAgentSteps) and the fired world inputs.  Le   *)
(* orders summaries by the parts that only grow (agent-step count, fired   *)
(* world inputs; pending count ignored), so every step goes up in Le.      *)
(*                                                                         *)
(* Steps.  En(k, l, l2, gv): a non-failing k-step from local l to l2 is    *)
(* enabled under summary gv.  Next is the full checker's graph; failing    *)
(* successors are not states (Explore returns on them), so FailEn(k, l, gv) *)
(* says separately that a failing k-step is enabled.                       *)
(*   Neutral(k,l,l2): the step leaves G unchanged, from every state.       *)
(*   Ungated(k,l,l2): the step's enabledness does not depend on G.         *)
(*   Insensitive(k,l,gv0): every k-step from l enabled under a summary     *)
(*     above gv0 is Ungated and Neutral.  Select's checks on the expanded  *)
(*     state r establish Insensitive(k, Comp(r,k), G(r)) for the key k it  *)
(*     returns: (a) the group has no AgentEmit/AgentEscalate/WorldInput/   *)
(*     Approval, (c) k has no pending approval, (d) !WorldInputStillPossible *)
(*     -- and since the agent-step cap and fired-input counters only grow, *)
(*     none of those becomes enabled above G(r).  What remains are k's     *)
(*     actor turns, ticks and resumes, enabled by k's component alone      *)
(*     (Ungated); (b) each keeps PendingCount, and as those steps move     *)
(*     messages only within key k the delta is local, so 0 from every      *)
(*     state (Neutral).                                                    *)
(*   FailAssumption: from such a local state, whether a failing step is    *)
(*     enabled is the same under all summaries above gv0: contract         *)
(*     violations are local, and a turn whose pending delta would be       *)
(*     positive is a non-neutral step wherever it does not overflow.       *)
(*                                                                         *)
(* Reduced graph (Explore.cs).  R is graph.Index after a completed run.    *)
(* Amp[r] is Full if Select returned null (all successors explored), else  *)
(* the key whose whole successor group was returned.  ord[r] is r's index  *)
(* in graph.Add order, at most N as the graph is finite.  Check (e) (cycle    *)
(* proviso C3: no ample successor already in graph.Index) makes each ample *)
(* successor new, so its index is larger.  Every state but Init was added  *)
(* from an earlier-expanded parent (graph.Add(fp, ci, ...)).               *)
(*                                                                         *)
(* Verdicts.  Explore checks failures on ALL successors of each expanded   *)
(* state before Select runs, and invariants on Init and each new state.    *)
(* With no `__global__` invariants, an invariant is per actor instance:    *)
(* Bad(j, Comp(s, j)) for the instance's key j.  So the reduced run fails  *)
(* iff some r \in R has Violation(r), and the full run iff some reachable  *)
(* state does; VerdictPreserved says these agree.                          *)
(***************************************************************************)
EXTENDS Naturals, NaturalsInduction, TLAPS

CONSTANTS Key, Loc, St, GV, Le(_, _),
          Comp(_, _), Step(_, _, _), G(_),
          En(_, _, _, _), Ungated(_, _, _), Neutral(_, _, _),
          FailEn(_, _, _), Bad(_, _),
          Init, R, Amp, ord, N, Full

Insensitive(k, l, gv0) ==
  \A l2 \in Loc, gv \in GV :
    Le(gv0, gv) /\ En(k, l, l2, gv) => Ungated(k, l, l2) /\ Neutral(k, l, l2)

KStep(k, c, d) == \E l \in Loc : En(k, Comp(c, k), l, G(c)) /\ d = Step(k, c, l)
Next(c, d) == \E k \in Key : KStep(k, c, d)

IsPath(p, n) == /\ \A i \in 0..n : p[i] \in St
                /\ \A i \in 0..(n-1) : Next(p[i], p[i+1])
Reach(s) == \E n \in Nat : \E p : IsPath(p, n) /\ p[0] = Init /\ p[n] = s

\* r matches s on key j: same local component, and j's steps either see the
\* same summary or cannot tell s's summary from r's.
Match(j, r, s) == /\ Comp(r, j) = Comp(s, j)
                  /\ \/ G(r) = G(s)
                     \/ Le(G(r), G(s)) /\ Insensitive(j, Comp(s, j), G(r))
Covered(s) == \A j \in Key : \E r \in R : Match(j, r, s)

Violation(s) == \E j \in Key : Bad(j, Comp(s, j)) \/ FailEn(j, Comp(s, j), G(s))

ASSUME StateAxioms ==
  /\ Init \in St
  /\ \A s \in St, k \in Key : Comp(s, k) \in Loc
  /\ \A s \in St, k \in Key, l \in Loc : Step(k, s, l) \in St
  /\ \A s \in St : G(s) \in GV

ASSUME StepFrame ==
  \A s \in St, k, j \in Key, l \in Loc : j # k => Comp(Step(k, s, l), j) = Comp(s, j)

ASSUME StepCommute ==
  \A s \in St, k, j \in Key, l, m \in Loc :
    j # k => Step(j, Step(k, s, l), m) = Step(k, Step(j, s, m), l)

ASSUME SummaryOrder ==
  /\ \A gv \in GV : Le(gv, gv)
  /\ \A g1, g2, g3 \in GV : Le(g1, g2) /\ Le(g2, g3) => Le(g1, g3)
  /\ \A s \in St, k \in Key, l \in Loc :
       En(k, Comp(s, k), l, G(s)) => Le(G(s), G(Step(k, s, l)))

ASSUME NeutralAssumption ==
  \A k \in Key, l, l2 \in Loc : Neutral(k, l, l2) =>
    \A s \in St : Comp(s, k) = l => G(Step(k, s, l2)) = G(s)

ASSUME UngatedAssumption ==
  \A k \in Key, l, l2 \in Loc : Ungated(k, l, l2) =>
    \A gv1, gv2 \in GV : En(k, l, l2, gv1) <=> En(k, l, l2, gv2)

ASSUME FailAssumption ==
  \A k \in Key, l \in Loc, gv0 \in GV : Insensitive(k, l, gv0) =>
    \A gv1, gv2 \in GV : Le(gv0, gv1) /\ Le(gv0, gv2) =>
      (FailEn(k, l, gv1) <=> FailEn(k, l, gv2))

\* The ample set of r is k's whole successor group (Select returns `group`).
AmpleOK(r, k) ==
  /\ Insensitive(k, Comp(r, k), G(r))
  /\ \E l \in Loc : En(k, Comp(r, k), l, G(r))
  /\ \A l \in Loc : En(k, Comp(r, k), l, G(r)) =>
        Step(k, r, l) \in R /\ ord[Step(k, r, l)] > ord[r]

ASSUME ReducedGraph ==
  /\ R \subseteq St
  /\ Init \in R
  /\ N \in Nat
  /\ ord \in [R -> 0..N]
  /\ Full \notin Key
  /\ Amp \in [R -> Key \cup {Full}]
  /\ \A r \in R : Amp[r] = Full => \A d : Next(r, d) => d \in R
  /\ \A r \in R : Amp[r] \in Key => AmpleOK(r, Amp[r])
  /\ \A r \in R \ {Init} : \E pr \in R : ord[pr] < ord[r] /\ Next(pr, r)

-----------------------------------------------------------------------------
(* The structural axioms hold for the product instance [Key -> Loc].       *)
THEOREM ProductInstance ==
  ASSUME NEW K, NEW L, NEW s \in [K -> L], NEW k \in K, NEW j \in K,
         NEW l \in L, NEW m \in L, j # k
  PROVE  /\ [s EXCEPT ![k] = l] \in [K -> L]
         /\ [s EXCEPT ![k] = l][j] = s[j]
         /\ [[s EXCEPT ![k] = l] EXCEPT ![j] = m] = [[s EXCEPT ![j] = m] EXCEPT ![k] = l]
BY Zenon

-----------------------------------------------------------------------------
LEMMA NextSt == ASSUME NEW c \in St, NEW d, Next(c, d) PROVE d \in St
BY StateAxioms DEF Next, KStep

(* A step that is not a k-step is some other key's step, so it keeps k's   *)
(* component.                                                              *)
LEMMA OtherStep ==
  ASSUME NEW c \in St, NEW d, NEW k \in Key, Next(c, d), ~KStep(k, c, d)
  PROVE  /\ \E k2 \in Key \ {k}, l2 \in Loc :
              En(k2, Comp(c, k2), l2, G(c)) /\ d = Step(k2, c, l2)
         /\ Comp(d, k) = Comp(c, k)
BY StepFrame DEF Next, KStep

(* Doing a neutral k-step first does not disable or change another key's   *)
(* step (independence).                                                    *)
LEMMA LiftNext ==
  ASSUME NEW k \in Key, NEW l0 \in Loc, NEW l1 \in Loc, Neutral(k, l0, l1),
         NEW c \in St, Comp(c, k) = l0, NEW d, Next(c, d), ~KStep(k, c, d)
  PROVE  Next(Step(k, c, l1), Step(k, d, l1))
<1>1. PICK k2 \in Key \ {k}, l2 \in Loc : En(k2, Comp(c, k2), l2, G(c)) /\ d = Step(k2, c, l2)
  BY OtherStep
<1>2. Comp(Step(k, c, l1), k2) = Comp(c, k2)
  BY StepFrame
<1>3. G(Step(k, c, l1)) = G(c)
  BY NeutralAssumption
<1>4. Step(k, d, l1) = Step(k2, Step(k, c, l1), l2)
  BY <1>1, StepCommute
<1>5. Step(k, c, l1) \in St /\ l2 \in Loc
  BY StateAxioms
<1>. QED BY <1>1, <1>2, <1>3, <1>4, <1>5 DEF Next, KStep

(* Along a prefix with no k-step, k's component never changes.            *)
LEMMA ConstK ==
  ASSUME NEW p, NEW m \in Nat, NEW k \in Key,
         \A i \in 0..m : p[i] \in St,
         \A i \in 0..(m-1) : Next(p[i], p[i+1]) /\ ~KStep(k, p[i], p[i+1])
  PROVE  \A i \in 0..m : Comp(p[i], k) = Comp(p[0], k)
<1> DEFINE P(i) == i \in 0..m => Comp(p[i], k) = Comp(p[0], k)
<1>1. P(0) OBVIOUS
<1>2. ASSUME NEW i \in Nat, P(i) PROVE P(i+1)
  <2>. SUFFICES ASSUME i+1 \in 0..m PROVE Comp(p[i+1], k) = Comp(p[i], k)
    BY <1>2
  <2>. QED BY OtherStep
<1>3. \A i \in Nat : P(i)
  <2>. HIDE DEF P
  <2>. QED BY <1>1, <1>2, NatInduction
<1>. QED BY <1>3

(* Summaries only go up in Le along a path.                               *)
LEMMA PathMono ==
  ASSUME NEW p, NEW n \in Nat, IsPath(p, n)
  PROVE  \A i \in 0..n : Le(G(p[0]), G(p[i]))
<1> USE StateAxioms, SummaryOrder
<1> DEFINE P(i) == i \in 0..n => Le(G(p[0]), G(p[i]))
<1>1. P(0)
  BY DEF IsPath
<1>2. ASSUME NEW i \in Nat, P(i) PROVE P(i+1)
  <2>. SUFFICES ASSUME i+1 \in 0..n PROVE Le(G(p[0]), G(p[i+1]))
    BY <1>2
  <2>1. p[0] \in St /\ p[i] \in St /\ Next(p[i], p[i+1])
    BY DEF IsPath
  <2>2. Le(G(p[i]), G(p[i+1])) /\ p[i+1] \in St
    BY <2>1 DEF Next, KStep
  <2>. QED BY <1>2, <2>1, <2>2
<1>3. \A i \in Nat : P(i)
  <2>. HIDE DEF P
  <2>. QED BY <1>1, <1>2, NatInduction
<1>. QED BY <1>3

-----------------------------------------------------------------------------
Goal(n, r) == \A p : IsPath(p, n) /\ p[0] = r => Covered(p[n])

(* Main theorem: every state reachable in the full graph from an explored  *)
(* state is covered by the explored states, key by key.  Induction on the  *)
(* path length n, and for equal n on N - ord[r].                           *)
THEOREM Main == \A n \in Nat : \A r \in R : Goal(n, r)
<1> USE StateAxioms, ReducedGraph
<1> DEFINE P(n) == \A r \in R : Goal(n, r)
<1>1. \A n \in Nat : (\A m \in 0..(n-1) : P(m)) => P(n)
  <2>. SUFFICES ASSUME NEW n \in Nat, \A m \in 0..(n-1) : P(m) PROVE P(n)
    OBVIOUS
  <2> DEFINE Q(e) == \A r \in R : N - ord[r] = e => Goal(n, r)
  <2>1. \A e \in Nat : (\A f \in 0..(e-1) : Q(f)) => Q(e)
    <3>. SUFFICES ASSUME NEW e \in Nat, \A f \in 0..(e-1) : Q(f),
                         NEW r \in R, N - ord[r] = e,
                         NEW p, IsPath(p, n), p[0] = r
                  PROVE  Covered(p[n])
      BY DEF Goal
    <3>0. r \in St /\ ord[r] \in 0..N
      OBVIOUS
    \* n = 0: r itself.
    <3>1. CASE n = 0
      BY <3>1 DEF Covered, Match
    \* Full expansion: the first step stays in R; recurse on the rest.
    <3>2. CASE n > 0 /\ Amp[r] = Full
      <4>1. Next(p[0], p[1]) /\ p[1] \in R
        BY <3>2 DEF IsPath
      <4> DEFINE q == [i \in 0..(n-1) |-> p[i+1]]
      <4>2. IsPath(q, n-1)
        BY <3>2 DEF IsPath
      <4>3. Goal(n-1, p[1])
        BY <3>2, <4>1
      <4>. QED BY <3>2, <4>2, <4>3 DEF Goal
    <3>3. CASE n > 0 /\ Amp[r] \in Key
      <4> DEFINE k == Amp[r]
               lr == Comp(r, k)
      <4>0. k \in Key /\ AmpleOK(r, k) /\ lr \in Loc
        BY <3>3
      \* The path contains a k-step: move the first one to the front.
      <4>1. CASE \E i \in 0..(n-1) : KStep(k, p[i], p[i+1])
        <5> DEFINE S(i) == i < n /\ KStep(k, p[i], p[i+1])
        <5>1. PICK m \in Nat : S(m) /\ \A i \in 0..(m-1) : ~S(i)
          <6>1. PICK i0 \in 0..(n-1) : KStep(k, p[i0], p[i0+1])
            BY <4>1
          <6>2. S(i0) /\ i0 \in Nat
            BY <6>1
          <6>. HIDE DEF S
          <6>. QED BY <6>2, SmallestNatural
        <5>2. m < n /\ \A i \in 0..(m-1) : ~KStep(k, p[i], p[i+1])
          BY <5>1
        <5>3. \A i \in 0..m : Comp(p[i], k) = lr
          <6>1. \A i \in 0..m : p[i] \in St
            BY <5>2 DEF IsPath
          <6>2. \A i \in 0..(m-1) : Next(p[i], p[i+1]) /\ ~KStep(k, p[i], p[i+1])
            BY <5>2 DEF IsPath
          <6>. QED BY <6>1, <6>2, <4>0, ConstK
        <5>4. PICK l1 \in Loc : En(k, Comp(p[m], k), l1, G(p[m])) /\ p[m+1] = Step(k, p[m], l1)
          BY <5>1 DEF KStep
        <5>5. En(k, lr, l1, G(p[m])) /\ p[m] \in St
          BY <5>2, <5>3, <5>4 DEF IsPath
        <5>6. Ungated(k, lr, l1) /\ Neutral(k, lr, l1)
          <6>1. Le(G(r), G(p[m])) /\ G(p[m]) \in GV
            BY <5>2, <5>5, PathMono
          <6>. QED BY <6>1, <5>5, <4>0 DEF AmpleOK, Insensitive
        <5>7. En(k, lr, l1, G(r))
          <6>1. G(r) \in GV /\ G(p[m]) \in GV
            BY <5>5, <3>0
          <6>. QED BY <6>1, <5>5, <5>6, <4>0, UngatedAssumption
        <5>8. Step(k, r, l1) \in R
          BY <5>7, <4>0 DEF AmpleOK
        <5> DEFINE q == [i \in 0..(n-1) |-> IF i <= m THEN Step(k, p[i], l1) ELSE p[i+1]]
        <5>9. \A i \in 0..(n-1) : m <= i => q[i] = p[i+1]
          BY <5>2, <5>4
        <5>10. \A i \in 0..(n-1) : q[i] \in St
          BY <5>2, <4>0 DEF IsPath
        <5>11. \A i \in 0..(n-2) : Next(q[i], q[i+1])
          <6>. SUFFICES ASSUME NEW i \in 0..(n-2) PROVE Next(q[i], q[i+1])
            OBVIOUS
          <6>1. CASE i < m
            <7>1. q[i] = Step(k, p[i], l1) /\ q[i+1] = Step(k, p[i+1], l1)
              BY <6>1, <5>2
            <7>2. p[i] \in St /\ Comp(p[i], k) = lr /\ Next(p[i], p[i+1]) /\ ~KStep(k, p[i], p[i+1])
              BY <6>1, <5>2, <5>3 DEF IsPath
            <7>. QED BY <7>1, <7>2, <5>6, <4>0, LiftNext
          <6>2. CASE m <= i
            BY <6>2, <5>9 DEF IsPath
          <6>. QED BY <6>1, <6>2
        <5>12. IsPath(q, n-1)
          BY <5>10, <5>11 DEF IsPath
        <5>13. q[0] = Step(k, r, l1) /\ q[n-1] = p[n]
          <6>1. 0 <= m /\ 0 \in 0..(n-1) /\ n-1 \in 0..(n-1) /\ m <= n-1
            BY <3>3, <5>2
          <6>2. q[0] = Step(k, p[0], l1)
            BY <6>1
          <6>. QED BY <6>1, <6>2, <5>9
        <5>14. Goal(n-1, Step(k, r, l1))
          BY <5>8, <3>3
        <5>. QED BY <5>12, <5>13, <5>14 DEF Goal
      \* No k-step: prefix the path with an ample step; k's own state is
      \* matched by r.
      <4>2. CASE \A i \in 0..(n-1) : ~KStep(k, p[i], p[i+1])
        <5>1. \A i \in 0..n : Comp(p[i], k) = lr
          <6>1. \A i \in 0..n : p[i] \in St
            BY DEF IsPath
          <6>2. \A i \in 0..(n-1) : Next(p[i], p[i+1]) /\ ~KStep(k, p[i], p[i+1])
            BY <4>2 DEF IsPath
          <6>. QED BY <6>1, <6>2, <4>0, ConstK
        <5>2. PICK l1 \in Loc : En(k, lr, l1, G(r))
          BY <4>0 DEF AmpleOK
        <5>3. Step(k, r, l1) \in R /\ ord[Step(k, r, l1)] > ord[r]
          BY <5>2, <4>0 DEF AmpleOK
        <5>4. Neutral(k, lr, l1)
          <6>1. G(r) \in GV /\ Le(G(r), G(r))
            BY <3>0, SummaryOrder
          <6>. QED BY <6>1, <5>2, <4>0 DEF AmpleOK, Insensitive
        <5> DEFINE q == [i \in 0..n |-> Step(k, p[i], l1)]
        <5>5. IsPath(q, n)
          <6>1. \A i \in 0..n : q[i] \in St
            BY <4>0 DEF IsPath
          <6>2. ASSUME NEW i \in 0..(n-1) PROVE Next(q[i], q[i+1])
            <7>1. p[i] \in St /\ Comp(p[i], k) = lr /\ Next(p[i], p[i+1]) /\ ~KStep(k, p[i], p[i+1])
              BY <4>2, <5>1 DEF IsPath
            <7>. QED BY <7>1, <5>4, <4>0, LiftNext
          <6>. QED BY <6>1, <6>2 DEF IsPath
        <5>6. Goal(n, Step(k, r, l1))
          <6>1. N - ord[Step(k, r, l1)] \in 0..(e-1)
            BY <5>3, <3>0
          <6>. QED BY <6>1, <5>3
        <5>7. Covered(q[n])
          BY <5>5, <5>6 DEF Goal
        <5>8. p[n] \in St /\ Comp(p[n], k) = lr
          BY <5>1 DEF IsPath
        <5>9. G(q[n]) = G(p[n])
          BY <5>8, <5>4, <4>0, NeutralAssumption
        <5>10. ASSUME NEW j \in Key PROVE \E r2 \in R : Match(j, r2, p[n])
          <6>1. CASE j = k
            <7>1. Match(k, r, p[n])
              <8>1. Le(G(r), G(p[n]))
                BY PathMono
              <8>. QED BY <8>1, <5>8, <4>0 DEF AmpleOK, Match
            <7>. QED BY <6>1, <7>1
          <6>2. CASE j # k
            <7>1. PICK r2 \in R : Match(j, r2, q[n])
              BY <5>7 DEF Covered
            <7>2. Comp(q[n], j) = Comp(p[n], j)
              BY <6>2, <5>8, <4>0, StepFrame
            <7>. QED BY <7>1, <7>2, <5>9 DEF Match
          <6>. QED BY <6>1, <6>2
        <5>. QED BY <5>10 DEF Covered
      <4>. QED BY <4>1, <4>2
    <3>. QED BY <3>1, <3>2, <3>3
  <2>2. \A e \in Nat : Q(e)
    <3>. HIDE DEF Q
    <3> DEFINE SP(x) == \A y \in 0..x : Q(y)
    <3>1. SP(0)
      BY <2>1 DEF SP
    <3>2. \A x \in Nat : SP(x) => SP(x+1)
      BY <2>1 DEF SP
    <3>3. \A x \in Nat : SP(x)
      <4>. HIDE DEF SP
      <4>. QED BY <3>1, <3>2, NatInduction
    <3>. QED BY <3>3 DEF SP
  <2>. QED BY <2>2
<1>2. \A n \in Nat : P(n)
  <2>. HIDE DEF P
  <2> DEFINE SP(x) == \A y \in 0..x : P(y)
  <2>1. SP(0)
    BY <1>1 DEF SP
  <2>2. \A x \in Nat : SP(x) => SP(x+1)
    BY <1>1 DEF SP
  <2>3. \A x \in Nat : SP(x)
    <3>. HIDE DEF SP
    <3>. QED BY <2>1, <2>2, NatInduction
  <2>. QED BY <2>3 DEF SP
<1>. QED BY <1>2

-----------------------------------------------------------------------------
(* Every state the full checker reaches is covered by the explored states. *)
THEOREM Completeness == \A s : Reach(s) => Covered(s)
BY Main, ReducedGraph DEF Reach, Goal

(* Every explored state is reachable in the full graph.                    *)
THEOREM Soundness == \A r \in R : Reach(r)
<1> USE StateAxioms, ReducedGraph
<1> DEFINE P(x) == \A r \in R : ord[r] = x => Reach(r)
<1>1. \A x \in Nat : (\A y \in 0..(x-1) : P(y)) => P(x)
  <2>. SUFFICES ASSUME NEW x \in Nat, \A y \in 0..(x-1) : P(y),
                       NEW r \in R, ord[r] = x
                PROVE  Reach(r)
    OBVIOUS
  <2>1. CASE r = Init
    <3> DEFINE p == [i \in 0..0 |-> Init]
    <3>1. IsPath(p, 0) /\ p[0] = Init
      BY DEF IsPath
    <3>. QED BY <2>1, <3>1 DEF Reach
  <2>2. CASE r # Init
    <3>1. PICK pr \in R : ord[pr] < ord[r] /\ Next(pr, r)
      BY <2>2
    <3>2. Reach(pr)
      <4>1. ord[pr] \in 0..(x-1)
        BY <3>1
      <4>. QED BY <4>1
    <3>3. PICK n \in Nat : \E p : IsPath(p, n) /\ p[0] = Init /\ p[n] = pr
      BY <3>2 DEF Reach
    <3>5. PICK p : IsPath(p, n) /\ p[0] = Init /\ p[n] = pr
      BY <3>3
    <3> DEFINE p2 == [i \in 0..(n+1) |-> IF i <= n THEN p[i] ELSE r]
    <3>4. IsPath(p2, n+1) /\ p2[0] = Init /\ p2[n+1] = r
      BY <3>1, <3>5 DEF IsPath
    <3>. QED BY <3>4 DEF Reach
  <2>. QED BY <2>1, <2>2
<1>2. \A x \in Nat : P(x)
  <2>. HIDE DEF P
  <2> DEFINE SP(x) == \A y \in 0..x : P(y)
  <2>1. SP(0)
    BY <1>1 DEF SP
  <2>2. \A x \in Nat : SP(x) => SP(x+1)
    BY <1>1 DEF SP
  <2>3. \A x \in Nat : SP(x)
    <3>. HIDE DEF SP
    <3>. QED BY <2>1, <2>2, NatInduction
  <2>. QED BY <2>3 DEF SP
<1>. SUFFICES ASSUME NEW r \in R PROVE Reach(r)
  OBVIOUS
<1>3. ord[r] \in Nat
  OBVIOUS
<1>. QED BY <1>2, <1>3

LEMMA ReachSt == \A s : Reach(s) => s \in St
BY DEF Reach, IsPath

(* Corollary: a per-instance invariant violated in the full graph is       *)
(* violated at some explored state.                                        *)
THEOREM InvariantPreserved ==
  \A s : \A j \in Key : Reach(s) /\ Bad(j, Comp(s, j)) => \E r \in R : Bad(j, Comp(r, j))
BY Completeness DEF Covered, Match

(* Corollary: a failing step enabled in the full graph is enabled at some  *)
(* explored state, where Explore's failure check sees it.                  *)
THEOREM FailurePreserved ==
  \A s : \A j \in Key : Reach(s) /\ FailEn(j, Comp(s, j), G(s)) =>
                    \E r \in R : FailEn(j, Comp(r, j), G(r))
<1>. SUFFICES ASSUME NEW s, NEW j \in Key, Reach(s), FailEn(j, Comp(s, j), G(s))
              PROVE  \E r \in R : FailEn(j, Comp(r, j), G(r))
  OBVIOUS
<1>1. PICK r \in R : Match(j, r, s)
  BY Completeness DEF Covered
<1>2. r \in St /\ s \in St
  BY ReducedGraph, ReachSt
<1>3. G(r) \in GV /\ G(s) \in GV /\ Comp(s, j) \in Loc /\ Le(G(r), G(r))
  BY <1>2, StateAxioms, SummaryOrder
<1>. QED BY <1>1, <1>3, FailAssumption DEF Match

(* The reduced run reports a violation iff the full run would.             *)
THEOREM VerdictPreserved ==
  (\E s : Reach(s) /\ Violation(s)) <=> (\E r \in R : Violation(r))
BY InvariantPreserved, FailurePreserved, Soundness DEF Violation
=============================================================================
