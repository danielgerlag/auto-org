--------------------------- MODULE LivenessVerdict ---------------------------
(***************************************************************************)
(* The BFS liveness verdict equals TLA+'s, with or without symmetry        *)
(* reduction.                                                              *)
(*                                                                         *)
(* Q is FairSccLiveness instantiated with the graph the BFS builds: the    *)
(* explored representatives R and, from each, one edge per successor to   *)
(* the representative of the successor's orbit.  Every edge is real: the  *)
(* emitted TLA+ flips `stepParity` on every step, so no Next step          *)
(* stutters, and Explore.cs counts every edge as enabling and taking its   *)
(* class (graph.Edges, FairLoop) -- FairSccLiveness with all flags TRUE.   *)
(*                                                                         *)
(* THEOREM Verdict: Q!BfsCheck (FindLivenessWitness reports a violation of *)
(* `eventually P`) iff the full state graph has a weakly fair behaviour, in *)
(* TLA+'s WF_vars semantics, along which P never holds.  Without symmetry  *)
(* reduction take Perm = {IdS} and R = all explored states.                *)
(***************************************************************************)
EXTENDS SymmetryLiveness, FiniteSets

ASSUME Finite == IsFiniteSet(R) /\ IsFiniteSet(Class) /\ Label # {}

QEdges == {e \in R \X Label \X R \X BOOLEAN : e[4] /\ QEdge(e[1], e[2], e[3])}
GoodQ(u) == u \in Good

Q == INSTANCE FairSccLiveness
       WITH St <- R, Label <- Label, Class <- Class, Edge <- QEdges, init <- InitSt, Good <- GoodQ

LEMMA QAssumptions ==
    /\ IsFiniteSet(R)
    /\ IsFiniteSet(Class)
    /\ Class \subseteq Label
    /\ Label # {}
    /\ QEdges \subseteq R \X Label \X R \X BOOLEAN
    /\ InitSt \in R
    /\ \A u, v \in R, l \in Label : <<u, l, v, FALSE>> \in QEdges => u = v
  BY Finite, Types DEF QEdges

LEMMA QEdgeMember ==
    ASSUME NEW u \in R, NEW l \in Label, NEW v \in R
    PROVE  <<u, l, v, TRUE>> \in QEdges <=> QEdge(u, l, v)
  BY DEF QEdges

LEMMA QEn ==
    ASSUME NEW c \in Class, NEW u \in R
    PROVE  Q!En(c, u) <=> EnQ(c, u)
  <1>1. c \in Label
    BY Types
  <1>2. \A v \in R : <<u, c, v, TRUE>> \in QEdges <=> QEdge(u, c, v)
    BY <1>1, QEdgeMember
  <1>. QED
    BY <1>2 DEF Q!En, EnQ

LEMMA QGraph == Q!Graph
  BY QAssumptions DEF Q!Graph, IsFiniteSet, Q!IsFiniteSet

LEMMA QNonReal == Q!NonRealSelf
  BY QAssumptions DEF Q!NonRealSelf

LEMMA QCorrect == /\ Q!PairViolation <=> Q!BfsCheck
                  /\ Q!LabViolation <=> Q!BfsCheck
  BY QGraph, QNonReal, Q!FairSccCorrect

LEMMA LabToQL == Q!LabViolation => ViolQL
  <1>. SUFFICES ASSUME NEW sg, NEW lab, Q!LabBehavior(sg, lab), Q!FairL(sg, lab),
                       \A i \in Nat : ~GoodQ(sg[i])
                PROVE  ViolQL
    BY DEF Q!LabViolation
  <1>. PICK l0 \in Label : TRUE
    BY Finite
  <1>. DEFINE stut == [i \in Nat |-> lab[i] = Q!Stutter]
              cls == [i \in Nat |-> IF lab[i] = Q!Stutter THEN l0 ELSE lab[i][1]]
  <1>1. \A i \in Nat : lab[i] # Q!Stutter => lab[i] \in Label \X BOOLEAN
    BY DEF Q!LabBehavior, Q!Lab
  <1>2. BehQL(sg, stut, cls)
    <2>1. sg \in [Nat -> R] /\ sg[0] = InitSt
      BY DEF Q!LabBehavior
    <2>2. cls \in [Nat -> Label]
      BY <1>1
    <2>3. ASSUME NEW i \in Nat
          PROVE  /\ stut[i] => sg[i + 1] = sg[i]
                 /\ ~stut[i] => QEdge(sg[i], cls[i], sg[i + 1])
      BY <1>1 DEF Q!LabBehavior, Q!LabStep, QEdges
    <2>. QED
      BY <2>1, <2>2, <2>3 DEF BehQL
  <1>3. FairQL(sg, stut, cls)
    <2>. SUFFICES ASSUME NEW c \in Class, EventuallyAlways(LAMBDA j : EnQ(c, sg[j]))
                  PROVE  InfinitelyOften(LAMBDA j : ~stut[j] /\ cls[j] = c)
      BY DEF FairQL
    <2>1. \A j \in Nat : sg[j] \in R
      BY DEF Q!LabBehavior
    <2>2. \E i \in Nat : \A j \in Nat : j >= i => Q!En(c, sg[j])
      BY <2>1, QEn DEF EventuallyAlways
    <2>3. \A i \in Nat : \E j \in Nat : j >= i /\ Q!TakenL(c, lab, j)
      BY <2>2 DEF Q!FairL
    <2>4. \A j \in Nat : Q!TakenL(c, lab, j) => ~stut[j] /\ cls[j] = c
      <3>. SUFFICES ASSUME NEW j \in Nat, lab[j] = <<c, TRUE>> PROVE ~stut[j] /\ cls[j] = c
        BY DEF Q!TakenL
      <3>1. Q!Stutter # <<c, TRUE>>
        BY Isa DEF Q!Stutter
      <3>. QED
        BY <3>1
    <2>. QED
      BY <2>3, <2>4 DEF InfinitelyOften
  <1>4. NeverGood(sg)
    BY DEF NeverGood, GoodQ
  <1>. QED
    BY <1>2, <1>3, <1>4 DEF ViolQL

LEMMA QPToPair == ViolQP => Q!PairViolation
  <1>. SUFFICES ASSUME NEW q, NEW mv, BehQP(q, mv), FairQP(q, mv), NeverGood(q)
                PROVE  Q!PairViolation
    BY DEF ViolQP
  <1>1. q \in [Nat -> R] /\ q[0] = InitSt
    BY DEF BehQP
  <1>2. \A i \in Nat : Q!PairStep(q[i], q[i + 1])
    <2>. SUFFICES ASSUME NEW i \in Nat PROVE Q!PairStep(q[i], q[i + 1])
      OBVIOUS
    <2>1. CASE mv[i]
      <3>1. PICK l \in Label : QEdge(q[i], l, q[i + 1])
        BY <2>1 DEF BehQP
      <3>2. <<q[i], l, q[i + 1], TRUE>> \in QEdges
        BY <1>1, <3>1, QEdgeMember
      <3>. QED
        BY <3>2 DEF Q!PairStep
    <2>2. CASE ~mv[i]
      BY <2>2 DEF BehQP, Q!PairStep
    <2>. QED
      BY <2>1, <2>2
  <1>3. Q!FairP(q)
    <2>. SUFFICES ASSUME NEW c \in Class, \E i \in Nat : \A j \in Nat : j >= i => Q!En(c, q[j])
                  PROVE  \A i \in Nat : \E j \in Nat : j >= i /\ Q!TakenP(c, q, j)
      BY DEF Q!FairP
    <2>1. EventuallyAlways(LAMBDA j : EnQ(c, q[j]))
      BY <1>1, QEn DEF EventuallyAlways
    <2>2. InfinitelyOften(LAMBDA j : mv[j] /\ QEdge(q[j], c, q[j + 1]))
      BY <2>1 DEF FairQP
    <2>3. \A j \in Nat : QEdge(q[j], c, q[j + 1]) => Q!TakenP(c, q, j)
      BY <1>1, Types, QEdgeMember DEF Q!TakenP
    <2>. QED
      BY <2>2, <2>3 DEF InfinitelyOften
  <1>4. \A i \in Nat : ~GoodQ(q[i])
    BY DEF NeverGood, GoodQ
  <1>. QED
    BY <1>1, <1>2, <1>3, <1>4 DEF Q!PairViolation, Q!PairBehavior

THEOREM Verdict == Q!BfsCheck <=> ViolF
  BY QCorrect, LabToQL, QPToPair, Lift, Project
=============================================================================
