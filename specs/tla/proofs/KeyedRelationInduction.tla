----------------------- MODULE KeyedRelationInduction -----------------------
(***************************************************************************)
(* Soundness of same-key relational induction behind `aorg prove`          *)
(* (src/core/AutoOrg.Verify/Induction/CorrelationKeyProver.cs).            *)
(*                                                                         *)
(* A claim `invariant N: forall a in A, b in B same key: P` relates        *)
(* the instances of the bound actors at one correlation key (LState: their *)
(* fields, defaults before an instance exists) and aggregates of the       *)
(* pending tracked envelopes addressed to bound actors at that key:        *)
(* in_flight(M) (a count) and in_flight(M.f) (a sum of an Int field).      *)
(* Each aggregate term t is an additive measure Mu(t, _) of the pending    *)
(* envelopes of type MsgOf(t) at key k.                                     *)
(*                                                                         *)
(* The prover checks, for the relation Rel:                                *)
(*   InitOK    Rel holds for fresh keys: defaults, nothing in flight;      *)
(*   StepOK    a committed turn of a bound actor at k that consumes at     *)
(*             most one pending envelope C and emits envelopes E, all      *)
(*             addressed to key k, preserves Rel with the aggregates       *)
(*             updated by  a - Delta(C) + Delta(E);                        *)
(*   DiscardOK a rolled-back delivery that discards its pending envelope   *)
(*             preserves Rel.                                              *)
(* Both checks may assume any fact true of the aggregates of a finite      *)
(* pending set (StepOK quantifies over such sets), and the proven          *)
(* per-actor invariants (LocalInv, established by PerKeyInduction).        *)
(*                                                                         *)
(* The fragment conditions map every runtime step onto BoundTurn, Discard  *)
(* or a stutter of (loc, pend): tracked messages are only accepted from    *)
(* bound actors, every tracked emit to a bound actor carries the sender's  *)
(* key (solver-checked), every such route is authorized, and deliveries    *)
(* of untracked messages consume nothing tracked.                          *)
(*                                                                         *)
(* THEOREM Soundness: every reachable state satisfies Rel at every key,    *)
(* for every interleaving, with no bound on keys or pending envelopes.     *)
(* Part 2 proves the aggregate update (AggUpdate) for any additive         *)
(* measure, and that Cardinality (in_flight(M)) is one.                    *)
(***************************************************************************)
EXTENDS Integers, FiniteSets, FiniteSetTheorems, TLAPS

CONSTANTS
    Key,          \* correlation keys
    LState,       \* the bound instances' fields at one key
    InitL,        \* their defaults
    Env,          \* tracked envelopes (unique identities)
    KeyOf(_),     \* the key a tracked envelope is routed to
    TypeOf(_),    \* its message type
    Track,        \* aggregate terms the relation reads
    MsgOf(_),     \* the message type an aggregate term ranges over
    Mu(_, _),     \* Mu(t, S): the term's value on a finite set S of envelopes
    Rel,          \* the relation, as a set of <<local state, aggregates>>
    LocalInv,     \* proven per-actor invariants, as a set of local states
    Turn(_, _, _, _, _),  \* Turn(k, l, C, l2, E): a committed turn at k
    Rollback(_, _, _)     \* Rollback(k, l, e): delivering e at k can roll back

ASSUME TypeAssumptions ==
    /\ InitL \in LState
    /\ Rel \subseteq LState \X [Track -> Int]
    /\ LocalInv \subseteq LState
    /\ \A t \in Track, S \in SUBSET Env : IsFiniteSet(S) => Mu(t, S) \in Int

(* Mu is additive over disjoint finite sets (a count, or a sum of weights). *)
ASSUME MuAdditive ==
    \A t \in Track, S \in SUBSET Env, T \in SUBSET Env :
        IsFiniteSet(S) /\ IsFiniteSet(T) /\ S \cap T = {} => Mu(t, S \cup T) = Mu(t, S) + Mu(t, T)

At(t, S, k) == {e \in S : TypeOf(e) = MsgOf(t) /\ KeyOf(e) = k}
Agg(S, k) == [t \in Track |-> Mu(t, At(t, S, k))]
Upd(a, C, E, k) == [t \in Track |-> a[t] - Mu(t, At(t, C, k)) + Mu(t, At(t, E, k))]
Zero == [t \in Track |-> 0]

(* A turn consumes no envelope or one pending envelope, and emits fresh envelopes, all at its own key. *)
TurnShape(k, P, C, E) ==
    /\ IsFiniteSet(E)
    /\ C \subseteq P /\ (C = {} \/ \E e \in C : C = {e})
    /\ E \cap P = {}
    /\ \A e \in C \cup E : KeyOf(e) = k

ASSUME InitOK == /\ <<InitL, Zero>> \in Rel
                 /\ InitL \in LocalInv
                 /\ \A t \in Track : Mu(t, {}) = 0

ASSUME StepOK ==
    \A k \in Key, l \in LocalInv, P \in SUBSET Env, C \in SUBSET Env, l2 \in LState, E \in SUBSET Env :
        IsFiniteSet(P) /\ TurnShape(k, P, C, E) /\ <<l, Agg(P, k)>> \in Rel /\ Turn(k, l, C, l2, E)
            => /\ <<l2, Upd(Agg(P, k), C, E, k)>> \in Rel
               /\ l2 \in LocalInv

ASSUME DiscardOK ==
    \A k \in Key, l \in LocalInv, P \in SUBSET Env : \A e \in P :
        IsFiniteSet(P) /\ KeyOf(e) = k /\ <<l, Agg(P, k)>> \in Rel /\ Rollback(k, l, e)
            => <<l, Agg(P \ {e}, k)>> \in Rel

-----------------------------------------------------------------------------
(* Part 2: the ghost aggregates follow the per-key update rule.            *)

LEMMA AtSubset == \A t, S, k : At(t, S, k) \subseteq S
  BY DEF At

LEMMA MuDifference ==
    ASSUME NEW t \in Track, NEW S \in SUBSET Env, NEW T \in SUBSET Env, IsFiniteSet(S), T \subseteq S
    PROVE  Mu(t, S \ T) = Mu(t, S) - Mu(t, T)
  <1>1. IsFiniteSet(T) /\ IsFiniteSet(S \ T)
    BY FS_Subset, FS_Difference
  <1>2. S = (S \ T) \cup T /\ (S \ T) \cap T = {}
    OBVIOUS
  <1>3. Mu(t, S) = Mu(t, S \ T) + Mu(t, T)
    BY <1>1, <1>2, MuAdditive
  <1>4. Mu(t, S \ T) \in Int /\ Mu(t, T) \in Int
    BY <1>1, TypeAssumptions
  <1>. QED
    BY <1>3, <1>4

THEOREM AggUpdate ==
    ASSUME NEW k \in Key, NEW P \in SUBSET Env, IsFiniteSet(P),
           NEW C \in SUBSET Env, NEW E \in SUBSET Env, TurnShape(k, P, C, E)
    PROVE  /\ IsFiniteSet((P \ C) \cup E)
           /\ Agg((P \ C) \cup E, k) = Upd(Agg(P, k), C, E, k)
           /\ \A k2 \in Key \ {k} : Agg((P \ C) \cup E, k2) = Agg(P, k2)
  <1>1. IsFiniteSet(C) /\ IsFiniteSet(E) /\ IsFiniteSet(P \ C) /\ IsFiniteSet((P \ C) \cup E)
    BY FS_Subset, FS_Difference, FS_Union DEF TurnShape
  <1>2. ASSUME NEW t \in Track
        PROVE  Mu(t, At(t, (P \ C) \cup E, k)) = Mu(t, At(t, P, k)) - Mu(t, At(t, C, k)) + Mu(t, At(t, E, k))
    <2>0. /\ At(t, P, k) \in SUBSET Env /\ At(t, C, k) \in SUBSET Env /\ At(t, E, k) \in SUBSET Env
          /\ At(t, P, k) \ At(t, C, k) \in SUBSET Env
      BY DEF At
    <2>1. At(t, (P \ C) \cup E, k) = (At(t, P, k) \ At(t, C, k)) \cup At(t, E, k)
      BY DEF At, TurnShape
    <2>2. (At(t, P, k) \ At(t, C, k)) \cap At(t, E, k) = {}
      BY DEF At, TurnShape
    <2>3. IsFiniteSet(At(t, P, k)) /\ IsFiniteSet(At(t, E, k)) /\ IsFiniteSet(At(t, P, k) \ At(t, C, k))
          /\ At(t, C, k) \subseteq At(t, P, k)
      BY <1>1, FS_Subset, FS_Difference, AtSubset DEF At, TurnShape
    <2>4. Mu(t, At(t, P, k) \ At(t, C, k)) = Mu(t, At(t, P, k)) - Mu(t, At(t, C, k))
      BY <2>0, <2>3, MuDifference
    <2>5. Mu(t, At(t, (P \ C) \cup E, k)) = Mu(t, At(t, P, k) \ At(t, C, k)) + Mu(t, At(t, E, k))
      BY <2>0, <2>1, <2>2, <2>3, MuAdditive
    <2>6. Mu(t, At(t, P, k)) \in Int /\ Mu(t, At(t, C, k)) \in Int /\ Mu(t, At(t, E, k)) \in Int
      BY <2>0, <2>3, <1>1, FS_Subset, TypeAssumptions
    <2>. QED
      BY <2>4, <2>5, <2>6
  <1>3. ASSUME NEW k2 \in Key \ {k}, NEW t \in Track
        PROVE  At(t, (P \ C) \cup E, k2) = At(t, P, k2)
    BY DEF At, TurnShape
  <1>4. Agg((P \ C) \cup E, k) = Upd(Agg(P, k), C, E, k)
    BY <1>2 DEF Agg, Upd
  <1>5. \A k2 \in Key \ {k} : Agg((P \ C) \cup E, k2) = Agg(P, k2)
    BY <1>3 DEF Agg
  <1>. QED
    BY <1>1, <1>4, <1>5

(* in_flight(M) is a count: Cardinality is additive over disjoint finite sets. *)
THEOREM CountIsAdditive ==
    ASSUME NEW S, NEW T, IsFiniteSet(S), IsFiniteSet(T), S \cap T = {}
    PROVE  Cardinality(S \cup T) = Cardinality(S) + Cardinality(T)
  <1>1. Cardinality(S \cup T) = Cardinality(S) + Cardinality(T) - Cardinality(S \cap T)
    BY FS_Union
  <1>2. Cardinality(S \cap T) = 0
    BY FS_EmptySet
  <1>3. Cardinality(S) \in Nat /\ Cardinality(T) \in Nat
    BY FS_CardinalityType
  <1>. QED
    BY <1>1, <1>2, <1>3

-----------------------------------------------------------------------------
(* Part 1: every interleaving of turns at any keys preserves Rel at every key. *)

VARIABLES loc, pend
vars == <<loc, pend>>

Init == loc = [k \in Key |-> InitL] /\ pend = {}

BoundTurn(k) ==
    \E C \in SUBSET Env, l2 \in LState, E \in SUBSET Env :
        /\ TurnShape(k, pend, C, E)
        /\ Turn(k, loc[k], C, l2, E)
        /\ loc' = [loc EXCEPT ![k] = l2]
        /\ pend' = (pend \ C) \cup E

Discard(k) ==
    \E e \in pend :
        /\ KeyOf(e) = k
        /\ Rollback(k, loc[k], e)
        /\ pend' = pend \ {e}
        /\ UNCHANGED loc

Next == \E k \in Key : BoundTurn(k) \/ Discard(k)

Spec == Init /\ [][Next]_vars

AllRel == \A k \in Key : <<loc[k], Agg(pend, k)>> \in Rel

IndInv ==
    /\ loc \in [Key -> LocalInv]
    /\ pend \in SUBSET Env /\ IsFiniteSet(pend)
    /\ AllRel

LEMMA InitIndInv == Init => IndInv
  <1>. SUFFICES ASSUME Init PROVE IndInv
    OBVIOUS
  <1>1. \A k \in Key : Agg({}, k) = Zero
    <2>. SUFFICES ASSUME NEW k \in Key, NEW t \in Track PROVE Mu(t, At(t, {}, k)) = 0
      BY DEF Agg, Zero
    <2>1. At(t, {}, k) = {}
      BY DEF At
    <2>. QED
      BY <2>1, InitOK
  <1>. QED
    BY <1>1, InitOK, FS_EmptySet DEF Init, IndInv, AllRel

LEMMA TurnPreserves ==
    ASSUME IndInv, NEW k \in Key, BoundTurn(k)
    PROVE  IndInv'
  <1>1. PICK C \in SUBSET Env, l2 \in LState, E \in SUBSET Env :
            /\ TurnShape(k, pend, C, E)
            /\ Turn(k, loc[k], C, l2, E)
            /\ loc' = [loc EXCEPT ![k] = l2]
            /\ pend' = (pend \ C) \cup E
    BY DEF BoundTurn
  <1>2. /\ IsFiniteSet(pend')
        /\ Agg(pend', k) = Upd(Agg(pend, k), C, E, k)
        /\ \A k2 \in Key \ {k} : Agg(pend', k2) = Agg(pend, k2)
    BY <1>1, AggUpdate DEF IndInv
  <1>3. /\ <<l2, Upd(Agg(pend, k), C, E, k)>> \in Rel
        /\ l2 \in LocalInv
    BY <1>1, StepOK DEF IndInv, AllRel
  <1>. QED
    BY <1>1, <1>2, <1>3 DEF IndInv, AllRel

LEMMA DiscardPreserves ==
    ASSUME IndInv, NEW k \in Key, Discard(k)
    PROVE  IndInv'
  <1>1. PICK e \in pend : KeyOf(e) = k /\ Rollback(k, loc[k], e) /\ pend' = pend \ {e} /\ UNCHANGED loc
    BY DEF Discard
  <1>2. TurnShape(k, pend, {e}, {})
    BY <1>1, FS_EmptySet DEF TurnShape, IndInv
  <1>3. pend \ {e} = (pend \ {e}) \cup {}
    OBVIOUS
  <1>4. /\ IsFiniteSet(pend')
        /\ \A k2 \in Key \ {k} : Agg(pend', k2) = Agg(pend, k2)
    BY <1>1, <1>2, <1>3, AggUpdate DEF IndInv
  <1>5. <<loc[k], Agg(pend \ {e}, k)>> \in Rel
    BY <1>1, DiscardOK DEF IndInv, AllRel
  <1>. QED
    BY <1>1, <1>4, <1>5 DEF IndInv, AllRel

LEMMA StepIndInv == IndInv /\ [Next]_vars => IndInv'
  <1>. SUFFICES ASSUME IndInv, [Next]_vars PROVE IndInv'
    OBVIOUS
  <1>1. CASE Next
    BY <1>1, TurnPreserves, DiscardPreserves DEF Next
  <1>2. CASE UNCHANGED vars
    BY <1>2 DEF IndInv, AllRel, vars
  <1>. QED
    BY <1>1, <1>2

THEOREM Soundness == Spec => []AllRel
  <1>1. Spec => []IndInv
    BY InitIndInv, StepIndInv, PTL DEF Spec
  <1>2. IndInv => AllRel
    BY DEF IndInv
  <1>. QED
    BY <1>1, <1>2, PTL
=============================================================================
