-------------------------- MODULE AssumeGuarantee --------------------------
(***************************************************************************)
(* Soundness of circular assume/guarantee contracts in `aorg prove`       *)
(* (src/core/AutoOrg.Verify/Induction/InductiveInvariantProver.cs).        *)
(*                                                                         *)
(* A guarantee `forall m in M: G` of domain d is proven at every `emit M`  *)
(* in d's actors, with the actors' proven invariants as hypotheses and the *)
(* actors' own applicable assumptions on their inputs (ProveGuarantee,     *)
(* CheckEmits).  It is reported violated if an agent listed in d declares  *)
(* an emit of M.  An assumption `forall m in M: A` of domain c constrains  *)
(* the payload of a handler of c only when (ApplicableAssumptions):        *)
(*   c imports M, the handler has at least one allowed sender, and every   *)
(*   allowed sender is a declared actor or agent whose domain is a peer    *)
(*   d # c that exports M.                                                 *)
(* It is discharged (DischargeAssumption) when every peer domain d # c     *)
(* exporting M has predicate guarantees on M, all proven, whose            *)
(* conjunction entails A.  Proofs resting on an undischarged assumption,   *)
(* or on an invalidated guarantee, are downgraded to a fixpoint            *)
(* (PropagateAssumptionFailures).  So when everything is reported proven:  *)
(* TurnOK, AgentOK and Discharge below hold.                               *)
(*                                                                         *)
(* Inferred sender contracts (SenderContracts.cs) are per-actor            *)
(* guarantees SGuar[a][m], proven at every `emit m` of actor a under the   *)
(* same hypotheses (FilterEmits).  A handler assumes them only when every  *)
(* allowed sender is an actor with a contract for the message (SGate,      *)
(* ContractGate), as the disjunction over those senders.  An actor that    *)
(* never emits m has the empty contract.  Stratum 2 contracts are proven   *)
(* under the sender's invariants proven with stratum 1 contracts only;     *)
(* Inv below can be taken as the intersection of those Houdini-closed      *)
(* sets with the final ones, which is again inductive, so TurnOK holds.    *)
(*                                                                         *)
(* No acyclicity is assumed: domains may assume each other's guarantees.   *)
(* THEOREM Soundness: every committed state satisfies its actor's          *)
(* invariants, every message an actor sends satisfies its domain's         *)
(* guarantees, and every message a gated handler accepts satisfies the     *)
(* assumption -- the "induction over message causality" is the inductive  *)
(* invariant IndInv over the set of all messages ever sent.                *)
(*                                                                         *)
(* Trusted (not modelled): sender names are authentic (an external client  *)
(* cannot send as an actor or agent); agents can only emit their declared  *)
(* routes (OrgFabricEngine.BuildAgentCapabilityTools); payloads carry      *)
(* values of their declared types.  Ill-typed actor emits make the         *)
(* guarantee UNSUPPORTED in the prover, so they never reach TurnOK.        *)
(* Reentrant turns are atomic here; PerKeyInduction justifies that.        *)
(***************************************************************************)
EXTENDS TLAPS

CONSTANTS
    Domain, NoDomain,
    Actor, Agent, External,       \* principals; External = any undeclared sender
    MsgType, Payload, Key, State,
    Handler, HActor, HMsg, Allowed, \* handler h of actor HActor[h] on HMsg[h] from Allowed[h]
    dom,                          \* DomainOf: actor/agent -> its domain or NoDomain
    Exports, Imports,             \* per domain
    GuarMsgs, Guar,               \* messages with all guarantees proven; their conjunction
    AssmMsgs, Assm,               \* messages with assumptions; their conjunction
    AgentEmits,                   \* declared agent emit routes
    SGuarMsgs, SGuar,             \* per actor: messages with inferred contracts; the contract
    Inv, InitState,               \* per actor
    Turn(_, _, _, _)              \* Turn(h, k, s, p): outcomes <<s2, emitted set>>

Sender == Actor \cup Agent \cup External

ASSUME Types ==
    /\ NoDomain \notin Domain
    /\ Actor \cap Agent = {}
    /\ External \cap (Actor \cup Agent) = {}
    /\ HActor \in [Handler -> Actor]
    /\ HMsg \in [Handler -> MsgType]
    /\ Allowed \in [Handler -> SUBSET Sender]
    /\ dom \in [Actor \cup Agent -> Domain \cup {NoDomain}]
    /\ Exports \in [Domain -> SUBSET MsgType]
    /\ Imports \in [Domain -> SUBSET MsgType]
    /\ GuarMsgs \in [Domain -> SUBSET MsgType]
    /\ Guar \in [Domain -> [MsgType -> SUBSET Payload]]
    /\ AssmMsgs \in [Domain -> SUBSET MsgType]
    /\ Assm \in [Domain -> [MsgType -> SUBSET Payload]]
    /\ AgentEmits \in [Agent -> SUBSET MsgType]
    /\ SGuarMsgs \in [Actor -> SUBSET MsgType]
    /\ SGuar \in [Actor -> [MsgType -> SUBSET Payload]]
    /\ Inv \in [Actor -> SUBSET State]
    /\ InitState \in [Actor -> State]
    /\ \A h \in Handler, k \in Key, s \in State, p \in Payload :
          Turn(h, k, s, p) \subseteq State \X SUBSET (MsgType \X Payload)

(* ApplicableAssumptions: the assumption constrains handler h's payload.   *)
Gate(h) ==
    LET c == dom[HActor[h]]  m == HMsg[h] IN
    /\ c # NoDomain
    /\ m \in Imports[c]
    /\ m \in AssmMsgs[c]
    /\ Allowed[h] # {}
    /\ \A src \in Allowed[h] :
          /\ src \in Actor \cup Agent
          /\ dom[src] # NoDomain
          /\ dom[src] # c
          /\ m \in Exports[dom[src]]

(* ContractGate: every allowed sender is an actor with an inferred contract. *)
SGate(h) ==
    /\ Allowed[h] # {}
    /\ \A src \in Allowed[h] : src \in Actor /\ HMsg[h] \in SGuarMsgs[src]

Hyp(h, p) ==
    /\ Gate(h) => p \in Assm[dom[HActor[h]]][HMsg[h]]
    /\ SGate(h) => \E src \in Allowed[h] : p \in SGuar[src][HMsg[h]]

ASSUME InitInv == \A a \in Actor : InitState[a] \in Inv[a]

(* The prover's per-handler obligations (invariant step + guarantee at     *)
(* every emit site), both under the handler's applicable assumptions.      *)
ASSUME TurnOK ==
    \A h \in Handler, k \in Key, p \in Payload :
        LET a == HActor[h] IN
        \A s \in Inv[a] : Hyp(h, p) =>
            \A o \in Turn(h, k, s, p) :
                /\ o[1] \in Inv[a]
                /\ \A e \in o[2] :
                      (dom[a] # NoDomain /\ e[1] \in GuarMsgs[dom[a]])
                          => e[2] \in Guar[dom[a]][e[1]]
                /\ \A e \in o[2] : e[1] \in SGuarMsgs[a] => e[2] \in SGuar[a][e[1]]

(* ProveGuarantee: no agent of d declares an emit of a guaranteed message. *)
ASSUME AgentOK ==
    \A g \in Agent : dom[g] # NoDomain => AgentEmits[g] \cap GuarMsgs[dom[g]] = {}

(* DischargeAssumption, for every assumption some proof relied on.         *)
ASSUME Discharge ==
    \A h \in Handler : Gate(h) =>
        LET c == dom[HActor[h]]  m == HMsg[h] IN
        \A d \in Domain : d # c /\ m \in Exports[d] =>
            /\ m \in GuarMsgs[d]
            /\ Guar[d][m] \subseteq Assm[c][m]

VARIABLES st, sent
vars == <<st, sent>>

Msg == Sender \X MsgType \X Payload

TypeOK ==
    /\ st \in [Actor -> [Key -> State]]
    /\ sent \subseteq Msg

Init ==
    /\ st = [a \in Actor |-> [k \in Key |-> InitState[a]]]
    /\ sent = {}

(* Messages are never removed from `sent`: redelivery, duplication and     *)
(* reordering are all allowed.  Rolled-back turns are stuttering steps.    *)
Deliver(h, k, msg) ==
    /\ msg \in sent
    /\ msg[1] \in Allowed[h]
    /\ msg[2] = HMsg[h]
    /\ \E o \in Turn(h, k, st[HActor[h]][k], msg[3]) :
          /\ st' = [st EXCEPT ![HActor[h]][k] = o[1]]
          /\ sent' = sent \cup {<<HActor[h], e[1], e[2]>> : e \in o[2]}

ExternalSend(x, m, p) ==
    /\ sent' = sent \cup {<<x, m, p>>}
    /\ UNCHANGED st

AgentSend(g, m, p) ==
    /\ m \in AgentEmits[g]
    /\ sent' = sent \cup {<<g, m, p>>}
    /\ UNCHANGED st

Next ==
    \/ \E h \in Handler, k \in Key, msg \in Msg : Deliver(h, k, msg)
    \/ \E x \in External, m \in MsgType, p \in Payload : ExternalSend(x, m, p)
    \/ \E g \in Agent, m \in MsgType, p \in Payload : AgentSend(g, m, p)

Spec == Init /\ [][Next]_vars

MsgOK(msg) ==
    /\ msg[1] \in Actor /\ dom[msg[1]] # NoDomain /\ msg[2] \in GuarMsgs[dom[msg[1]]]
          => msg[3] \in Guar[dom[msg[1]]][msg[2]]
    /\ msg[1] \in Agent => msg[2] \in AgentEmits[msg[1]]
    /\ msg[1] \in Actor /\ msg[2] \in SGuarMsgs[msg[1]] => msg[3] \in SGuar[msg[1]][msg[2]]

InvariantsHold == \A a \in Actor, k \in Key : st[a][k] \in Inv[a]
GuaranteesHold == \A msg \in sent : MsgOK(msg)
AssumptionsHold ==
    \A h \in Handler, msg \in sent :
        msg[1] \in Allowed[h] /\ msg[2] = HMsg[h] => Hyp(h, msg[3])

IndInv == TypeOK /\ InvariantsHold /\ GuaranteesHold

(* The heart of the rule: a message a gated handler accepts was sent by an *)
(* actor of an exporting peer domain, so its guarantee holds, and the      *)
(* discharge makes it satisfy the assumption.                              *)
LEMMA GatedInputsSatisfyAssumption ==
    ASSUME TypeOK, GuaranteesHold, NEW h \in Handler, NEW msg \in sent,
           msg[1] \in Allowed[h], msg[2] = HMsg[h]
    PROVE  Hyp(h, msg[3])
  <1>1. Gate(h) => msg[3] \in Assm[dom[HActor[h]]][HMsg[h]]
    <2>. SUFFICES ASSUME Gate(h) PROVE msg[3] \in Assm[dom[HActor[h]]][HMsg[h]]
      OBVIOUS
    <2>. DEFINE c == dom[HActor[h]]  m == HMsg[h]  src == msg[1]  d == dom[src]
    <2>1. src \in Actor \cup Agent /\ d # NoDomain /\ d # c /\ m \in Exports[d]
      BY DEF Gate
    <2>2. d \in Domain
      BY <2>1, Types
    <2>3. m \in GuarMsgs[d] /\ Guar[d][m] \subseteq Assm[c][m]
      BY <2>1, <2>2, Discharge
    <2>4. src \notin Agent
      BY <2>1, <2>2, <2>3, AgentOK, Types DEF GuaranteesHold, MsgOK
    <2>5. msg[3] \in Guar[d][m]
      BY <2>1, <2>3, <2>4 DEF GuaranteesHold, MsgOK
    <2>. QED
      BY <2>3, <2>5
  <1>2. SGate(h) => \E src \in Allowed[h] : msg[3] \in SGuar[src][HMsg[h]]
    <2>. SUFFICES ASSUME SGate(h) PROVE \E src \in Allowed[h] : msg[3] \in SGuar[src][HMsg[h]]
      OBVIOUS
    <2>1. msg[1] \in Actor /\ msg[2] \in SGuarMsgs[msg[1]]
      BY DEF SGate
    <2>2. msg[3] \in SGuar[msg[1]][msg[2]]
      BY <2>1 DEF GuaranteesHold, MsgOK
    <2>. QED
      BY <2>2
  <1>. QED
    BY <1>1, <1>2 DEF Hyp

LEMMA InitIndInv == Init => IndInv
  BY Types, InitInv DEF Init, IndInv, TypeOK, InvariantsHold, GuaranteesHold

LEMMA DeliverPreserves ==
    ASSUME IndInv, NEW h \in Handler, NEW k \in Key, NEW msg \in Msg,
           Deliver(h, k, msg)
    PROVE  IndInv'
  <1>. DEFINE a == HActor[h]  s == st[a][k]
  <1>1. a \in Actor /\ s \in Inv[a] /\ msg[3] \in Payload
    BY Types DEF IndInv, TypeOK, InvariantsHold, Msg
  <1>2. Hyp(h, msg[3])
    BY GatedInputsSatisfyAssumption DEF Deliver, IndInv
  <1>3. PICK o \in Turn(h, k, s, msg[3]) :
          /\ st' = [st EXCEPT ![a][k] = o[1]]
          /\ sent' = sent \cup {<<a, e[1], e[2]>> : e \in o[2]}
    BY DEF Deliver
  <1>4. /\ o[1] \in Inv[a]
        /\ \A e \in o[2] : (dom[a] # NoDomain /\ e[1] \in GuarMsgs[dom[a]])
                              => e[2] \in Guar[dom[a]][e[1]]
        /\ \A e \in o[2] : e[1] \in SGuarMsgs[a] => e[2] \in SGuar[a][e[1]]
    BY <1>1, <1>2, TurnOK
  <1>5. o \in State \X SUBSET (MsgType \X Payload)
    BY <1>1, Types DEF IndInv, TypeOK
  <1>6. TypeOK'
    <2>1. o[1] \in State /\ o[2] \subseteq MsgType \X Payload
      BY <1>5
    <2>2. st' \in [Actor -> [Key -> State]]
      BY <1>1, <1>3, <2>1 DEF IndInv, TypeOK
    <2>3. sent' \subseteq Msg
      BY <1>1, <1>3, <2>1 DEF IndInv, TypeOK, Msg, Sender
    <2>. QED
      BY <2>2, <2>3 DEF TypeOK
  <1>7. InvariantsHold'
    BY <1>1, <1>3, <1>4, Types DEF IndInv, TypeOK, InvariantsHold
  <1>8. GuaranteesHold'
    <2>. SUFFICES ASSUME NEW m2 \in sent' PROVE MsgOK(m2)
      BY DEF GuaranteesHold
    <2>1. CASE m2 \in sent
      BY <2>1 DEF IndInv, GuaranteesHold
    <2>2. CASE m2 \notin sent
      <3>1. PICK e \in o[2] : m2 = <<a, e[1], e[2]>>
        BY <1>3, <2>2
      <3>. QED
        BY <1>1, <1>4, <3>1, Types DEF MsgOK
    <2>. QED
      BY <2>1, <2>2
  <1>. QED
    BY <1>6, <1>7, <1>8 DEF IndInv

LEMMA StepIndInv == IndInv /\ [Next]_vars => IndInv'
  <1>. SUFFICES ASSUME IndInv, [Next]_vars PROVE IndInv'
    OBVIOUS
  <1>1. ASSUME NEW h \in Handler, NEW k \in Key, NEW msg \in Msg, Deliver(h, k, msg)
        PROVE IndInv'
    BY <1>1, DeliverPreserves
  <1>2. ASSUME NEW x \in External, NEW m \in MsgType, NEW p \in Payload, ExternalSend(x, m, p)
        PROVE IndInv'
    BY <1>2, Types DEF ExternalSend, IndInv, TypeOK, InvariantsHold, GuaranteesHold, MsgOK, Msg, Sender
  <1>3. ASSUME NEW g \in Agent, NEW m \in MsgType, NEW p \in Payload, AgentSend(g, m, p)
        PROVE IndInv'
    BY <1>3, Types DEF AgentSend, IndInv, TypeOK, InvariantsHold, GuaranteesHold, MsgOK, Msg, Sender
  <1>4. CASE UNCHANGED vars
    BY <1>4 DEF IndInv, TypeOK, InvariantsHold, GuaranteesHold, vars
  <1>. QED
    BY <1>1, <1>2, <1>3, <1>4 DEF Next

LEMMA IndInvImpliesAssumptions == IndInv => AssumptionsHold
  BY GatedInputsSatisfyAssumption DEF IndInv, AssumptionsHold

THEOREM Soundness == Spec => [](InvariantsHold /\ GuaranteesHold /\ AssumptionsHold)
  <1>1. Spec => []IndInv
    BY InitIndInv, StepIndInv, PTL DEF Spec
  <1>2. IndInv => InvariantsHold /\ GuaranteesHold /\ AssumptionsHold
    BY IndInvImpliesAssumptions DEF IndInv
  <1>. QED
    BY <1>1, <1>2, PTL
=============================================================================
