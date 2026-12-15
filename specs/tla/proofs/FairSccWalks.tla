---------------------------- MODULE FairSccWalks ----------------------------
(***************************************************************************)
(* Finite walks over the abstract, flagged BFS state graph. Helper module  *)
(* for FairSccLiveness.tla, which maps every definition to the C# code.   *)
(*                                                                         *)
(* An edge is <<from, label, to, real>>. Non-real edges are self-loops     *)
(* whose step stutters (the state, stepParity included, is unchanged);    *)
(* real edges are genuine steps and may be self-loops of the              *)
(* (symmetry-quotient) graph.                                              *)
(*                                                                         *)
(* A walk of length n is st \in [0..n -> T] with a step choice            *)
(* lb \in [0..n -> Label \X BOOLEAN] (lb[n] unused): lb[k] = <<l, TRUE>>   *)
(* means step k uses the real edge <<st[k], l, st[k+1], TRUE>>;            *)
(* lb[k] = <<l, FALSE>> means step k changes nothing (a pure stutter, or   *)
(* a non-real edge, which by assumption NonRealSelf is the same thing).    *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets, TLAPS

CONSTANTS St,      \* BFS states (graph nodes)
          Label,   \* edge labels: the fairness classes plus the unfair label -1
          Class,   \* fairness classes (labels >= 0)
          Edge,    \* graph.Edges: <<from, label, to, real>>
          init,    \* the initial state (node 0)
          Good(_)  \* the state predicate P of `eventually P` (graph.Holds)

ASSUME Graph ==
  /\ IsFiniteSet(St)
  /\ IsFiniteSet(Class)
  /\ Class \subseteq Label
  /\ Label # {}
  /\ Edge \subseteq St \X Label \X St \X BOOLEAN
  /\ init \in St

ASSUME NonRealSelf ==
  \A u, v \in St, l \in Label : <<u, l, v, FALSE>> \in Edge => u = v

Bad == {u \in St : ~Good(u)}
\* Class c is enabled at u: some real c-edge leaves u.
En(c, u) == \E v \in St : <<u, c, v, TRUE>> \in Edge
StepOk(u, a, v) == IF a[2] THEN <<u, a[1], v, TRUE>> \in Edge ELSE v = u

IsWalk(T, st, lb, n) ==
  /\ n \in Nat
  /\ st \in [0..n -> T]
  /\ lb \in [0..n -> Label \X BOOLEAN]
  /\ \A k \in 0..(n-1) : StepOk(st[k], lb[k], st[k+1])

\* The walk takes a real c-step or visits a state where c is disabled.
Covers(c, st, lb, n) ==
  \/ \E k \in 0..(n-1) : lb[k] = <<c, TRUE>>
  \/ \E k \in 0..n : ~En(c, st[k])

\* FindLivenessWitness's `order`: P-false states reachable through P-false
\* states. (Non-real edges are self-loops, so ignoring them changes nothing.)
BadReach == {u \in St : \E n \in Nat : \E st, lb :
                IsWalk(Bad, st, lb, n) /\ st[0] = init /\ st[n] = u}
\* A path inside the subgraph induced by BadReach (the graph Tarjan runs on).
Conn(u, v) == \E n \in Nat : \E st, lb :
                IsWalk(BadReach, st, lb, n) /\ st[0] = u /\ st[n] = v
\* The maximal SCC of x in that subgraph.
SccOf(x) == {v \in BadReach : Conn(x, v) /\ Conn(v, x)}

\* A walk in BadReach from a to b, of length >= lo, covering every class in C.
HasWalk(a, b, C, lo) ==
  \E n \in Nat : \E st, lb :
     /\ n >= lo
     /\ IsWalk(BadReach, st, lb, n) /\ st[0] = a /\ st[n] = b
     /\ \A c \in C : Covers(c, st, lb, n)

LEMMA BadReachBad == BadReach \subseteq Bad
BY DEF BadReach, IsWalk

LEMMA ReachIntro ==
  ASSUME NEW st, NEW lb, NEW n, IsWalk(Bad, st, lb, n), st[0] = init
  PROVE  st[n] \in BadReach
<1>1. n \in Nat /\ st[n] \in Bad BY DEF IsWalk
<1> QED BY <1>1 DEF BadReach, Bad

LEMMA ConnIntro ==
  ASSUME NEW st, NEW lb, NEW n, IsWalk(BadReach, st, lb, n)
  PROVE  Conn(st[0], st[n])
BY DEF IsWalk, Conn

LEMMA CatWalk ==
  ASSUME NEW T, NEW st1, NEW lb1, NEW n1, NEW st2, NEW lb2, NEW n2,
         IsWalk(T, st1, lb1, n1), IsWalk(T, st2, lb2, n2), st1[n1] = st2[0]
  PROVE  \E cs, cl : /\ IsWalk(T, cs, cl, n1 + n2)
                     /\ cs[0] = st1[0]
                     /\ cs[n1 + n2] = st2[n2]
                     /\ \A c : Covers(c, st1, lb1, n1) \/ Covers(c, st2, lb2, n2)
                                 => Covers(c, cs, cl, n1 + n2)
<1>0. n1 \in Nat /\ n2 \in Nat BY DEF IsWalk
<1> DEFINE s == [k \in 0..(n1 + n2) |-> IF k <= n1 THEN st1[k] ELSE st2[k - n1]]
           r == [k \in 0..(n1 + n2) |-> IF k < n1 THEN lb1[k] ELSE lb2[k - n1]]
<1>1. \A k \in 0..n1 : s[k] = st1[k] BY <1>0
<1>2. \A k \in 0..n2 : s[n1 + k] = st2[k] BY <1>0
<1>3. \A k \in 0..(n1 - 1) : r[k] = lb1[k] BY <1>0
<1>4. \A k \in 0..(n2 - 1) : r[n1 + k] = lb2[k] BY <1>0
<1>5. s \in [0..(n1 + n2) -> T] /\ r \in [0..(n1 + n2) -> Label \X BOOLEAN]
  <2>1. ASSUME NEW k \in 0..(n1 + n2)
        PROVE  /\ (IF k <= n1 THEN st1[k] ELSE st2[k - n1]) \in T
               /\ (IF k < n1 THEN lb1[k] ELSE lb2[k - n1]) \in Label \X BOOLEAN
    <3>1. CASE k <= n1
      <4>1. k \in 0..n1 BY <1>0, <3>1
      <4> QED BY <4>1, <3>1 DEF IsWalk
    <3>2. CASE k > n1
      <4>1. k - n1 \in 0..n2 /\ ~(k <= n1) /\ ~(k < n1) BY <1>0, <3>2
      <4> QED BY <4>1 DEF IsWalk
    <3> QED BY <3>1, <3>2, <1>0
  <2> QED BY <2>1
<1>6. s[0] = st1[0] /\ s[n1 + n2] = st2[n2] BY <1>0, <1>1, <1>2
<1> HIDE DEF s, r
<1>7. IsWalk(T, s, r, n1 + n2)
  <2>3. ASSUME NEW k \in 0..(n1 + n2 - 1) PROVE StepOk(s[k], r[k], s[k+1])
    <3>1. CASE k < n1
      <4>1. k \in 0..(n1 - 1) /\ k + 1 \in 0..n1 /\ k \in 0..n1 BY <1>0, <3>1
      <4>2. StepOk(st1[k], lb1[k], st1[k+1]) BY <4>1 DEF IsWalk
      <4>3. s[k] = st1[k] /\ s[k+1] = st1[k+1] /\ r[k] = lb1[k] BY <4>1, <1>1, <1>3
      <4> QED BY <4>2, <4>3
    <3>2. CASE k >= n1
      <4> DEFINE j == k - n1
      <4>1. j \in 0..(n2 - 1) /\ j + 1 \in 0..n2 /\ j \in 0..n2 /\ k = n1 + j /\ k + 1 = n1 + (j + 1)
        BY <1>0, <3>2
      <4>2. StepOk(st2[j], lb2[j], st2[j+1]) BY <4>1 DEF IsWalk
      <4>3. s[n1 + j] = st2[j] /\ s[n1 + (j + 1)] = st2[j+1] /\ r[n1 + j] = lb2[j] BY <4>1, <1>2, <1>4
      <4> QED BY <4>1, <4>2, <4>3
    <3> QED BY <3>1, <3>2, <1>0
  <2> QED BY <1>5, <2>3, <1>0 DEF IsWalk
<1>8. ASSUME NEW c, Covers(c, st1, lb1, n1) \/ Covers(c, st2, lb2, n2)
      PROVE  Covers(c, s, r, n1 + n2)
  <2>1. CASE \E k \in 0..(n1 - 1) : lb1[k] = <<c, TRUE>>
    <3>1. PICK k \in 0..(n1 - 1) : lb1[k] = <<c, TRUE>> BY <2>1
    <3>2. k \in 0..(n1 + n2 - 1) BY <1>0
    <3>3. r[k] = <<c, TRUE>> BY <3>1, <1>3
    <3>4. \E kk \in 0..(n1 + n2 - 1) : r[kk] = <<c, TRUE>> BY <3>2, <3>3
    <3> QED BY <3>4, <1>0 DEF Covers
  <2>2. CASE \E k \in 0..n1 : ~En(c, st1[k])
    <3>1. PICK k \in 0..n1 : ~En(c, st1[k]) BY <2>2
    <3>2. k \in 0..(n1 + n2) BY <1>0
    <3> QED BY <3>1, <3>2, <1>1 DEF Covers
  <2>3. CASE \E k \in 0..(n2 - 1) : lb2[k] = <<c, TRUE>>
    <3>1. PICK k \in 0..(n2 - 1) : lb2[k] = <<c, TRUE>> BY <2>3
    <3>2. n1 + k \in 0..(n1 + n2 - 1) BY <1>0
    <3>3. r[n1 + k] = <<c, TRUE>> BY <3>1, <1>4
    <3>4. \E kk \in 0..(n1 + n2 - 1) : r[kk] = <<c, TRUE>> BY <3>2, <3>3
    <3> QED BY <3>4, <1>0 DEF Covers
  <2>4. CASE \E k \in 0..n2 : ~En(c, st2[k])
    <3>1. PICK k \in 0..n2 : ~En(c, st2[k]) BY <2>4
    <3>2. n1 + k \in 0..(n1 + n2) BY <1>0
    <3> QED BY <3>1, <3>2, <1>2 DEF Covers
  <2> QED BY <1>8, <2>1, <2>2, <2>3, <2>4 DEF Covers
<1> QED BY <1>6, <1>7, <1>8

LEMMA HasCat ==
  ASSUME NEW a, NEW b, NEW z, NEW C1, NEW C2, NEW l1 \in Nat, NEW l2 \in Nat,
         HasWalk(a, b, C1, l1), HasWalk(b, z, C2, l2)
  PROVE  HasWalk(a, z, C1 \cup C2, l1 + l2)
<1>1. PICK n1 \in Nat : \E st, lb : /\ n1 >= l1
                                     /\ IsWalk(BadReach, st, lb, n1) /\ st[0] = a /\ st[n1] = b
                                     /\ \A c \in C1 : Covers(c, st, lb, n1)
  BY DEF HasWalk
<1>2. PICK st1, lb1 : /\ n1 >= l1
                      /\ IsWalk(BadReach, st1, lb1, n1) /\ st1[0] = a /\ st1[n1] = b
                      /\ \A c \in C1 : Covers(c, st1, lb1, n1)
  BY <1>1
<1>3. PICK n2 \in Nat : \E st, lb : /\ n2 >= l2
                                     /\ IsWalk(BadReach, st, lb, n2) /\ st[0] = b /\ st[n2] = z
                                     /\ \A c \in C2 : Covers(c, st, lb, n2)
  BY DEF HasWalk
<1>4. PICK st2, lb2 : /\ n2 >= l2
                      /\ IsWalk(BadReach, st2, lb2, n2) /\ st2[0] = b /\ st2[n2] = z
                      /\ \A c \in C2 : Covers(c, st2, lb2, n2)
  BY <1>3
<1>5. PICK cs, cl : /\ IsWalk(BadReach, cs, cl, n1 + n2)
                    /\ cs[0] = st1[0]
                    /\ cs[n1 + n2] = st2[n2]
                    /\ \A c : Covers(c, st1, lb1, n1) \/ Covers(c, st2, lb2, n2)
                                => Covers(c, cs, cl, n1 + n2)
  BY <1>2, <1>4, CatWalk
<1>6. n1 + n2 \in Nat /\ n1 + n2 >= l1 + l2 BY <1>2, <1>4
<1>7. \A c \in C1 \cup C2 : Covers(c, cs, cl, n1 + n2) BY <1>2, <1>4, <1>5
<1> QED BY <1>2, <1>4, <1>5, <1>6, <1>7 DEF HasWalk

LEMMA HasWeaken ==
  ASSUME NEW a, NEW b, NEW C, NEW l \in Nat, HasWalk(a, b, C, l),
         NEW D \in SUBSET C, NEW m \in Nat, m <= l
  PROVE  HasWalk(a, b, D, m)
BY DEF HasWalk, IsWalk

LEMMA HasFromConn ==
  ASSUME NEW a, NEW b, Conn(a, b)
  PROVE  HasWalk(a, b, {}, 0)
BY DEF Conn, HasWalk, IsWalk

LEMMA HasEdge ==
  ASSUME NEW u \in BadReach, NEW v \in BadReach, NEW c \in Label,
         <<u, c, v, TRUE>> \in Edge
  PROVE  HasWalk(u, v, {c}, 1)
<1> DEFINE s == [k \in 0..1 |-> IF k = 0 THEN u ELSE v]
           r == [k \in 0..1 |-> <<c, TRUE>>]
<1>1. IsWalk(BadReach, s, r, 1) BY DEF IsWalk, StepOk
<1>2. Covers(c, s, r, 1)
  <2>1. r[0] = <<c, TRUE>> OBVIOUS
  <2> QED BY <2>1 DEF Covers
<1>3. s[0] = u /\ s[1] = v OBVIOUS
<1> HIDE DEF s, r
<1> QED BY <1>1, <1>2, <1>3 DEF HasWalk

LEMMA HasDisabled ==
  ASSUME NEW u \in BadReach, NEW c, ~En(c, u)
  PROVE  HasWalk(u, u, {c}, 0)
<1> PICK l0 \in Label : TRUE BY Graph
<1> DEFINE s == [k \in 0..0 |-> u]
           r == [k \in 0..0 |-> <<l0, FALSE>>]
<1>1. IsWalk(BadReach, s, r, 0) BY DEF IsWalk
<1>2. Covers(c, s, r, 0) BY DEF Covers
<1>3. s[0] = u OBVIOUS
<1> HIDE DEF s, r
<1> QED BY <1>1, <1>2, <1>3 DEF HasWalk

LEMMA HasStutter ==
  ASSUME NEW u \in BadReach
  PROVE  HasWalk(u, u, {}, 1)
<1> PICK l0 \in Label : TRUE BY Graph
<1> DEFINE s == [k \in 0..1 |-> u]
           r == [k \in 0..1 |-> <<l0, FALSE>>]
<1>1. IsWalk(BadReach, s, r, 1) BY DEF IsWalk, StepOk
<1>2. s[0] = u /\ s[1] = u OBVIOUS
<1> HIDE DEF s, r
<1> QED BY <1>1, <1>2 DEF HasWalk

LEMMA SelfConn ==
  ASSUME NEW u \in BadReach
  PROVE  Conn(u, u)
<1> PICK l0 \in Label : TRUE BY Graph
<1> DEFINE s == [k \in 0..0 |-> u]
           r == [k \in 0..0 |-> <<l0, FALSE>>]
<1>1. IsWalk(BadReach, s, r, 0) BY DEF IsWalk
<1>2. s[0] = u OBVIOUS
<1> HIDE DEF s, r
<1> QED BY <1>1, <1>2, ConnIntro

=============================================================================
