--------------------------- MODULE SymmetryLiveness ---------------------------
(***************************************************************************)
(* Liveness on the symmetry quotient (OrgModelChecker.Explore.cs: the      *)
(* liveness check runs on the graph of explored representatives when       *)
(* symmetry reduction is on; SymmetricIds also scans temporal predicates). *)
(*                                                                         *)
(* The full state graph has edges <<u, c, v>> labelled by fairness class   *)
(* c.  A renaming p in Perm maps edges to edges of the same class (the     *)
(* fairness classes are per handler, actor, agent and role, never per Id   *)
(* value) and preserves the property P (Good).  The BFS explores           *)
(* representatives R; from a representative r, every successor t gives a   *)
(* quotient edge r --c--> r2 to the representative r2 of t's orbit, and    *)
(* the edge is real (a non-stuttering step) iff t # r.  Note a real        *)
(* quotient edge may be a self-loop (t = p[r] # r).                        *)
(*                                                                         *)
(* EnF / TakenF / FairF are TLA+'s WF_vars over the full graph: a class is *)
(* enabled if it has a non-stuttering step, and a step counts for every    *)
(* class whose action it satisfies.                                        *)
(*                                                                         *)
(* THEOREM Lift: a weakly fair labelled walk of the quotient that never    *)
(*   satisfies P (what the BFS's fair-SCC witness describes) yields a      *)
(*   weakly fair behaviour of the full graph that never satisfies P.       *)
(* THEOREM Project: a weakly fair full behaviour that never satisfies P    *)
(*   yields a (pair-)fair walk of the quotient that never satisfies P.     *)
(* With FairSccLiveness applied to the quotient's flagged graph, the BFS   *)
(* liveness verdict under symmetry equals TLA+'s.                          *)
(***************************************************************************)
EXTENDS Naturals, NaturalsInduction, TLAPS

CONSTANTS S, InitSt, Class, Edge, Good, Perm, R

Compose(f, g) == [x \in S |-> f[g[x]]]
IdS == [x \in S |-> x]

ASSUME Types ==
    /\ InitSt \in S
    /\ Edge \subseteq S \X Class \X S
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
        /\ \A u, v \in S, c \in Class : <<u, c, v>> \in Edge => <<f[u], c, f[v]>> \in Edge
        /\ \A u \in S : u \in Good <=> f[u] \in Good

(* Every successor of an explored state has an explored representative.   *)
ASSUME Explored ==
    \A r \in R, c \in Class, t \in S :
        <<r, c, t>> \in Edge => \E r2 \in R, g \in Perm : r2 = g[t]

Orbit(x, y) == \E f \in Perm : y = f[x]

(* graph.Index keeps one state per fingerprint, i.e. per orbit.            *)
ASSUME UniqueRep == \A r1, r2 \in R : Orbit(r1, r2) => r1 = r2

QEdge(r, c, r2, real) ==
    \E t \in S : <<r, c, t>> \in Edge /\ Orbit(t, r2) /\ (real <=> t # r)

EnF(c, u) == \E v \in S : <<u, c, v>> \in Edge /\ v # u
EnQ(c, r) == \E r2 \in R : QEdge(r, c, r2, TRUE)

EventuallyAlways(P(_)) == \E i \in Nat : \A j \in Nat : j >= i => P(j)
InfinitelyOften(P(_)) == \A i \in Nat : \E j \in Nat : j >= i /\ P(j)

(* Full graph, TLA+ semantics. *)
BehF(x) ==
    /\ x \in [Nat -> S]
    /\ x[0] = InitSt
    /\ \A i \in Nat : x[i + 1] = x[i] \/ \E c \in Class : <<x[i], c, x[i + 1]>> \in Edge
TakenF(c, x, i) == <<x[i], c, x[i + 1]>> \in Edge /\ x[i + 1] # x[i]
FairF(x) ==
    \A c \in Class :
        EventuallyAlways(LAMBDA j : EnF(c, x[j])) => InfinitelyOften(LAMBDA j : TakenF(c, x, j))
NeverGood(x) == \A i \in Nat : x[i] \notin Good
ViolF == \E x : BehF(x) /\ FairF(x) /\ NeverGood(x)

(* Quotient walks with one explicit label per step (the BFS's witness).    *)
BehQL(q, stut, cls, real) ==
    /\ q \in [Nat -> R] /\ stut \in [Nat -> BOOLEAN]
    /\ cls \in [Nat -> Class] /\ real \in [Nat -> BOOLEAN]
    /\ q[0] = InitSt
    /\ \A i \in Nat :
          /\ stut[i] => q[i + 1] = q[i]
          /\ ~stut[i] => QEdge(q[i], cls[i], q[i + 1], real[i])
FairQL(q, stut, cls, real) ==
    \A c \in Class :
        EventuallyAlways(LAMBDA j : EnQ(c, q[j]))
            => InfinitelyOften(LAMBDA j : ~stut[j] /\ cls[j] = c /\ real[j])
ViolQL == \E q, stut, cls, real : BehQL(q, stut, cls, real) /\ FairQL(q, stut, cls, real) /\ NeverGood(q)

(* Quotient walks where a step counts for every class it realises.         *)
BehQP(q) ==
    /\ q \in [Nat -> R]
    /\ q[0] = InitSt
    /\ \A i \in Nat : q[i + 1] = q[i] \/ \E c \in Class, b \in BOOLEAN : QEdge(q[i], c, q[i + 1], b)
FairQP(q) ==
    \A c \in Class :
        EventuallyAlways(LAMBDA j : EnQ(c, q[j]))
            => InfinitelyOften(LAMBDA j : QEdge(q[j], c, q[j + 1], TRUE))
ViolQP == \E q : BehQP(q) /\ FairQP(q) /\ NeverGood(q)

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
  <1>1. EnF(c, u) => EnF(c, f[u])
    <2>. SUFFICES ASSUME NEW v \in S, <<u, c, v>> \in Edge, v # u PROVE EnF(c, f[u])
      BY DEF EnF
    <2>1. <<f[u], c, f[v]>> \in Edge /\ f[v] \in S /\ f[v] # f[u]
      BY Automorphism, PermType, Injective
    <2>. QED
      BY <2>1 DEF EnF
  <1>2. EnF(c, f[u]) => EnF(c, u)
    <2>. SUFFICES ASSUME NEW v \in S, <<f[u], c, v>> \in Edge, v # f[u] PROVE EnF(c, u)
      BY DEF EnF
    <2>1. PICK g \in Perm : \A z \in S : g[f[z]] = z
      BY Inverse
    <2>2. f[u] \in S
      BY PermType
    <2>3. <<g[f[u]], c, g[v]>> \in Edge /\ g[v] \in S
      BY <2>2, Automorphism, PermType
    <2>4. g[v] # u
      BY <2>1, <2>2, Injective
    <2>. QED
      BY <2>1, <2>3, <2>4 DEF EnF
  <1>. QED
    BY <1>1, <1>2

LEMMA EnQuotient ==
    ASSUME NEW c \in Class, NEW r \in R
    PROVE  EnQ(c, r) <=> EnF(c, r)
  <1>1. r \in S
    BY Types
  <1>2. EnQ(c, r) => EnF(c, r)
    BY DEF EnQ, QEdge, EnF
  <1>3. EnF(c, r) => EnQ(c, r)
    <2>. SUFFICES ASSUME NEW v \in S, <<r, c, v>> \in Edge, v # r PROVE EnQ(c, r)
      BY DEF EnF
    <2>1. PICK r2 \in R, g \in Perm : r2 = g[v]
      BY Explored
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
  <1>. SUFFICES ASSUME NEW q, NEW stut, NEW cls, NEW real,
                       BehQL(q, stut, cls, real), FairQL(q, stut, cls, real), NeverGood(q)
                PROVE  ViolF
    BY DEF ViolQL
  <1>. DEFINE T(i) == CHOOSE t \in S : <<q[i], cls[i], t>> \in Edge /\ Orbit(t, q[i + 1]) /\ (real[i] <=> t # q[i])
              G(i) == CHOOSE g \in Perm : q[i + 1] = g[T(i)]
              H(i) == CHOOSE h \in Perm : \A y \in S : h[G(i)[y]] = y
              Def(f, n) == IF stut[n - 1] THEN f ELSE Compose(f, H(n - 1))
  <1>1. \A i \in Nat : q[i] \in S /\ q[i] \in R
    BY Types DEF BehQL
  <1>2. \A i \in Nat : ~stut[i] =>
               /\ T(i) \in S
               /\ <<q[i], cls[i], T(i)>> \in Edge
               /\ (real[i] <=> T(i) # q[i])
               /\ H(i) \in Perm
               /\ H(i)[q[i + 1]] = T(i)
    <2>. SUFFICES ASSUME NEW i \in Nat, ~stut[i] PROVE
               /\ T(i) \in S
               /\ <<q[i], cls[i], T(i)>> \in Edge
               /\ (real[i] <=> T(i) # q[i])
               /\ H(i) \in Perm
               /\ H(i)[q[i + 1]] = T(i)
      OBVIOUS
    <2>1. \E t \in S : <<q[i], cls[i], t>> \in Edge /\ Orbit(t, q[i + 1]) /\ (real[i] <=> t # q[i])
      BY DEF BehQL, QEdge
    <2>2. T(i) \in S /\ <<q[i], cls[i], T(i)>> \in Edge /\ Orbit(T(i), q[i + 1]) /\ (real[i] <=> T(i) # q[i])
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
  <1>6. x \in [Nat -> S]
    BY <1>1, <1>5, PermType
  <1>7. ASSUME NEW i \in Nat
        PROVE  /\ stut[i] => x[i + 1] = x[i]
               /\ ~stut[i] => /\ <<x[i], cls[i], x[i + 1]>> \in Edge
                              /\ (real[i] <=> x[i + 1] # x[i])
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
        <4>1. cls[i] \in Class
          BY DEF BehQL
        <4>. QED
          BY <3>2, <4>1, <1>2, <2>2, Automorphism
      <3>5. (real[i] <=> F[i][T(i)] # F[i][q[i]])
        BY <3>2, <1>2, <2>2, Injective
      <3>. QED
        BY <2>2, <3>3, <3>4, <3>5
    <2>. QED
      BY <2>1, <2>2
  <1>8. BehF(x)
    <2>1. x[0] = InitSt
      BY <1>4, Types DEF BehQL, IdS
    <2>2. ASSUME NEW i \in Nat
          PROVE  x[i + 1] = x[i] \/ \E c \in Class : <<x[i], c, x[i + 1]>> \in Edge
      BY <1>7 DEF BehQL
    <2>. QED
      BY <1>6, <2>1, <2>2 DEF BehF
  <1>9. \A i \in Nat : \A c \in Class : EnF(c, x[i]) <=> EnQ(c, q[i])
    BY <1>1, <1>5, EnInvariant, EnQuotient
  <1>10. FairF(x)
    <2>. SUFFICES ASSUME NEW c \in Class, EventuallyAlways(LAMBDA j : EnF(c, x[j]))
                  PROVE  InfinitelyOften(LAMBDA j : TakenF(c, x, j))
      BY DEF FairF
    <2>1. EventuallyAlways(LAMBDA j : EnQ(c, q[j]))
      BY <1>9 DEF EventuallyAlways
    <2>2. InfinitelyOften(LAMBDA j : ~stut[j] /\ cls[j] = c /\ real[j])
      BY <2>1 DEF FairQL
    <2>3. \A j \in Nat : (~stut[j] /\ cls[j] = c /\ real[j]) => TakenF(c, x, j)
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
  <1>. SUFFICES ASSUME NEW x, BehF(x), FairF(x), NeverGood(x) PROVE ViolQP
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
      <3>3. CASE x[i + 1] = x[i]
        BY <3>1, <3>3
      <3>4. CASE \E c \in Class : <<x[i], c, x[i + 1]>> \in Edge
        <4>1. PICK c \in Class : <<x[i], c, x[i + 1]>> \in Edge
          BY <3>4
        <4>2. <<r, c, g[x[i + 1]]>> \in Edge /\ g[x[i + 1]] \in S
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
        BY <3>3, <3>4 DEF BehF
    <2>. QED
      BY <2>1, <2>2, NatInduction
  <1>. DEFINE Rep(u) == CHOOSE r \in R : Orbit(u, r)
              q == [i \in Nat |-> Rep(x[i])]
  <1>3. \A i \in Nat : q[i] \in R /\ q[i] \in S /\ Orbit(x[i], q[i])
    BY <1>2, Types
  <1>4. ASSUME NEW i \in Nat, NEW c \in Class, <<x[i], c, x[i + 1]>> \in Edge
        PROVE  QEdge(q[i], c, q[i + 1], x[i + 1] # x[i])
    <2>1. PICK g \in Perm : q[i] = g[x[i]]
      BY <1>3 DEF Orbit
    <2>2. <<q[i], c, g[x[i + 1]]>> \in Edge /\ g[x[i + 1]] \in S
      BY <2>1, <1>1, <1>4, Automorphism, PermType
    <2>3. Orbit(g[x[i + 1]], x[i + 1])
      BY <2>2, <1>1, OrbitSym DEF Orbit
    <2>4. Orbit(g[x[i + 1]], q[i + 1])
      BY <2>2, <2>3, <1>1, <1>3, OrbitTrans
    <2>5. (g[x[i + 1]] # q[i]) <=> (x[i + 1] # x[i])
      BY <2>1, <1>1, Injective
    <2>. QED
      BY <2>2, <2>4, <2>5 DEF QEdge
  <1>5. BehQP(q)
    <2>1. q[0] = InitSt
      <3>1. Orbit(InitSt, InitSt)
        BY Types, Group DEF Orbit, IdS
      <3>2. Rep(InitSt) \in R /\ Orbit(InitSt, Rep(InitSt))
        BY <3>1, Types
      <3>. QED
        BY <3>2, Types, UniqueRep DEF BehF
    <2>2. ASSUME NEW i \in Nat
          PROVE  q[i + 1] = q[i] \/ \E c \in Class, b \in BOOLEAN : QEdge(q[i], c, q[i + 1], b)
      <3>1. CASE x[i + 1] = x[i]
        BY <3>1
      <3>2. CASE \E c \in Class : <<x[i], c, x[i + 1]>> \in Edge
        BY <3>2, <1>4
      <3>. QED
        BY <3>1, <3>2 DEF BehF
    <2>. QED
      BY <1>3, <2>1, <2>2 DEF BehQP
  <1>6. \A i \in Nat, c \in Class : EnQ(c, q[i]) <=> EnF(c, x[i])
    BY <1>1, <1>3, EnQuotient, OrbitPreserves
  <1>7. FairQP(q)
    <2>. SUFFICES ASSUME NEW c \in Class, EventuallyAlways(LAMBDA j : EnQ(c, q[j]))
                  PROVE  InfinitelyOften(LAMBDA j : QEdge(q[j], c, q[j + 1], TRUE))
      BY DEF FairQP
    <2>1. EventuallyAlways(LAMBDA j : EnF(c, x[j]))
      BY <1>6 DEF EventuallyAlways
    <2>2. InfinitelyOften(LAMBDA j : TakenF(c, x, j))
      BY <2>1 DEF FairF
    <2>3. \A j \in Nat : TakenF(c, x, j) => QEdge(q[j], c, q[j + 1], TRUE)
      BY <1>4 DEF TakenF
    <2>. QED
      BY <2>2, <2>3 DEF InfinitelyOften
  <1>8. NeverGood(q)
    BY <1>1, <1>3, OrbitPreserves DEF NeverGood
  <1>. QED
    BY <1>5, <1>7, <1>8 DEF ViolQP
=============================================================================
