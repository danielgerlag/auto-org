---------------------------- MODULE SymmetrySafety ----------------------------
(***************************************************************************)
(* Soundness of symmetry reduction for safety verdicts in the BFS checker  *)
(* (src/core/AutoOrg.Verify/OrgModelChecker.Reductions.cs, SymmetricIds;   *)
(* OrgModelChecker.Explore.cs, Fingerprint).                               *)
(*                                                                         *)
(* When the verify bound `Id` lists 2..5 interchangeable values, the       *)
(* checker fingerprints every state as the least hash of its renderings    *)
(* under all permutations of those values and explores one state per      *)
(* fingerprint.  Abstractly: Perm is the set of renamings, closed under    *)
(* composition (all permutations of a finite set); R is the set of        *)
(* explored states.  Each explored state is a genuine reachable state;     *)
(* every successor t of an explored state has an explored state in its     *)
(* orbit (its fingerprint is in graph.Index; equal fingerprints mean equal *)
(* orbits, assuming no 128-bit hash collision and an injective rendering). *)
(*                                                                         *)
(* SymmetricIds establishes, by syntactic checks, that every renaming is   *)
(* an automorphism of the transition relation and preserves invariants and *)
(* failures: no literal, enum, role, judge option, bound or derived domain *)
(* names only some of the values, no operation observes more than string   *)
(* equality (values have equal length, are not numbers or booleans, and    *)
(* only value-preserving builtins appear).  That step is trusted here and  *)
(* stated as the assumption Automorphism.                                  *)
(*                                                                         *)
(* THEOREM Completeness: every reachable state has a renaming in R.        *)
(* Hence every reachable invariant violation or failing step has an        *)
(* explored counterpart, and a PASS on the reduced graph is a PASS on the  *)
(* full graph.  Counterexamples are sound because R contains only          *)
(* reachable states.                                                       *)
(***************************************************************************)
EXTENDS TLAPS

CONSTANTS
    S,          \* states
    InitSt,     \* the initial state
    Step,       \* transition relation, a set of pairs
    Fail,       \* failing transitions (contract violations, mailbox limit, ...)
    Bad,        \* states violating some invariant
    Perm,       \* renamings of the interchangeable Id values
    R           \* states the reduced BFS explored

Compose(f, g) == [x \in S |-> f[g[x]]]

ASSUME Types ==
    /\ InitSt \in S
    /\ Step \subseteq S \X S
    /\ Fail \subseteq S \X S
    /\ Bad \subseteq S
    /\ Perm \subseteq [S -> S]
    /\ R \subseteq S

ASSUME Group ==
    /\ [x \in S |-> x] \in Perm
    /\ \A f, g \in Perm : Compose(f, g) \in Perm

ASSUME Automorphism ==
    \A p \in Perm :
        /\ \A st \in Step : <<p[st[1]], p[st[2]]>> \in Step
        /\ \A st \in Fail : <<p[st[1]], p[st[2]]>> \in Fail
        /\ \A s \in Bad : p[s] \in Bad

ASSUME Explored ==
    /\ InitSt \in R
    /\ \A r \in R, t \in S : <<r, t>> \in Step => \E q \in R, p \in Perm : q = p[t]

VARIABLE x

Init == x = InitSt
Next == <<x, x'>> \in Step
Spec == Init /\ [][Next]_x

Represented == x \in S /\ \E q \in R, p \in Perm : q = p[x]

LEMMA InitRepresented == Init => Represented
  BY Types, Group, Explored DEF Init, Represented

LEMMA StepRepresented == Represented /\ [Next]_x => Represented'
  <1>. SUFFICES ASSUME Represented, [Next]_x PROVE Represented'
    OBVIOUS
  <1>1. CASE UNCHANGED x
    BY <1>1 DEF Represented
  <1>2. CASE Next
    <2>1. PICK q \in R, p \in Perm : q = p[x]
      BY DEF Represented
    <2>2. x' \in S /\ <<q, p[x']>> \in Step
      BY <1>2, <2>1, Automorphism, Types DEF Next
    <2>3. p[x'] \in S
      BY <2>2, Types
    <2>4. PICK q2 \in R, p2 \in Perm : q2 = p2[p[x']]
      BY <2>2, <2>3, Explored
    <2>5. Compose(p2, p) \in Perm /\ Compose(p2, p)[x'] = q2
      BY <2>2, <2>4, Group DEF Compose
    <2>. QED
      BY <2>2, <2>5 DEF Represented
  <1>. QED
    BY <1>1, <1>2

THEOREM Completeness == Spec => []Represented
  BY InitRepresented, StepRepresented, PTL DEF Spec

(* An invariant that holds on every explored state holds on every          *)
(* reachable state.                                                        *)
LEMMA RepresentedNotBad == Represented /\ R \cap Bad = {} => x \notin Bad
  <1>. SUFFICES ASSUME Represented, R \cap Bad = {}, x \in Bad PROVE FALSE
    OBVIOUS
  <1>1. PICK q \in R, p \in Perm : q = p[x]
    BY DEF Represented
  <1>. QED
    BY <1>1, Automorphism

THEOREM NoMissedViolation ==
    ASSUME R \cap Bad = {} PROVE Spec => [](x \notin Bad)
  <1>1. Represented => x \notin Bad
    BY RepresentedNotBad
  <1>. QED
    BY <1>1, Completeness, PTL

(* A failing step from any reachable state has a failing counterpart from  *)
(* an explored state, so the BFS (which checks failures on every successor *)
(* of every explored state) reports it.                                    *)
LEMMA RepresentedNoFail ==
    Represented /\ (\A q \in R, t \in S : <<q, t>> \notin Fail)
        => \A t \in S : <<x, t>> \notin Fail
  <1>. SUFFICES ASSUME Represented, \A q \in R, t \in S : <<q, t>> \notin Fail,
                       NEW t \in S, <<x, t>> \in Fail
                PROVE  FALSE
    OBVIOUS
  <1>1. PICK q \in R, p \in Perm : q = p[x]
    BY DEF Represented
  <1>2. <<q, p[t]>> \in Fail /\ p[t] \in S
    BY <1>1, Automorphism, Types
  <1>. QED
    BY <1>2

THEOREM NoMissedFailure ==
    ASSUME \A q \in R, t \in S : <<q, t>> \notin Fail
    PROVE  Spec => [](\A t \in S : <<x, t>> \notin Fail)
  <1>1. Represented => \A t \in S : <<x, t>> \notin Fail
    BY RepresentedNoFail
  <1>. QED
    BY <1>1, Completeness, PTL
=============================================================================
