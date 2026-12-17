--------------------------- MODULE SymmetryLiveness ---------------------------
(***************************************************************************)
(* Liveness on the symmetry quotient (OrgModelChecker.Explore.cs: the      *)
(* liveness check runs on the graph of explored representatives when       *)
(* symmetry reduction is on; SymmetricIds also scans temporal predicates). *)
(*                                                                         *)
(* The full state graph has edges <<u, l, v>> labelled by a fairness class *)
(* (Class) or an unfair label (optional inputs, lost ephemeral timers). A  *)
(* renaming p in Perm maps edges to edges with the same label (fairness    *)
(* classes are per handler, actor, agent and role, never per Id value) and *)
(* preserves the property P (Good).  The BFS explores representatives R,   *)
(* one per orbit; from a representative r every successor t gives a       *)
(* quotient edge r --l--> r2 to the representative r2 of t's orbit.        *)
(*                                                                         *)
(* TLA+ semantics, as TlaEmitter emits it: every step flips `stepParity`   *)
(* when the verify block has temporal properties, so every Next step is a  *)
(* non-stuttering step, even one that leaves the org state unchanged (a    *)
(* turn that consumes a message and re-emits an identical one).  A         *)
(* behaviour is therefore a state sequence x with a flag mv[i] saying      *)
(* whether step i is a Next step; ENABLED <<A_c>>_vars holds iff some c    *)
(* edge leaves the state (EnF), and step i is an <<A_c>>_vars step iff     *)
(* mv[i] and <<x[i], c, x[i+1]>> is an edge (TakenF).                      *)
(*                                                                         *)
(* THEOREM Lift: a weakly fair labelled walk of the quotient that never    *)
(*   satisfies P (what the BFS's fair-SCC witness describes) yields a      *)
(*   weakly fair behaviour of the full graph that never satisfies P.       *)
(* THEOREM Project: a weakly fair full behaviour that never satisfies P    *)
(*   yields a fair walk of the quotient that never satisfies P.            *)
(* LivenessVerdict.tla combines these with FairSccLiveness.  With          *)
(* Perm = {identity} the quotient is the full graph, so the same result    *)
(* covers the checker without symmetry reduction.                          *)
(***************************************************************************)
EXTENDS Naturals, NaturalsInduction, TLAPS

CONSTANTS S, InitSt, Label, Class, Edge, Good, Perm, R

Compose(f, g) == [x \in S |-> f[g[x]]]
IdS == [x \in S |-> x]

ASSUME Types ==
    /\ InitSt \in S
    /\ Class \subseteq Label
    /\ Edge \subseteq S \X Label \X S
    /\ Good \subseteq S
    /\ Perm \subseteq [S -> S]
    /\ R \subseteq S
    /\ InitSt \in R

ASSUME Group ==
    /\ IdS \in Perm
    /\ \A f, g \in Perm : Compose(f, g) \in Perm
    /\ \A f \in Perm : \E g \in Perm : \A x \in S : g[f[x]] = x

ASSUME Automorphism ==
    \A f \in Perm :
        /\ \A u, v \in S, l \in Label : <<u, l, v>> \in Edge => <<f[u], l, f[v]>> \in Edge
        /\ \A u \in S : u \in Good <=> f[u] \in Good

(* Every successor of an explored state has an explored representative.   *)
ASSUME Explored ==
    \A r \in R, l \in Label, t \in S :
        <<r, l, t>> \in Edge => \E r2 \in R, g \in Perm : r2 = g[t]

Orbit(x, y) == \E f \in Perm : y = f[x]

(* graph.Index keeps one state per fingerprint, i.e. per orbit.            *)
ASSUME UniqueRep == \A r1, r2 \in R : Orbit(r1, r2) => r1 = r2

QEdge(r, l, r2) == \E t \in S : <<r, l, t>> \in Edge /\ Orbit(t, r2)

EnF(c, u) == \E v \in S : <<u, c, v>> \in Edge
EnQ(c, r) == \E r2 \in R : QEdge(r, c, r2)

EventuallyAlways(P(_)) == \E i \in Nat : \A j \in Nat : j >= i => P(j)
InfinitelyOften(P(_)) == \A i \in Nat : \E j \in Nat : j >= i /\ P(j)
NeverGood(x) == \A i \in Nat : x[i] \notin Good

(* Full graph, TLA+ semantics. *)
BehF(x, mv) ==
    /\ x \in [Nat -> S] /\ mv \in [Nat -> BOOLEAN]
    /\ x[0] = InitSt
    /\ \A i \in Nat : /\ mv[i] => \E l \in Label : <<x[i], l, x[i + 1]>> \in Edge
                      /\ ~mv[i] => x[i + 1] = x[i]
TakenF(c, x, mv, i) == mv[i] /\ <<x[i], c, x[i + 1]>> \in Edge
FairF(x, mv) ==
    \A c \in Class :
        EventuallyAlways(LAMBDA j : EnF(c, x[j])) => InfinitelyOften(LAMBDA j : TakenF(c, x, mv, j))
ViolF == \E x, mv : BehF(x, mv) /\ FairF(x, mv) /\ NeverGood(x)

(* Quotient walks with one explicit label per step (the BFS's witness).    *)
BehQL(q, stut, cls) ==
    /\ q \in [Nat -> R] /\ stut \in [Nat -> BOOLEAN] /\ cls \in [Nat -> Label]
    /\ q[0] = InitSt
    /\ \A i \in Nat : /\ stut[i] => q[i + 1] = q[i]
                      /\ ~stut[i] => QEdge(q[i], cls[i], q[i + 1])
FairQL(q, stut, cls) ==
    \A c \in Class :
        EventuallyAlways(LAMBDA j : EnQ(c, q[j]))
            => InfinitelyOften(LAMBDA j : ~stut[j] /\ cls[j] = c)
ViolQL == \E q, stut, cls : BehQL(q, stut, cls) /\ FairQL(q, stut, cls) /\ NeverGood(q)

(* Quotient walks where a step counts for every class it realises.         *)
BehQP(q, mv) ==
    /\ q \in [Nat -> R] /\ mv \in [Nat -> BOOLEAN]
    /\ q[0] = InitSt
    /\ \A i \in Nat : /\ mv[i] => \E l \in Label : QEdge(q[i], l, q[i + 1])
                      /\ ~mv[i] => q[i + 1] = q[i]
FairQP(q, mv) ==
    \A c \in Class :
        EventuallyAlways(LAMBDA j : EnQ(c, q[j]))
            => InfinitelyOften(LAMBDA j : mv[j] /\ QEdge(q[j], c, q[j + 1]))
ViolQP == \E q, mv : BehQP(q, mv) /\ FairQP(q, mv) /\ NeverGood(q)
-----------------------------------------------------------------------------
LEMMA Inverse ==
    ASSUME NEW f \in Perm
    PROVE  \E g \in Perm : \A x \in S : g[f[x]] = x
  BY Group

LEMMA Injective ==
    ASSUME NEW f \in Perm, NEW x \in S, NEW y \in S, f[x] = f[y]
    PROVE  x = y
  BY Group

LEMMA PermType ==
    ASSUME NEW f \in Perm, NEW x \in S
    PROVE  f[x] \in S
  BY Types

LEMMA OrbitTrans ==
    ASSUME NEW x \in S, NEW y \in S, NEW z \in S, Orbit(x, y), Orbit(y, z)
    PROVE  Orbit(x, z)
  <1>1. PICK f \in Perm : y = f[x]
    BY DEF Orbit
  <1>2. PICK g \in Perm : z = g[y]
    BY DEF Orbit
  <1>3. Compose(g, f) \in Perm /\ Compose(g, f)[x] = z
    BY <1>1, <1>2, Group DEF Compose
  <1>. QED
    BY <1>3 DEF Orbit

LEMMA OrbitSym ==
    ASSUME NEW x \in S, NEW y \in S, Orbit(x, y)
    PROVE  Orbit(y, x)
  <1>1. PICK f \in Perm : y = f[x]
    BY DEF Orbit
  <1>2. PICK g \in Perm : \A z \in S : g[f[z]] = z
    BY Inverse
  <1>. QED
    BY <1>1, <1>2 DEF Orbit

LEMMA EnInvariant ==
    ASSUME NEW c \in Class, NEW u \in S, NEW f \in Perm
    PROVE  EnF(c, u) <=> EnF(c, f[u])
  <1>0. c \in Label
    BY Types
  <1>1. EnF(c, u) => EnF(c, f[u])
    <2>. SUFFICES ASSUME NEW v \in S, <<u, c, v>> \in Edge PROVE EnF(c, f[u])
      BY DEF EnF
    <2>1. <<f[u], c, f[v]>> \in Edge /\ f[v] \in S
      BY <1>0, Automorphism, PermType
    <2>. QED
      BY <2>1 DEF EnF
  <1>2. EnF(c, f[u]) => EnF(c, u)
    <2>. SUFFICES ASSUME NEW v \in S, <<f[u], c, v>> \in Edge PROVE EnF(c, u)
      BY DEF EnF
    <2>1. PICK g \in Perm : \A z \in S : g[f[z]] = z
      BY Inverse
    <2>2. f[u] \in S
      BY PermType
    <2>3. <<g[f[u]], c, g[v]>> \in Edge /\ g[v] \in S
      BY <1>0, <2>2, Automorphism, PermType
    <2>. QED
      BY <2>1, <2>3 DEF EnF
  <1>. QED
    BY <1>1, <1>2

LEMMA EnQuotient ==
    ASSUME NEW c \in Class, NEW r \in R
    PROVE  EnQ(c, r) <=> EnF(c, r)
  <1>0. c \in Label /\ r \in S
    BY Types
  <1>2. EnQ(c, r) => EnF(c, r)
    BY DEF EnQ, QEdge, EnF
  <1>3. EnF(c, r) => EnQ(c, r)
    <2>. SUFFICES ASSUME NEW v \in S, <<r, c, v>> \in Edge PROVE EnQ(c, r)
      BY DEF EnF
    <2>1. PICK r2 \in R, g \in Perm : r2 = g[v]
      BY <1>0, Explored
    <2>. QED
      BY <2>1 DEF EnQ, QEdge, Orbit
  <1>. QED
    BY <1>2, <1>3

LEMMA GoodInvariant ==
    ASSUME NEW u \in S, NEW f \in Perm
    PROVE  u \in Good <=> f[u] \in Good
  BY Automorphism

LEMMA OrbitPreserves ==
    ASSUME NEW u \in S, NEW w \in S, Orbit(u, w)
    PROVE  /\ \A c \in Class : EnF(c, u) <=> EnF(c, w)
           /\ u \in Good <=> w \in Good
  BY EnInvariant, GoodInvariant DEF Orbit

-----------------------------------------------------------------------------
(* Lift: rebuild the full behaviour step by step, carrying the renaming    *)
(* F[i] with x[i] = F[i][q[i]].                                            *)
THEOREM Lift == ViolQL => ViolF
  <1>. SUFFICES ASSUME NEW q, NEW stut, NEW cls,
                       BehQL(q, stut, cls), FairQL(q, stut, cls), NeverGood(q)
                PROVE  ViolF
    BY DEF ViolQL
  <1>. DEFINE T(i) == CHOOSE t \in S : <<q[i], cls[i], t>> \in Edge /\ Orbit(t, q[i + 1])
              G(i) == CHOOSE g \in Perm : q[i + 1] = g[T(i)]
              H(i) == CHOOSE h \in Perm : \A y \in S : h[G(i)[y]] = y
              Def(f, n) == IF stut[n - 1] THEN f ELSE Compose(f, H(n - 1))
  <1>1. \A i \in Nat : q[i] \in S /\ q[i] \in R /\ cls[i] \in Label
    BY Types DEF BehQL
  <1>2. \A i \in Nat : ~stut[i] =>
               /\ T(i) \in S
               /\ <<q[i], cls[i], T(i)>> \in Edge
               /\ H(i) \in Perm
               /\ H(i)[q[i + 1]] = T(i)
    <2>. SUFFICES ASSUME NEW i \in Nat, ~stut[i] PROVE
               /\ T(i) \in S
               /\ <<q[i], cls[i], T(i)>> \in Edge
               /\ H(i) \in Perm
               /\ H(i)[q[i + 1]] = T(i)
      OBVIOUS
    <2>1. \E t \in S : <<q[i], cls[i], t>> \in Edge /\ Orbit(t, q[i + 1])
      BY DEF BehQL, QEdge
    <2>2. T(i) \in S /\ <<q[i], cls[i], T(i)>> \in Edge /\ Orbit(T(i), q[i + 1])
      BY <2>1
    <2>3. G(i) \in Perm /\ q[i + 1] = G(i)[T(i)]
      BY <2>2 DEF Orbit
    <2>4. H(i) \in Perm /\ \A y \in S : H(i)[G(i)[y]] = y
      BY <2>3, Inverse
    <2>. QED
      BY <2>2, <2>3, <2>4
  <1>. HIDE DEF T, G, H
  <1>3. PICK F : F = [i \in Nat |-> IF i = 0 THEN IdS ELSE Def(F[i - 1], i)]
    <2>. HIDE DEF Def
    <2>1. NatInductiveDefConclusion(CHOOSE g : g = [i \in Nat |-> IF i = 0 THEN IdS ELSE Def(g[i - 1], i)], IdS, Def)
      BY NatInductiveDef DEF NatInductiveDefHypothesis
    <2>. QED
      BY <2>1 DEF NatInductiveDefConclusion
  <1>4. F[0] = IdS /\ \A i \in Nat : F[i + 1] = Def(F[i], i + 1)
    BY <1>3
  <1>5. \A i \in Nat : F[i] \in Perm
    <2>. DEFINE P(i) == F[i] \in Perm
    <2>1. P(0)
      BY <1>4, Group
    <2>2. ASSUME NEW i \in Nat, P(i) PROVE P(i + 1)
      <3>1. CASE stut[i]
        BY <2>2, <3>1, <1>4
      <3>2. CASE ~stut[i]
        <4>1. F[i + 1] = Compose(F[i], H(i))
          BY <3>2, <1>4
        <4>. QED
          BY <4>1, <2>2, <3>2, <1>2, Group
      <3>. QED
        BY <3>1, <3>2
    <2>. QED
      BY <2>1, <2>2, NatInduction
  <1>. DEFINE x == [i \in Nat |-> F[i][q[i]]]
              mv == [i \in Nat |-> ~stut[i]]
  <1>6. x \in [Nat -> S] /\ mv \in [Nat -> BOOLEAN]
    BY <1>1, <1>5, PermType
  <1>7. ASSUME NEW i \in Nat
        PROVE  /\ stut[i] => x[i + 1] = x[i]
               /\ ~stut[i] => <<x[i], cls[i], x[i + 1]>> \in Edge
    <2>1. CASE stut[i]
      <3>1. F[i + 1] = F[i] /\ q[i + 1] = q[i]
        BY <2>1, <1>4 DEF BehQL
      <3>. QED
        BY <2>1, <3>1
    <2>2. CASE ~stut[i]
      <3>1. F[i + 1] = Compose(F[i], H(i))
        BY <2>2, <1>4
      <3>2. F[i] \in Perm /\ T(i) \in S /\ H(i)[q[i + 1]] = T(i) /\ q[i] \in S /\ q[i + 1] \in S
        BY <1>5, <1>2, <2>2, <1>1
      <3>3. x[i + 1] = F[i][T(i)]
        BY <3>1, <3>2 DEF Compose
      <3>4. <<F[i][q[i]], cls[i], F[i][T(i)]>> \in Edge
        BY <3>2, <1>1, <1>2, <2>2, Automorphism
      <3>. QED
        BY <2>2, <3>3, <3>4
    <2>. QED
      BY <2>1, <2>2
  <1>8. BehF(x, mv)
    <2>1. x[0] = InitSt
      BY <1>4, Types DEF BehQL, IdS
    <2>. QED
      BY <1>1, <1>6, <1>7, <2>1 DEF BehF
  <1>9. \A i \in Nat : \A c \in Class : EnF(c, x[i]) <=> EnQ(c, q[i])
    BY <1>1, <1>5, EnInvariant, EnQuotient
  <1>10. FairF(x, mv)
    <2>. SUFFICES ASSUME NEW c \in Class, EventuallyAlways(LAMBDA j : EnF(c, x[j]))
                  PROVE  InfinitelyOften(LAMBDA j : TakenF(c, x, mv, j))
      BY DEF FairF
    <2>1. EventuallyAlways(LAMBDA j : EnQ(c, q[j]))
      BY <1>9 DEF EventuallyAlways
    <2>2. InfinitelyOften(LAMBDA j : ~stut[j] /\ cls[j] = c)
      BY <2>1 DEF FairQL
    <2>3. \A j \in Nat : (~stut[j] /\ cls[j] = c) => TakenF(c, x, mv, j)
      BY <1>7 DEF TakenF
    <2>. QED
      BY <2>2, <2>3 DEF InfinitelyOften
  <1>11. NeverGood(x)
    BY <1>1, <1>5, GoodInvariant DEF NeverGood
  <1>. QED
    BY <1>8, <1>10, <1>11 DEF ViolF

-----------------------------------------------------------------------------
(* Project: map every state to its explored representative.                *)
THEOREM Project == ViolF => ViolQP
  <1>. SUFFICES ASSUME NEW x, NEW mv, BehF(x, mv), FairF(x, mv), NeverGood(x) PROVE ViolQP
    BY DEF ViolF
  <1>1. \A i \in Nat : x[i] \in S
    BY DEF BehF
  <1>2. \A i \in Nat : \E r \in R : Orbit(x[i], r)
    <2>. DEFINE P(i) == \E r \in R : Orbit(x[i], r)
    <2>1. P(0)
      BY Types, Group DEF BehF, Orbit, IdS
    <2>2. ASSUME NEW i \in Nat, P(i) PROVE P(i + 1)
      <3>1. PICK r \in R : Orbit(x[i], r)
        BY <2>2
      <3>2. PICK g \in Perm : r = g[x[i]]
        BY <3>1 DEF Orbit
      <3>3. CASE ~mv[i]
        BY <3>1, <3>3 DEF BehF
      <3>4. CASE mv[i]
        <4>1. PICK l \in Label : <<x[i], l, x[i + 1]>> \in Edge
          BY <3>4 DEF BehF
        <4>2. <<r, l, g[x[i + 1]]>> \in Edge /\ g[x[i + 1]] \in S
          BY <4>1, <3>2, <1>1, Automorphism, PermType
        <4>3. PICK r2 \in R, h \in Perm : r2 = h[g[x[i + 1]]]
          BY <4>2, <3>1, Types, Explored
        <4>4. Orbit(x[i + 1], g[x[i + 1]]) /\ Orbit(g[x[i + 1]], r2)
          BY <4>3 DEF Orbit
        <4>5. x[i + 1] \in S /\ r2 \in S
          BY <1>1, Types
        <4>6. Orbit(x[i + 1], r2)
          BY <4>2, <4>4, <4>5, OrbitTrans
        <4>. QED
          BY <4>3, <4>6
      <3>. QED
        BY <3>3, <3>4
    <2>. QED
      BY <2>1, <2>2, NatInduction
  <1>. DEFINE Rep(u) == CHOOSE r \in R : Orbit(u, r)
              q == [i \in Nat |-> Rep(x[i])]
  <1>3. \A i \in Nat : q[i] \in R /\ q[i] \in S /\ Orbit(x[i], q[i])
    BY <1>2, Types
  <1>4. ASSUME NEW i \in Nat, NEW l \in Label, <<x[i], l, x[i + 1]>> \in Edge
        PROVE  QEdge(q[i], l, q[i + 1])
    <2>1. PICK g \in Perm : q[i] = g[x[i]]
      BY <1>3 DEF Orbit
    <2>2. <<q[i], l, g[x[i + 1]]>> \in Edge /\ g[x[i + 1]] \in S
      BY <2>1, <1>1, <1>4, Automorphism, PermType
    <2>3. Orbit(g[x[i + 1]], x[i + 1])
      BY <2>2, <1>1, OrbitSym DEF Orbit
    <2>4. Orbit(g[x[i + 1]], q[i + 1])
      BY <2>2, <2>3, <1>1, <1>3, OrbitTrans
    <2>. QED
      BY <2>2, <2>4 DEF QEdge
  <1>5. BehQP(q, mv)
    <2>1. q[0] = InitSt
      <3>1. Orbit(InitSt, InitSt)
        BY Types, Group DEF Orbit, IdS
      <3>2. Rep(InitSt) \in R /\ Orbit(InitSt, Rep(InitSt))
        BY <3>1, Types
      <3>. QED
        BY <3>2, Types, UniqueRep DEF BehF
    <2>2. ASSUME NEW i \in Nat
          PROVE  /\ mv[i] => \E l \in Label : QEdge(q[i], l, q[i + 1])
                 /\ ~mv[i] => q[i + 1] = q[i]
      <3>1. ASSUME mv[i] PROVE \E l \in Label : QEdge(q[i], l, q[i + 1])
        <4>1. PICK l \in Label : <<x[i], l, x[i + 1]>> \in Edge
          BY <3>1 DEF BehF
        <4>. QED
          BY <4>1, <1>4
      <3>2. ASSUME ~mv[i] PROVE q[i + 1] = q[i]
        <4>1. x[i + 1] = x[i]
          BY <3>2 DEF BehF
        <4>. QED
          BY <4>1
      <3>. QED
        BY <3>1, <3>2
    <2>. QED
      BY <1>3, <2>1, <2>2 DEF BehQP, BehF
  <1>6. \A i \in Nat, c \in Class : EnQ(c, q[i]) <=> EnF(c, x[i])
    BY <1>1, <1>3, EnQuotient, OrbitPreserves
  <1>7. FairQP(q, mv)
    <2>. SUFFICES ASSUME NEW c \in Class, EventuallyAlways(LAMBDA j : EnQ(c, q[j]))
                  PROVE  InfinitelyOften(LAMBDA j : mv[j] /\ QEdge(q[j], c, q[j + 1]))
      BY DEF FairQP
    <2>1. EventuallyAlways(LAMBDA j : EnF(c, x[j]))
      BY <1>6 DEF EventuallyAlways
    <2>2. InfinitelyOften(LAMBDA j : TakenF(c, x, mv, j))
      BY <2>1 DEF FairF
    <2>3. \A j \in Nat : TakenF(c, x, mv, j) => mv[j] /\ QEdge(q[j], c, q[j + 1])
      BY <1>4, Types DEF TakenF
    <2>. QED
      BY <2>2, <2>3 DEF InfinitelyOften
  <1>8. NeverGood(q)
    BY <1>1, <1>3, OrbitPreserves DEF NeverGood
  <1>. QED
    BY <1>5, <1>7, <1>8 DEF ViolQP
=============================================================================