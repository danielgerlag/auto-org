-------------------------- MODULE PerKeyInduction --------------------------
(***************************************************************************)
(* Soundness of the per-key induction rule behind `aorg prove`            *)
(* (src/core/AutoOrg.Verify/Induction/InductiveInvariantProver.cs).        *)
(*                                                                         *)
(* The prover checks, for the conjunction Inv of the per-actor invariants  *)
(* it proves together (the Houdini survivors):                             *)
(*   (1) Inv holds on the default state                (InitInv);          *)
(*   (2) every handler run that starts in an Inv state commits an Inv      *)
(*       state.  Reentrant handlers are split at every suspension point    *)
(*       (judge / extern / pre-commit call); at each one the encoder       *)
(*       havocs the state, assumes Inv on it, and re-applies the turn's    *)
(*       pending writes with the kernel's rebase (SymbolicEncoder.cs,      *)
(*       "resume on an arbitrary committed state").                        *)
(* The encoder checks (2) over whole handler paths.  Because a resumed     *)
(* segment depends only on its continuation (remaining statements, locals, *)
(* pending writes) and the rebased draft, the path check is equivalent to  *)
(* the segment conditions StartOK / ResumeOK below, with SuspOK the set of *)
(* suspension points the encoder's unrolling reaches.                      *)
(*                                                                         *)
(* The runtime (OrgFabricEngine.ExecuteActorTurnAsync, OrgActorGrain) runs *)
(* each segment under the per-key actor lock, releases the lock while a    *)
(* reentrant turn awaits its effect, and on resume calls                   *)
(* TurnSession.RebaseState(latest committed state).  Other keys' turns and *)
(* other turns of the same key interleave arbitrarily; messages and effect *)
(* results are demonic (any outcome the handler relation allows).          *)
(*                                                                         *)
(* THEOREM Soundness: under (1) and (2), every reachable committed state   *)
(* of every key satisfies Inv, for every interleaving.                     *)
(*                                                                         *)
(* Part 2 proves the properties of the kernel's concrete RebaseState that  *)
(* the reentrancy model relies on (idempotence, frame, no lost `+=`).      *)
(***************************************************************************)
EXTENDS TLAPS

CONSTANTS
    Key,        \* correlation keys (actor instances)
    State,      \* abstract state of one actor instance (all its fields)
    Cont,       \* continuation points: remaining statements + locals
    Writes,     \* a suspended turn's pending writes (field writes and `+=` additions)
    TurnId,     \* identities of in-flight turns
    Inv,        \* the invariants proven together, as a set of states
    InitState,  \* the field defaults
    Rebase(_, _),          \* TurnSession.RebaseState(fresh committed, pending writes)
    StartCommits(_, _),    \* first segment from committed s commits one of these states
    StartSuspends(_, _),   \* ... or suspends at one of these <<cont, writes>>
    ResCommits(_, _, _),   \* resumed segment (key, cont, draft) commits one of these
    ResSuspends(_, _, _),  \* ... or suspends again at one of these <<cont, writes>>
    SuspOK                 \* suspension points reached by the encoder's unrolling

None == CHOOSE x : x \notin [key : Key, cont : Cont, w : Writes]
Susp == [key : Key, cont : Cont, w : Writes]

ASSUME TypeAssumptions ==
    /\ Inv \subseteq State
    /\ InitState \in State
    /\ SuspOK \subseteq Key \X Cont \X Writes
    /\ \A r \in State, w \in Writes : Rebase(r, w) \in State
    /\ \A k \in Key, s \in State :
          /\ StartCommits(k, s) \subseteq State
          /\ StartSuspends(k, s) \subseteq Cont \X Writes
    /\ \A k \in Key, c \in Cont, d \in State :
          /\ ResCommits(k, c, d) \subseteq State
          /\ ResSuspends(k, c, d) \subseteq Cont \X Writes

(* (1) Base case: InductiveInvariantProver evaluates Inv on the defaults.  *)
ASSUME InitInv == InitState \in Inv

(* (2a) Step case, first segment: from an Inv state every commit is Inv,   *)
(*      and every suspension is a point the encoder continues from.        *)
ASSUME StartOK ==
    \A k \in Key, s \in Inv :
        /\ StartCommits(k, s) \subseteq Inv
        /\ \A p \in StartSuspends(k, s) : <<k, p[1], p[2]>> \in SuspOK

(* (2b) Step case, resumed segment: on Rebase(r, w) for an arbitrary Inv   *)
(*      state r (the encoder's havoc + assume Inv + rebase).               *)
ASSUME ResumeOK ==
    \A q \in SuspOK, r \in Inv :
        LET k == q[1]  c == q[2]  w == q[3]  d == Rebase(r, w) IN
        /\ ResCommits(k, c, d) \subseteq Inv
        /\ \A p \in ResSuspends(k, c, d) : <<k, p[1], p[2]>> \in SuspOK

VARIABLES committed, susp
vars == <<committed, susp>>

TypeOK ==
    /\ committed \in [Key -> State]
    /\ susp \in [TurnId -> Susp \cup {None}]

Init ==
    /\ committed = [k \in Key |-> InitState]
    /\ susp = [t \in TurnId |-> None]

(* A turn starts on the committed state under the key's lock.  It commits, *)
(* suspends (a reentrant turn releasing the lock), or rolls back.          *)
BeginTurn(k, t) ==
    /\ susp[t] = None
    /\ \/ \E s2 \in StartCommits(k, committed[k]) :
              /\ committed' = [committed EXCEPT ![k] = s2]
              /\ UNCHANGED susp
       \/ \E p \in StartSuspends(k, committed[k]) :
              /\ susp' = [susp EXCEPT ![t] = [key |-> k, cont |-> p[1], w |-> p[2]]]
              /\ UNCHANGED committed
       \/ UNCHANGED vars

(* Re-acquire the lock, rebase onto the latest committed state, continue.  *)
ResumeTurn(t) ==
    /\ susp[t] # None
    /\ LET k == susp[t].key
           d == Rebase(committed[k], susp[t].w)
       IN \/ \E s2 \in ResCommits(k, susp[t].cont, d) :
                 /\ committed' = [committed EXCEPT ![k] = s2]
                 /\ susp' = [susp EXCEPT ![t] = None]
          \/ \E p \in ResSuspends(k, susp[t].cont, d) :
                 /\ susp' = [susp EXCEPT ![t] = [key |-> k, cont |-> p[1], w |-> p[2]]]
                 /\ UNCHANGED committed
          \/ /\ susp' = [susp EXCEPT ![t] = None]
             /\ UNCHANGED committed

Next == \E t \in TurnId : (\E k \in Key : BeginTurn(k, t)) \/ ResumeTurn(t)

Spec == Init /\ [][Next]_vars

AllInv == \A k \in Key : committed[k] \in Inv

IndInv ==
    /\ TypeOK
    /\ AllInv
    /\ \A t \in TurnId : susp[t] # None =>
          <<susp[t].key, susp[t].cont, susp[t].w>> \in SuspOK

LEMMA NoneNotSusp == None \notin Susp
  BY NoSetContainsEverything DEF None, Susp

LEMMA InitIndInv == Init => IndInv
  BY TypeAssumptions, InitInv, NoneNotSusp DEF Init, IndInv, TypeOK, AllInv

LEMMA BeginPreserves ==
    ASSUME IndInv, NEW k \in Key, NEW t \in TurnId, BeginTurn(k, t)
    PROVE  IndInv'
  <1>1. committed[k] \in Inv
    BY DEF IndInv, AllInv
  <1>2. CASE \E s2 \in StartCommits(k, committed[k]) :
              /\ committed' = [committed EXCEPT ![k] = s2]
              /\ UNCHANGED susp
    <2>1. PICK s2 \in StartCommits(k, committed[k]) :
              /\ committed' = [committed EXCEPT ![k] = s2]
              /\ UNCHANGED susp
      BY <1>2
    <2>2. s2 \in Inv
      BY <1>1, <2>1, StartOK
    <2>. QED
      BY <2>1, <2>2, TypeAssumptions DEF IndInv, TypeOK, AllInv
  <1>3. CASE \E p \in StartSuspends(k, committed[k]) :
              /\ susp' = [susp EXCEPT ![t] = [key |-> k, cont |-> p[1], w |-> p[2]]]
              /\ UNCHANGED committed
    <2>1. PICK p \in StartSuspends(k, committed[k]) :
              /\ susp' = [susp EXCEPT ![t] = [key |-> k, cont |-> p[1], w |-> p[2]]]
              /\ UNCHANGED committed
      BY <1>3
    <2>2. <<k, p[1], p[2]>> \in SuspOK /\ p \in Cont \X Writes
      BY <1>1, <2>1, StartOK, TypeAssumptions DEF IndInv, TypeOK
    <2>3. [key |-> k, cont |-> p[1], w |-> p[2]] \in Susp
      BY <2>2 DEF Susp
    <2>. QED
      BY <2>1, <2>2, <2>3 DEF IndInv, TypeOK, AllInv
  <1>4. CASE UNCHANGED vars
    BY <1>4 DEF IndInv, TypeOK, AllInv, vars
  <1>. QED
    BY <1>2, <1>3, <1>4 DEF BeginTurn

LEMMA ResumePreserves ==
    ASSUME IndInv, NEW t \in TurnId, ResumeTurn(t)
    PROVE  IndInv'
  <1>. DEFINE k == susp[t].key
              d == Rebase(committed[k], susp[t].w)
  <1>1. /\ susp[t] \in Susp
        /\ k \in Key
        /\ committed[k] \in Inv
        /\ <<k, susp[t].cont, susp[t].w>> \in SuspOK
    BY DEF ResumeTurn, IndInv, TypeOK, AllInv, Susp
  <1>2. /\ ResCommits(k, susp[t].cont, d) \subseteq Inv
        /\ \A p \in ResSuspends(k, susp[t].cont, d) : <<k, p[1], p[2]>> \in SuspOK
    BY <1>1, ResumeOK
  <1>3. /\ d \in State
        /\ ResSuspends(k, susp[t].cont, d) \subseteq Cont \X Writes
    BY <1>1, TypeAssumptions DEF Susp
  <1>4. CASE \E s2 \in ResCommits(k, susp[t].cont, d) :
                 /\ committed' = [committed EXCEPT ![k] = s2]
                 /\ susp' = [susp EXCEPT ![t] = None]
    BY <1>1, <1>2, <1>4, TypeAssumptions DEF IndInv, TypeOK, AllInv
  <1>5. CASE \E p \in ResSuspends(k, susp[t].cont, d) :
                 /\ susp' = [susp EXCEPT ![t] = [key |-> k, cont |-> p[1], w |-> p[2]]]
                 /\ UNCHANGED committed
    <2>1. PICK p \in ResSuspends(k, susp[t].cont, d) :
                 /\ susp' = [susp EXCEPT ![t] = [key |-> k, cont |-> p[1], w |-> p[2]]]
                 /\ UNCHANGED committed
      BY <1>5
    <2>2. [key |-> k, cont |-> p[1], w |-> p[2]] \in Susp
      BY <1>1, <1>3, <2>1 DEF Susp
    <2>. QED
      BY <1>2, <2>1, <2>2 DEF IndInv, TypeOK, AllInv
  <1>6. CASE /\ susp' = [susp EXCEPT ![t] = None]
             /\ UNCHANGED committed
    BY <1>6 DEF IndInv, TypeOK, AllInv
  <1>. QED
    BY <1>4, <1>5, <1>6 DEF ResumeTurn

LEMMA StepIndInv == IndInv /\ [Next]_vars => IndInv'
  <1>. SUFFICES ASSUME IndInv, [Next]_vars PROVE IndInv'
    OBVIOUS
  <1>1. CASE Next
    BY <1>1, BeginPreserves, ResumePreserves DEF Next
  <1>2. CASE UNCHANGED vars
    BY <1>2 DEF IndInv, TypeOK, AllInv, vars
  <1>. QED
    BY <1>1, <1>2

THEOREM Soundness == Spec => []AllInv
  <1>1. Spec => []IndInv
    BY InitIndInv, StepIndInv, PTL DEF Spec
  <1>2. IndInv => AllInv
    BY DEF IndInv
  <1>. QED
    BY <1>1, <1>2, PTL

-----------------------------------------------------------------------------
(***************************************************************************)
(* Part 2: the kernel's concrete rebase (OrgStepKernel.cs,                 *)
(* TurnSession.RebaseState).  A turn records every plain assignment to a   *)
(* state field in _preSuspendFieldWrites (last value wins; a plain write   *)
(* drops earlier `+=` records for that field) and every `field += x` in    *)
(* _preSuspendSetAdds.  On resume the fresh committed state gets the       *)
(* recorded writes, then the recorded additions are unioned into set       *)
(* fields.  Writes are never cleared, so a turn with several suspension    *)
(* points re-applies all of them at every resume.                          *)
(***************************************************************************)
CONSTANTS Field, SetField, Elem, Val

ASSUME FieldAssumptions == SetField \subseteq Field

FieldState == [Field -> Val \cup SUBSET Elem]

KWrites == [writes : [Field -> Val \cup SUBSET Elem], written : SUBSET Field,
            adds : [SetField -> SUBSET Elem]]

KRebase(r, w) ==
    [f \in Field |->
        LET base == IF f \in w.written THEN w.writes[f] ELSE r[f]
        IN  IF f \in SetField THEN base \cup w.adds[f] ELSE base]

(* Re-applying the same pending writes at a later resume changes nothing:  *)
(* pre-yield writes take effect once, however many suspension points.      *)
THEOREM RebaseIdempotent ==
    ASSUME NEW r \in FieldState, NEW w \in KWrites,
           \A f \in SetField : f \in w.written => w.writes[f] \in SUBSET Elem,
           \A f \in SetField : r[f] \in SUBSET Elem
    PROVE  KRebase(KRebase(r, w), w) = KRebase(r, w)
  BY FieldAssumptions DEF KRebase, FieldState, KWrites

(* Fields the suspended turn did not touch keep the interleaved turns'     *)
(* committed values.                                                       *)
THEOREM RebaseFrame ==
    ASSUME NEW r \in FieldState, NEW w \in KWrites, NEW f \in Field,
           f \notin w.written, f \in SetField => w.adds[f] = {}
    PROVE  KRebase(r, w)[f] = r[f]
  BY DEF KRebase

(* No lost `+=`: both the interleaved turns' additions (in the fresh       *)
(* committed set) and this turn's own additions survive the rebase.        *)
THEOREM RebaseNoLostAdd ==
    ASSUME NEW r \in FieldState, NEW w \in KWrites, NEW f \in SetField,
           f \notin w.written
    PROVE  KRebase(r, w)[f] = r[f] \cup w.adds[f]
  BY FieldAssumptions DEF KRebase

(* A plain write before the yield wins over interleaved writes to the same *)
(* field (last-writer-wins by commit order of the resumed turn).           *)
THEOREM RebaseWriteWins ==
    ASSUME NEW r \in FieldState, NEW w \in KWrites, NEW f \in Field \ SetField,
           f \in w.written
    PROVE  KRebase(r, w)[f] = w.writes[f]
  BY DEF KRebase

(* The rebased draft is a well-typed state, so the generic Rebase of Part 1 *)
(* may be instantiated with KRebase.                                       *)
THEOREM RebaseTyped ==
    ASSUME NEW r \in FieldState, NEW w \in KWrites,
           \A f \in SetField : f \in w.written => w.writes[f] \in SUBSET Elem,
           \A f \in SetField : r[f] \in SUBSET Elem
    PROVE  KRebase(r, w) \in FieldState
  BY FieldAssumptions DEF KRebase, FieldState, KWrites
=============================================================================
