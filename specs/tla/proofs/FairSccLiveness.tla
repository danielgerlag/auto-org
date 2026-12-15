--------------------------- MODULE FairSccLiveness ---------------------------
(***************************************************************************)
(* Fair-SCC liveness: the BFS liveness check of OrgModelChecker reports a  *)
(* violation of `eventually P` iff the TLA+ fairness semantics (per-class  *)
(* weak fairness, as TlaEmitter's `Fairness` emits it) admits a fair       *)
(* behavior along which P never holds.                                     *)
(*                                                                         *)
(* Model, over abstract states rather than the .aorg language             *)
(* (Explore.cs = src/core/AutoOrg.Verify/OrgModelChecker.Explore.cs; the   *)
(* constants and the walk/reachability operators live in FairSccWalks):    *)
(*   St      the nodes of the completed BFS StateGraph.                    *)
(*   init    node 0, the initial state.                                    *)
(*   Edge    graph.Edges (Explore.cs ~127-131): <<u, l, v, real>>, l the   *)
(*           successor's FairClass (Class = the fair classes >= 0; any     *)
(*           other Label stands for -1, the unfair lost-timer steps).      *)
(*           real = FALSE marks a stuttering step; non-real edges are      *)
(*           self-loops (NonRealSelf), real edges may be self-loops (on a  *)
(*           symmetry quotient a self-loop q -> q can stand for            *)
(*           q -> pi(q)).  The theorems hold for any flagging.  The        *)
(*           emitted TLA+ flips `stepParity` on every step, so no Next     *)
(*           step stutters and Explore.cs treats every edge as real;       *)
(*           LivenessVerdict.tla instantiates this module that way.        *)
(*   En      graph.Enabled over real edges only: c is enabled at u iff a   *)
(*           real c-edge leaves u. This is ENABLED <<A_c>>_vars.           *)
(*   Good    graph.Holds bit t: the state predicate P.                     *)
(*                                                                         *)
(* TLA+ side (TlaEmitter.cs ~769-805): Spec == Init /\ [][Next]_vars /\    *)
(* Fairness, Fairness == /\_c WF_vars(A_c) with one class per handler,     *)
(* drop, agent, role and world input; WF_vars(A) is                        *)
(* <>[]ENABLED <<A>>_vars => []<><<A>>_vars. Two readings over sequences:  *)
(*   Pair-based (PairViolation): a behavior is a state sequence whose      *)
(*     steps are stutters or edges; step i is an <<A_c>>_vars step iff     *)
(*     <<sg[i], c, sg[i+1], TRUE>> is an edge (TakenP), for EVERY such c.  *)
(*     This is exactly how TLA+ evaluates WF_vars.                         *)
(*   Labelled (LabViolation): each step carries the one edge it uses, or   *)
(*     "stutter"; only the labelled class is taken (TakenL). Labelled      *)
(*     fairness implies pair fairness (LabFairImpliesPairFair).            *)
(*                                                                         *)
(* BFS side, FindLivenessWitness / FairLoop / StronglyConnectedComponents: *)
(*   BadReach   `order`: P-false states reachable from init through P-false*)
(*              states.                                                    *)
(*   SccOf(x)   the maximal SCC containing x of the subgraph induced by    *)
(*              BadReach (what Tarjan returns).                            *)
(*   BfsCheck   ~P(init) /\ ( witness (a): some u in BadReach where no     *)
(*              class is enabled  \/  witness (b): some SCC that is        *)
(*              Nontrivial (>= 2 states, or one state with a REAL          *)
(*              self-loop of any label) and FairScc (for every class c: a  *)
(*              real c-edge with both ends in the SCC, or a member where c *)
(*              is not enabled; FairLoop is non-null exactly then) ).      *)
(*                                                                         *)
(* Results: PairSound (PairViolation => BfsCheck), LabComplete (BfsCheck   *)
(* => LabViolation), LabImpliesPair, and FairSccCorrect (both readings are *)
(* equivalent to BfsCheck).                                                *)
(*                                                                         *)
(* Assumptions: the BFS finished (no StateLimitExceeded), so St is finite  *)
(* and holds every reachable state with all its outgoing edges; the        *)
(* fairness classes and the successor relation (with its `real` flags) are *)
(* the same in the BFS and in the TLA+ spec; P is a state predicate; Class *)
(* is finite. POR is never used with temporal properties; the symmetry   *)
(* quotient is lifted to the full graph in SymmetryLiveness.tla.          *)
(***************************************************************************)
EXTENDS FairSccWalks, FiniteSetTheorems, NaturalsInduction

\* ---- TLA+ semantics, pair-based ----
PairStep(u, v) == v = u \/ \E l \in Label, r \in BOOLEAN : <<u, l, v, r>> \in Edge

PairBehavior(sg) ==
  /\ sg \in [Nat -> St]
  /\ sg[0] = init
  /\ \A i \in Nat : PairStep(sg[i], sg[i+1])

TakenP(c, sg, i) == <<sg[i], c, sg[i+1], TRUE>> \in Edge

FairP(sg) ==
  \A c \in Class :
    (\E i \in Nat : \A j \in Nat : j >= i => En(c, sg[j]))
      => \A i \in Nat : \E j \in Nat : j >= i /\ TakenP(c, sg, j)

PairViolation ==
  \E sg : PairBehavior(sg) /\ FairP(sg) /\ \A i \in Nat : ~Good(sg[i])

\* ---- TLA+ semantics, labelled ----
Stutter == "stutter"
Lab == (Label \X BOOLEAN) \cup {Stutter}
LabStep(u, a, v) == IF a = Stutter THEN v = u ELSE <<u, a[1], v, a[2]>> \in Edge

LabBehavior(sg, lab) ==
  /\ sg \in [Nat -> St]
  /\ lab \in [Nat -> Lab]
  /\ sg[0] = init
  /\ \A i \in Nat : LabStep(sg[i], lab[i], sg[i+1])

TakenL(c, lab, i) == lab[i] = <<c, TRUE>>

FairL(sg, lab) ==
  \A c \in Class :
    (\E i \in Nat : \A j \in Nat : j >= i => En(c, sg[j]))
      => \A i \in Nat : \E j \in Nat : j >= i /\ TakenL(c, lab, j)

LabViolation ==
  \E sg, lab : LabBehavior(sg, lab) /\ FairL(sg, lab) /\ \A i \in Nat : ~Good(sg[i])

\* ---- the BFS check ----
Nontrivial(S) ==
  \/ \E u, v \in S : u # v
  \/ \E u \in S : \E l \in Label : <<u, l, u, TRUE>> \in Edge

FairScc(S) ==
  \A c \in Class : \/ \E u, v \in S : <<u, c, v, TRUE>> \in Edge
                   \/ \E u \in S : ~En(c, u)

\* FindLivenessWitness returns a witness.
BfsCheck ==
  /\ ~Good(init)
  /\ \/ \E u \in BadReach : \A c \in Class : ~En(c, u)
     \/ \E x \in BadReach : Nontrivial(SccOf(x)) /\ FairScc(SccOf(x))

-----------------------------------------------------------------------------
\* Proof-internal: behaviors as infinite walks (lb[i] = <<l, FALSE>> stutters).
WalkBehavior(sg, lab) ==
  /\ sg \in [Nat -> St]
  /\ lab \in [Nat -> Label \X BOOLEAN]
  /\ sg[0] = init
  /\ \A i \in Nat : StepOk(sg[i], lab[i], sg[i+1])

WFW(c, sg, lab) ==
  (\E i \in Nat : \A j \in Nat : j >= i => En(c, sg[j]))
    => \A i \in Nat : \E j \in Nat : j >= i /\ lab[j] = <<c, TRUE>>

WalkViolation ==
  \E sg, lab : /\ WalkBehavior(sg, lab)
               /\ \A c \in Class : WFW(c, sg, lab)
               /\ \A i \in Nat : ~Good(sg[i])

LEMMA StutterNotPair ==
  ASSUME NEW a, NEW b PROVE Stutter # <<a, b>>
BY Isa DEF Stutter

LEMMA ModFacts ==
  ASSUME NEW n \in Nat, n >= 1
  PROVE  /\ 0 % n = 0
         /\ \A a \in Nat : a % n \in 0..(n-1)
         /\ \A a \in Nat : (a + 1) % n = IF a % n = n - 1 THEN 0 ELSE (a % n) + 1
         /\ \A i \in Nat, k \in 0..(n-1) : \E m \in Nat : m >= i /\ m % n = k
<1>1. 0 % n = 0 BY SMT
<1>2. \A a \in Nat : a % n \in 0..(n-1) BY SMT
<1>3. \A a \in Nat : (a + 1) % n = IF a % n = n - 1 THEN 0 ELSE (a % n) + 1 BY SMT
\* Below a wrap-around, adding d adds d to the residue.
<1>4. \A d \in Nat : \A a \in Nat : (a % n) + d < n => (a + d) % n = (a % n) + d
  <2> DEFINE Q(d) == \A a \in Nat : (a % n) + d < n => (a + d) % n = (a % n) + d
  <2>1. Q(0) OBVIOUS
  <2>2. ASSUME NEW d \in Nat, Q(d) PROVE Q(d + 1)
    <3> SUFFICES ASSUME NEW a \in Nat, (a % n) + (d + 1) < n
                 PROVE  (a + (d + 1)) % n = (a % n) + (d + 1)
      OBVIOUS
    <3>1. (a + d) % n = (a % n) + d BY <2>2
    <3>2. a + d \in Nat /\ a + (d + 1) = (a + d) + 1 OBVIOUS
    <3>3. (a + d) % n # n - 1 BY <3>1
    <3> QED BY <3>1, <3>2, <3>3, <1>3
  <2>3. \A d \in Nat : Q(d)
    <3> HIDE DEF Q
    <3> QED BY <2>1, <2>2, NatInduction
  <2> QED BY <2>3
<1>5. ASSUME NEW i \in Nat, NEW k \in 0..(n-1) PROVE \E m \in Nat : m >= i /\ m % n = k
  <2> DEFINE r == i % n
  <2>1. r \in 0..(n-1) BY <1>2
  <2>2. CASE k >= r
    <3>0. r \in Nat /\ k \in Nat /\ k < n BY <2>1
    <3>1. k - r \in Nat /\ r + (k - r) < n BY <3>0, <2>2, SMT
    <3>2. (i + (k - r)) % n = r + (k - r) BY <3>1, <1>4
    <3> QED BY <3>1, <3>2
  <2>3. CASE k < r
    <3> DEFINE a == i + (n - 1 - r)
    <3>1. n - 1 - r \in Nat /\ r + (n - 1 - r) < n /\ a \in Nat
      <4>1. r \in Nat /\ r <= n - 1 /\ n \in Nat /\ i \in Nat BY <2>1
      <4> QED BY <4>1, SMT
    <3>2. a % n = n - 1
      <4>1. n - 1 - r \in Nat /\ i \in Nat /\ (i % n) + (n - 1 - r) < n BY <3>1
      <4>2. \A aa \in Nat : (aa % n) + (n - 1 - r) < n => (aa + (n - 1 - r)) % n = (aa % n) + (n - 1 - r)
        BY <4>1, <1>4
      <4>3. (i + (n - 1 - r)) % n = (i % n) + (n - 1 - r) BY <4>1, <4>2
      <4> QED BY <4>3, <2>1, SMT
    <3>3. (a + 1) % n = 0 BY <3>1, <3>2, <1>3
    <3>4. a + 1 \in Nat /\ 0 + k < n /\ (a + 1) + k >= i BY <3>1
    <3>5. ((a + 1) + k) % n = ((a + 1) % n) + k
      <4>1. a + 1 \in Nat /\ k \in Nat /\ ((a + 1) % n) + k < n BY <3>3, <3>4
      <4> HIDE DEF a
      <4> QED BY <4>1, <1>4
    <3> QED BY <3>3, <3>4, <3>5
  <2> QED BY <2>2, <2>3, <2>1
<1> QED BY <1>1, <1>2, <1>3, <1>5

\* Witness (b) for an SCC yields a closed walk at x covering every class.
LEMMA ClosedWalk ==
  ASSUME NEW x \in BadReach, FairScc(SccOf(x))
  PROVE  HasWalk(x, x, Class, 1)
<1> DEFINE P(C) == HasWalk(x, x, C, 1)
<1>1. P({}) BY HasStutter
<1>2. ASSUME NEW T \in SUBSET Class, IsFiniteSet(T), P(T), NEW c \in Class \ T
      PROVE  P(T \cup {c})
  <2>1. HasWalk(x, x, T, 1) BY <1>2
  <2>2. c \in Label BY Graph
  <2>3. CASE \E u, v \in SccOf(x) : <<u, c, v, TRUE>> \in Edge
    <3>1. PICK u, v \in SccOf(x) : <<u, c, v, TRUE>> \in Edge BY <2>3
    <3>2. u \in BadReach /\ v \in BadReach /\ Conn(x, u) /\ Conn(v, x) BY <3>1 DEF SccOf
    <3>3. HasWalk(x, u, {}, 0) BY <3>2, HasFromConn
    <3>4. HasWalk(u, v, {c}, 1) BY <3>1, <3>2, <2>2, HasEdge
    <3>5. HasWalk(v, x, {}, 0) BY <3>2, HasFromConn
    <3>6. HasWalk(x, u, T \cup {}, 1 + 0) BY <2>1, <3>3, HasCat
    <3>7. HasWalk(x, v, (T \cup {}) \cup {c}, (1 + 0) + 1) BY <3>6, <3>4, HasCat
    <3>8. HasWalk(x, x, ((T \cup {}) \cup {c}) \cup {}, ((1 + 0) + 1) + 0) BY <3>7, <3>5, HasCat
    <3>9. T \cup {c} \subseteq ((T \cup {}) \cup {c}) \cup {} /\ ((1 + 0) + 1) + 0 \in Nat
          /\ 1 <= ((1 + 0) + 1) + 0
      OBVIOUS
    <3> QED BY <3>8, <3>9, HasWeaken
  <2>4. CASE \E u \in SccOf(x) : ~En(c, u)
    <3>1. PICK u \in SccOf(x) : ~En(c, u) BY <2>4
    <3>2. u \in BadReach /\ Conn(x, u) /\ Conn(u, x) BY <3>1 DEF SccOf
    <3>3. HasWalk(x, u, {}, 0) BY <3>2, HasFromConn
    <3>4. HasWalk(u, u, {c}, 0) BY <3>1, <3>2, HasDisabled
    <3>5. HasWalk(u, x, {}, 0) BY <3>2, HasFromConn
    <3>6. HasWalk(x, u, T \cup {}, 1 + 0) BY <2>1, <3>3, HasCat
    <3>7. HasWalk(x, u, (T \cup {}) \cup {c}, (1 + 0) + 0) BY <3>6, <3>4, HasCat
    <3>8. HasWalk(x, x, ((T \cup {}) \cup {c}) \cup {}, ((1 + 0) + 0) + 0) BY <3>7, <3>5, HasCat
    <3>9. T \cup {c} \subseteq ((T \cup {}) \cup {c}) \cup {} /\ ((1 + 0) + 0) + 0 \in Nat
          /\ 1 <= ((1 + 0) + 0) + 0
      OBVIOUS
    <3> QED BY <3>8, <3>9, HasWeaken
  <2> QED BY <2>3, <2>4 DEF FairScc
<1>3. P(Class)
  <2> HIDE DEF P
  <2> QED BY <1>1, <1>2, Graph, FS_Induction
<1> QED BY <1>3

\* A prefix to x followed by a closed walk at x repeated forever is a fair
\* behavior that stays in P-false states.
LEMMA Lasso ==
  ASSUME NEW x \in BadReach, HasWalk(x, x, Class, 1)
  PROVE  WalkViolation
<1>1. PICK np \in Nat : \E st, lb : IsWalk(Bad, st, lb, np) /\ st[0] = init /\ st[np] = x
  BY DEF BadReach
<1>2. PICK sp, lp : IsWalk(Bad, sp, lp, np) /\ sp[0] = init /\ sp[np] = x BY <1>1
<1>3. PICK n \in Nat : \E st, lb : /\ n >= 1
                                  /\ IsWalk(BadReach, st, lb, n) /\ st[0] = x /\ st[n] = x
                                  /\ \A c \in Class : Covers(c, st, lb, n)
  BY DEF HasWalk
<1>4. PICK sw, lw : /\ n >= 1
                    /\ IsWalk(BadReach, sw, lw, n) /\ sw[0] = x /\ sw[n] = x
                    /\ \A c \in Class : Covers(c, sw, lw, n)
  BY <1>3
<1>5. /\ 0 % n = 0
      /\ \A a \in Nat : a % n \in 0..(n-1)
      /\ \A a \in Nat : (a + 1) % n = IF a % n = n - 1 THEN 0 ELSE (a % n) + 1
      /\ \A i \in Nat, k \in 0..(n-1) : \E m \in Nat : m >= i /\ m % n = k
  BY <1>4, ModFacts
<1> DEFINE sg == [i \in Nat |-> IF i <= np THEN sp[i] ELSE sw[(i - np) % n]]
           lab == [i \in Nat |-> IF i < np THEN lp[i] ELSE lw[(i - np) % n]]
<1>6. ASSUME NEW i \in Nat, i >= np
      PROVE  /\ (i - np) % n \in 0..(n-1)
             /\ sg[i] = sw[(i - np) % n]
             /\ lab[i] = lw[(i - np) % n]
             /\ sg[i+1] = sw[((i - np) % n) + 1]
  <2> DEFINE a == i - np
  <2>0. a \in Nat BY <1>6
  <2>1. a \in Nat /\ a % n \in 0..(n-1) BY <2>0, <1>5
  <2>2. sg[i] = sw[a % n]
    <3>1. CASE i = np BY <3>1, <1>2, <1>4, <1>5
    <3>2. CASE i # np BY <3>2, <1>6
    <3> QED BY <3>1, <3>2
  <2>3. lab[i] = lw[a % n] BY <1>6
  <2>4. sg[i+1] = sw[(a + 1) % n] BY <1>6
  <2>5. sw[(a + 1) % n] = sw[(a % n) + 1]
    <3>1. CASE a % n = n - 1 BY <3>1, <2>1, <1>5, <1>4
    <3>2. CASE a % n # n - 1 BY <3>2, <2>1, <1>5
    <3> QED BY <3>1, <3>2
  <2> QED BY <2>1, <2>2, <2>3, <2>4, <2>5
<1>7. ASSUME NEW i \in Nat PROVE sg[i] \in Bad
  <2>1. CASE i <= np BY <2>1, <1>2 DEF IsWalk
  <2>2. CASE i > np
    <3>1. sg[i] = sw[(i - np) % n] /\ (i - np) % n \in 0..n BY <2>2, <1>6
    <3> QED BY <3>1, <1>4, BadReachBad DEF IsWalk
  <2> QED BY <2>1, <2>2
<1>8. WalkBehavior(sg, lab)
  <2>1. sg \in [Nat -> St] BY <1>7 DEF Bad
  <2>2. lab \in [Nat -> Label \X BOOLEAN]
    <3>1. ASSUME NEW i \in Nat PROVE lab[i] \in Label \X BOOLEAN
      <4>1. CASE i < np
        <5>1. i \in 0..np /\ lab[i] = lp[i] BY <4>1
        <5> QED BY <5>1, <1>2 DEF IsWalk
      <4>2. CASE i >= np BY <4>2, <1>6, <1>4 DEF IsWalk
      <4> QED BY <4>1, <4>2
    <3> QED BY <3>1
  <2>3. sg[0] = init BY <1>2
  <2>4. ASSUME NEW i \in Nat PROVE StepOk(sg[i], lab[i], sg[i+1])
    <3>1. CASE i < np
      <4>1. i \in 0..(np - 1) /\ sg[i] = sp[i] /\ sg[i+1] = sp[i+1] /\ lab[i] = lp[i]
        BY <3>1
      <4> QED BY <4>1, <1>2 DEF IsWalk
    <3>2. CASE i >= np
      <4> DEFINE k == (i - np) % n
      <4>1. k \in 0..(n-1) /\ sg[i] = sw[k] /\ lab[i] = lw[k] /\ sg[i+1] = sw[k + 1]
        BY <3>2, <1>6
      <4> QED BY <4>1, <1>4 DEF IsWalk
    <3> QED BY <3>1, <3>2
  <2> QED BY <2>1, <2>2, <2>3, <2>4 DEF WalkBehavior
<1>9. ASSUME NEW c \in Class PROVE WFW(c, sg, lab)
  <2>1. \E k \in 0..(n-1) : lw[k] = <<c, TRUE>> \/ ~En(c, sw[k])
    <3>1. Covers(c, sw, lw, n) BY <1>4
    <3>2. CASE \E k \in 0..n : ~En(c, sw[k])
      <4>1. PICK k \in 0..n : ~En(c, sw[k]) BY <3>2
      <4>2. CASE k = n
        <5>1. 0 \in 0..(n-1) /\ ~En(c, sw[0]) BY <4>1, <4>2, <1>4
        <5> QED BY <5>1
      <4>3. CASE k # n BY <4>1, <4>3, <1>4
      <4> QED BY <4>2, <4>3
    <3> QED BY <3>1, <3>2 DEF Covers
  <2>2. PICK k \in 0..(n-1) : lw[k] = <<c, TRUE>> \/ ~En(c, sw[k]) BY <2>1
  <2>3. SUFFICES ASSUME NEW i0 \in Nat, \A j \in Nat : j >= i0 => En(c, sg[j]),
                        NEW i \in Nat
                 PROVE  \E j \in Nat : j >= i /\ lab[j] = <<c, TRUE>>
    BY DEF WFW
  <2>4. PICK m \in Nat : m >= i + i0 /\ m % n = k
    <3>1. i + i0 \in Nat /\ k \in 0..(n-1) BY <2>2
    <3>2. \A ii \in Nat, kk \in 0..(n-1) : \E mm \in Nat : mm >= ii /\ mm % n = kk BY <1>5
    <3> QED BY <3>1, <3>2
  <2>5. np + m \in Nat /\ np + m >= np /\ (np + m) - np = m /\ np + m >= i /\ np + m >= i0
    BY <2>4
  <2>6. sg[np + m] = sw[k] /\ lab[np + m] = lw[k] BY <2>4, <2>5, <1>6
  <2>7. En(c, sg[np + m]) BY <2>3, <2>5
  <2>8. lab[np + m] = <<c, TRUE>> BY <2>2, <2>6, <2>7
  <2> QED BY <2>5, <2>8
<1> HIDE DEF sg, lab
<1> QED BY <1>7, <1>8, <1>9 DEF WalkViolation, Bad

LEMMA PrefixReach ==
  ASSUME NEW sg, NEW lab, WalkBehavior(sg, lab), \A i \in Nat : ~Good(sg[i]),
         NEW i \in Nat
  PROVE  sg[i] \in BadReach
<1> DEFINE st == [k \in 0..i |-> sg[k]]
           lb == [k \in 0..i |-> lab[k]]
<1>1. IsWalk(Bad, st, lb, i)
  <2>1. st \in [0..i -> Bad] BY DEF WalkBehavior, Bad
  <2>2. lb \in [0..i -> Label \X BOOLEAN] BY DEF WalkBehavior
  <2>3. ASSUME NEW k \in 0..(i-1) PROVE StepOk(st[k], lb[k], st[k+1])
    <3>1. k \in Nat /\ k + 1 \in 0..i /\ k \in 0..i OBVIOUS
    <3> QED BY <3>1 DEF WalkBehavior
  <2> QED BY <2>1, <2>2, <2>3 DEF IsWalk
<1>2. st[0] = init /\ st[i] = sg[i] BY DEF WalkBehavior
<1> HIDE DEF st, lb
<1> QED BY <1>1, <1>2, ReachIntro

LEMMA SegmentConn ==
  ASSUME NEW sg, NEW lab, WalkBehavior(sg, lab), \A i \in Nat : ~Good(sg[i]),
         NEW i \in Nat, NEW j \in Nat, i <= j
  PROVE  Conn(sg[i], sg[j])
<1> DEFINE d == j - i
           st == [k \in 0..d |-> sg[i + k]]
           lb == [k \in 0..d |-> lab[i + k]]
<1>0. d \in Nat OBVIOUS
<1>1. \A k \in Nat : sg[k] \in BadReach BY PrefixReach
<1>2. IsWalk(BadReach, st, lb, d)
  <2>1. st \in [0..d -> BadReach] BY <1>1
  <2>2. lb \in [0..d -> Label \X BOOLEAN] BY DEF WalkBehavior
  <2>3. ASSUME NEW k \in 0..(d-1) PROVE StepOk(st[k], lb[k], st[k+1])
    <3>1. i + k \in Nat /\ k + 1 \in 0..d /\ k \in 0..d /\ i + (k + 1) = (i + k) + 1 OBVIOUS
    <3>2. st[k] = sg[i + k] /\ st[k+1] = sg[(i + k) + 1] /\ lb[k] = lab[i + k] BY <3>1
    <3> QED BY <3>1, <3>2 DEF WalkBehavior
  <2> QED BY <1>0, <2>1, <2>2, <2>3 DEF IsWalk
<1>3. st[0] = sg[i] /\ st[d] = sg[j] OBVIOUS
<1> HIDE DEF st, lb, d
<1> QED BY <1>2, <1>3, ConnIntro

\* With finitely many states, from some point on every visited state recurs.
LEMMA EventuallyRecurrent ==
  ASSUME NEW sg \in [Nat -> St]
  PROVE  \E i0 \in Nat : \A j \in Nat : j >= i0 =>
            \A m \in Nat : \E k \in Nat : k >= m /\ sg[k] = sg[j]
<1> DEFINE Fin == {u \in St : \E m \in Nat : \A k \in Nat : k >= m => sg[k] # u}
           P(T) == \E m \in Nat : \A k \in Nat : k >= m => sg[k] \notin T
<1>1. IsFiniteSet(Fin) BY Graph, FS_Subset
<1>2. P({})
  <2> WITNESS 0 \in Nat
  <2> QED OBVIOUS
<1>3. ASSUME NEW T \in SUBSET Fin, IsFiniteSet(T), P(T), NEW u \in Fin \ T
      PROVE  P(T \cup {u})
  <2>1. PICK m1 \in Nat : \A k \in Nat : k >= m1 => sg[k] \notin T BY <1>3
  <2>2. PICK m2 \in Nat : \A k \in Nat : k >= m2 => sg[k] # u BY <1>3
  <2>3. \A k \in Nat : k >= m1 + m2 => sg[k] \notin T \cup {u} BY <2>1, <2>2
  <2> QED BY <2>3
<1>4. P(Fin)
  <2> HIDE DEF P, Fin
  <2> QED BY <1>1, <1>2, <1>3, FS_Induction
<1>5. PICK i0 \in Nat : \A k \in Nat : k >= i0 => sg[k] \notin Fin BY <1>4
<1> QED BY <1>5

\* A pair-based behavior can be read as a walk: label each real step with one
\* of its real edges, every other step (stutter or non-real edge) as stuttering.
LEMMA PairToWalk ==
  ASSUME NEW sg, PairBehavior(sg)
  PROVE  \E lab : WalkBehavior(sg, lab)
<1>1. PICK l0 \in Label : TRUE BY Graph
<1> DEFINE Real(i) == \E l \in Label : <<sg[i], l, sg[i+1], TRUE>> \in Edge
           Pick(i) == CHOOSE l \in Label : <<sg[i], l, sg[i+1], TRUE>> \in Edge
           lab == [i \in Nat |-> IF Real(i) THEN <<Pick(i), TRUE>> ELSE <<l0, FALSE>>]
<1>2. ASSUME NEW i \in Nat
      PROVE  lab[i] \in Label \X BOOLEAN /\ StepOk(sg[i], lab[i], sg[i+1])
  <2>1. CASE Real(i)
    <3>1. Pick(i) \in Label /\ <<sg[i], Pick(i), sg[i+1], TRUE>> \in Edge BY <2>1
    <3>2. lab[i] = <<Pick(i), TRUE>> BY <2>1
    <3> HIDE DEF Pick
    <3> QED BY <3>1, <3>2 DEF StepOk
  <2>2. CASE ~Real(i)
    <3>1. sg[i] \in St /\ sg[i+1] \in St /\ PairStep(sg[i], sg[i+1]) BY DEF PairBehavior
    <3>2. sg[i+1] = sg[i]
      <4>1. CASE sg[i+1] = sg[i] BY <4>1
      <4>2. CASE sg[i+1] # sg[i]
        <5>1. PICK l \in Label, r \in BOOLEAN : <<sg[i], l, sg[i+1], r>> \in Edge
          BY <3>1, <4>2 DEF PairStep
        <5>2. r = FALSE BY <5>1, <2>2
        <5> QED BY <3>1, <5>1, <5>2, NonRealSelf
      <4> QED BY <4>1, <4>2
    <3>3. lab[i] = <<l0, FALSE>> BY <2>2
    <3> QED BY <1>1, <3>2, <3>3 DEF StepOk
  <2> QED BY <2>1, <2>2
<1>3. WalkBehavior(sg, lab)
  <2>1. lab \in [Nat -> Label \X BOOLEAN] BY <1>2
  <2> HIDE DEF lab
  <2> QED BY <1>2, <2>1 DEF WalkBehavior, PairBehavior
<1> HIDE DEF lab
<1> QED BY <1>3

\* A fair walk is a fair labelled behavior once non-real steps are relabelled "stutter".
LEMMA WalkToLab ==
  ASSUME NEW sg, NEW lab, WalkBehavior(sg, lab), \A c \in Class : WFW(c, sg, lab)
  PROVE  \E lab2 : LabBehavior(sg, lab2) /\ FairL(sg, lab2)
<1> DEFINE lab2 == [i \in Nat |-> IF lab[i][2] THEN lab[i] ELSE Stutter]
<1>1. ASSUME NEW i \in Nat PROVE lab2[i] \in Lab /\ LabStep(sg[i], lab2[i], sg[i+1])
  <2>1. lab[i] \in Label \X BOOLEAN /\ StepOk(sg[i], lab[i], sg[i+1]) BY DEF WalkBehavior
  <2>2. CASE lab[i][2]
    <3>1. lab2[i] = lab[i] BY <2>2
    <3>2. lab[i] = <<lab[i][1], lab[i][2]>> BY <2>1
    <3>3. lab[i] # Stutter BY <3>2, StutterNotPair
    <3>4. <<sg[i], lab[i][1], sg[i+1], lab[i][2]>> \in Edge BY <2>1, <2>2 DEF StepOk
    <3> QED BY <3>1, <3>3, <3>4, <2>1 DEF LabStep, Lab
  <2>3. CASE ~lab[i][2]
    <3>1. lab2[i] = Stutter BY <2>3
    <3>2. sg[i+1] = sg[i] BY <2>1, <2>3 DEF StepOk
    <3> QED BY <3>1, <3>2 DEF LabStep, Lab
  <2> QED BY <2>2, <2>3
<1>2. ASSUME NEW c, NEW j \in Nat, lab[j] = <<c, TRUE>> PROVE TakenL(c, lab2, j)
  BY <1>2 DEF TakenL
<1>3. FairL(sg, lab2)
  <2> SUFFICES ASSUME NEW c \in Class,
                      \E i \in Nat : \A j \in Nat : j >= i => En(c, sg[j]),
                      NEW i \in Nat
               PROVE  \E j \in Nat : j >= i /\ TakenL(c, lab2, j)
    BY DEF FairL
  <2>1. PICK j \in Nat : j >= i /\ lab[j] = <<c, TRUE>> BY DEF WFW
  <2> QED BY <2>1, <1>2
<1>4. LabBehavior(sg, lab2)
  <2>1. lab2 \in [Nat -> Lab] BY <1>1
  <2> HIDE DEF lab2
  <2> QED BY <1>1, <2>1 DEF LabBehavior, WalkBehavior
<1> HIDE DEF lab2
<1> QED BY <1>3, <1>4

\* Labelled fairness implies pair-based fairness (TakenL implies TakenP).
LEMMA LabFairImpliesPairFair ==
  ASSUME NEW sg, NEW lab, LabBehavior(sg, lab), FairL(sg, lab)
  PROVE  PairBehavior(sg) /\ FairP(sg)
<1>1. ASSUME NEW i \in Nat PROVE PairStep(sg[i], sg[i+1])
  <2>1. lab[i] \in Lab /\ LabStep(sg[i], lab[i], sg[i+1]) BY DEF LabBehavior
  <2>2. CASE lab[i] = Stutter BY <2>1, <2>2 DEF LabStep, PairStep
  <2>3. CASE lab[i] # Stutter
    <3>1. lab[i] \in Label \X BOOLEAN BY <2>1, <2>3 DEF Lab
    <3>2. <<sg[i], lab[i][1], sg[i+1], lab[i][2]>> \in Edge BY <2>1, <2>3 DEF LabStep
    <3> QED BY <3>1, <3>2 DEF PairStep
  <2> QED BY <2>2, <2>3
<1>2. ASSUME NEW c, NEW j \in Nat, TakenL(c, lab, j) PROVE TakenP(c, sg, j)
  <2>1. lab[j] = <<c, TRUE>> BY <1>2 DEF TakenL
  <2>2. lab[j] # Stutter BY <2>1, StutterNotPair
  <2>3. LabStep(sg[j], lab[j], sg[j+1]) BY DEF LabBehavior
  <2> QED BY <2>1, <2>2, <2>3 DEF LabStep, TakenP
<1>3. FairP(sg)
  <2> SUFFICES ASSUME NEW c \in Class,
                      \E i \in Nat : \A j \in Nat : j >= i => En(c, sg[j]),
                      NEW i \in Nat
               PROVE  \E j \in Nat : j >= i /\ TakenP(c, sg, j)
    BY DEF FairP
  <2>1. PICK j \in Nat : j >= i /\ TakenL(c, lab, j) BY DEF FairL
  <2> QED BY <2>1, <1>2
<1> QED BY <1>1, <1>3 DEF PairBehavior, LabBehavior

-----------------------------------------------------------------------------

\* (1) A pair-fair behavior never satisfying P yields a BFS witness.
THEOREM PairSound == PairViolation => BfsCheck
<1> SUFFICES ASSUME NEW sg, PairBehavior(sg), FairP(sg), \A i \in Nat : ~Good(sg[i])
             PROVE  BfsCheck
  BY DEF PairViolation
<1>1. PICK lab : WalkBehavior(sg, lab) BY PairToWalk
<1>2. ~Good(init) BY DEF PairBehavior
<1>3. \A i \in Nat : sg[i] \in BadReach BY <1>1, PrefixReach
<1>4. sg \in [Nat -> St] BY DEF PairBehavior
<1>5. PICK i0 \in Nat : \A j \in Nat : j >= i0 =>
                          \A m \in Nat : \E k \in Nat : k >= m /\ sg[k] = sg[j]
  BY <1>4, EventuallyRecurrent
<1> DEFINE x == sg[i0]
<1>6. \A j \in Nat : j >= i0 => sg[j] \in SccOf(x)
  <2> SUFFICES ASSUME NEW j \in Nat, j >= i0 PROVE sg[j] \in SccOf(x) OBVIOUS
  <2>1. Conn(x, sg[j]) BY <1>1, SegmentConn
  <2>2. PICK k \in Nat : k >= j /\ sg[k] = x BY <1>5
  <2>3. Conn(sg[j], sg[k]) BY <1>1, <2>2, SegmentConn
  <2> QED BY <1>3, <2>1, <2>2, <2>3 DEF SccOf
<1>7. ASSUME NEW c \in Class
      PROVE  \/ \E j \in Nat : j >= i0 /\ ~En(c, sg[j])
             \/ \E j \in Nat : j >= i0 /\ TakenP(c, sg, j)
  <2>1. CASE \A j \in Nat : j >= i0 => En(c, sg[j])
    BY <2>1 DEF FairP
  <2> QED BY <2>1
<1>8. x \in BadReach /\ x \in SccOf(x) BY <1>3, <1>6
<1>9. CASE Nontrivial(SccOf(x))
  <2>1. FairScc(SccOf(x))
    <3> SUFFICES ASSUME NEW c \in Class
                 PROVE  \/ \E u, v \in SccOf(x) : <<u, c, v, TRUE>> \in Edge
                        \/ \E u \in SccOf(x) : ~En(c, u)
      BY DEF FairScc
    <3>1. CASE \E j \in Nat : j >= i0 /\ ~En(c, sg[j]) BY <3>1, <1>6
    <3>2. CASE \E j \in Nat : j >= i0 /\ TakenP(c, sg, j)
      <4>1. PICK j \in Nat : j >= i0 /\ TakenP(c, sg, j) BY <3>2
      <4>2. sg[j] \in SccOf(x) /\ sg[j+1] \in SccOf(x) BY <4>1, <1>6
      <4> QED BY <4>1, <4>2 DEF TakenP
    <3> QED BY <3>1, <3>2, <1>7
  <2> QED BY <1>2, <1>8, <1>9, <2>1 DEF BfsCheck
<1>10. CASE ~Nontrivial(SccOf(x))
  \* The behavior is eventually constant at x, which has no real self-loop.
  <2>1. \A j \in Nat : j >= i0 => sg[j] = x BY <1>6, <1>8, <1>10 DEF Nontrivial
  <2>2. ASSUME NEW c \in Class PROVE ~En(c, x)
    <3>1. CASE \E j \in Nat : j >= i0 /\ ~En(c, sg[j]) BY <3>1, <2>1
    <3>2. CASE \E j \in Nat : j >= i0 /\ TakenP(c, sg, j)
      <4>1. PICK j \in Nat : j >= i0 /\ TakenP(c, sg, j) BY <3>2
      <4>2. sg[j] = x /\ sg[j+1] = x BY <4>1, <2>1
      <4>3. <<x, c, x, TRUE>> \in Edge /\ c \in Label BY <4>1, <4>2, Graph DEF TakenP
      <4> QED BY <4>3, <1>8, <1>10 DEF Nontrivial
    <3> QED BY <3>1, <3>2, <1>7
  <2> QED BY <1>2, <1>8, <2>2 DEF BfsCheck
<1> QED BY <1>9, <1>10

\* (2) A BFS witness yields a labelled-fair behavior never satisfying P.
THEOREM LabComplete == BfsCheck => LabViolation
<1>1. BfsCheck => WalkViolation
  <2> SUFFICES ASSUME BfsCheck PROVE WalkViolation OBVIOUS
  <2>1. CASE \E u \in BadReach : \A c \in Class : ~En(c, u)
    <3>1. PICK u \in BadReach : \A c \in Class : ~En(c, u) BY <2>1
    <3>2. u \in SccOf(u) BY SelfConn DEF SccOf
    <3>3. FairScc(SccOf(u)) BY <3>1, <3>2 DEF FairScc
    <3> QED BY <3>3, ClosedWalk, Lasso
  <2>2. CASE \E x \in BadReach : Nontrivial(SccOf(x)) /\ FairScc(SccOf(x))
    BY <2>2, ClosedWalk, Lasso
  <2> QED BY <2>1, <2>2 DEF BfsCheck
<1>2. WalkViolation => LabViolation
  BY WalkToLab DEF WalkViolation, LabViolation
<1> QED BY <1>1, <1>2

THEOREM LabImpliesPair == LabViolation => PairViolation
BY LabFairImpliesPairFair DEF LabViolation, PairViolation

THEOREM FairSccCorrect ==
  /\ PairViolation <=> BfsCheck
  /\ LabViolation <=> BfsCheck
BY PairSound, LabComplete, LabImpliesPair

=============================================================================
