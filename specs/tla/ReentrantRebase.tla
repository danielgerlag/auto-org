---- MODULE ReentrantRebase ----
\* The kernel's suspend -> rebase -> resume protocol for reentrant turns
\* (`OrgStepKernel.TurnSession`: RebaseState / Resume / Advance; driven by
\* `OrgFabricEngine.ExecuteActorTurnAsync` and `OrgActorGrain`).
\*
\* One actor instance (one correlation key; keys are independent). Each delivery
\* attempt runs its handler in segments separated by suspension points (judge /
\* extern / pre-commit call). A segment runs under the actor lock; a reentrant turn
\* releases the lock while it awaits its effect, so other turns -- including a
\* concurrent redelivery of the same envelope -- may commit in between. On resume
\* the turn re-acquires the lock and rebases onto the latest committed state:
\*   - if the envelope was committed meanwhile, the turn becomes a duplicate (no-op);
\*   - otherwise the draft is the fresh committed state with the turn's recorded plain
\*     writes re-applied (last value wins) and its recorded `+=` additions unioned in.
\* Writes are recorded for the whole turn and never cleared, so every resume
\* re-applies all of them. Emits and irreversible calls are staged in the turn's
\* outbox and released only by the atomic commit (state + processed id + outbox).
\* A segment may roll the turn back (failed require / ensures / evaluation error).
\*
\* Handler shape (generic, not an example): segment j of envelope e does
\*   `tag = e` (plain write, segment 0 only), `items += <<e, j>>`, `emit <<e, j>>`.
\*
\* `Fault` selects a broken variant that scripts/verify_persistence_tla.py requires
\* TLC to refute: no_rebase (resume on the stale draft), drop_adds (rebase without
\* re-applying `+=`), clear_writes (forget writes recorded before the previous
\* suspension), skip_dup_check (no processed-id check on rebase), release_on_yield
\* (release the staged outbox at a suspension point).
EXTENDS Naturals, FiniteSets

CONSTANTS Env, Redelivered, OneYield, TwoYields, Fault

ASSUME Fault \in {"none", "no_rebase", "drop_adds", "clear_writes", "skip_dup_check", "release_on_yield"}
ASSUME Redelivered \subseteq Env /\ OneYield \subseteq Env /\ TwoYields \subseteq Env /\ OneYield \cap TwoYields = {}

\* Suspension points per turn, and delivery attempts per envelope (a redelivery may
\* run concurrently with the original).
Yields == [e \in Env |-> IF e \in TwoYields THEN 2 ELSE IF e \in OneYield THEN 1 ELSE 0]
Copies == [e \in Env |-> IF e \in Redelivered THEN 2 ELSE 1]

None == "none"
MaxY == 3
Item == Env \X (0..MaxY)
Attempt == {<<e, c>> : e \in Env, c \in 1..3}
Attempts == {a \in Attempt : a[2] <= Copies[a[1]]}
Cell == [tag : Env \cup {None}, items : SUBSET Item]
Phase == {"pending", "suspended", "done"}

VARIABLES
  cs,         \* committed actor state: fields + processed envelope ids
  att,        \* per delivery attempt: phase, next segment, draft, recorded writes, staged outbox
  released,   \* [Item -> Nat]: times each staged effect left the outbox
  commits,    \* ghost: [Env -> Nat] commits per envelope
  lastWriter, \* ghost: envelope of the last commit (every commit wrote `tag`)
  committedAdds \* ghost: union of the `+=` additions of committed turns

vars == <<cs, att, released, commits, lastWriter, committedAdds>>

AttRec == [phase : Phase, seg : 0..(MaxY + 1), draft : Cell,
           wTag : Env \cup {None}, wAdds : SUBSET Item, staged : SUBSET Item]

TypeOK ==
  /\ cs \in [tag : Env \cup {None}, items : SUBSET Item, processed : SUBSET Env]
  /\ att \in [Attempts -> AttRec]
  /\ released \in [Item -> Nat]
  /\ commits \in [Env -> Nat]
  /\ lastWriter \in Env \cup {None}
  /\ committedAdds \subseteq Item

Init ==
  /\ cs = [tag |-> None, items |-> {}, processed |-> {}]
  /\ att = [a \in Attempts |-> [phase |-> "pending", seg |-> 0,
             draft |-> [tag |-> None, items |-> {}], wTag |-> None, wAdds |-> {}, staged |-> {}]]
  /\ released = [i \in Item |-> 0]
  /\ commits = [e \in Env |-> 0]
  /\ lastWriter = None
  /\ committedAdds = {}

Fields(s) == [tag |-> s.tag, items |-> s.items]

\* TurnSession.RebaseState on the latest committed state.
Rebase(r) ==
  CASE Fault = "no_rebase" -> r.draft
    [] Fault = "drop_adds" -> [tag |-> IF r.wTag # None THEN r.wTag ELSE cs.tag, items |-> cs.items]
    [] OTHER -> [tag |-> IF r.wTag # None THEN r.wTag ELSE cs.tag, items |-> cs.items \cup r.wAdds]

\* Segment j: the handler's statements, applied to the draft and recorded.
RunSegment(r, e, d) ==
  LET j == r.seg
      it == <<e, j>>
  IN [r EXCEPT !.draft = [tag |-> IF j = 0 THEN e ELSE d.tag, items |-> d.items \cup {it}],
               !.wTag = IF j = 0 THEN e ELSE r.wTag,
               !.wAdds = r.wAdds \cup {it},
               !.staged = r.staged \cup {it},
               !.seg = j + 1]

Release(s) == [i \in Item |-> IF i \in s THEN released[i] + 1 ELSE released[i]]

\* After a segment: suspend at the next suspension point, commit, or roll back.
Finish(a, r) ==
  LET e == a[1] IN
  \/ /\ r.seg <= Yields[e]
     /\ att' = [att EXCEPT ![a] = [r EXCEPT !.phase = "suspended",
                  !.wTag = IF Fault = "clear_writes" THEN None ELSE r.wTag,
                  !.wAdds = IF Fault = "clear_writes" THEN {} ELSE r.wAdds,
                  !.staged = IF Fault = "release_on_yield" THEN {} ELSE r.staged]]
     /\ released' = IF Fault = "release_on_yield" THEN Release(r.staged) ELSE released
     /\ UNCHANGED <<cs, commits, lastWriter, committedAdds>>
  \/ /\ r.seg > Yields[e]
     /\ cs' = [tag |-> r.draft.tag, items |-> r.draft.items, processed |-> cs.processed \cup {e}]
     /\ att' = [att EXCEPT ![a] = [r EXCEPT !.phase = "done"]]
     /\ released' = Release(r.staged)
     /\ commits' = [commits EXCEPT ![e] = @ + 1]
     /\ lastWriter' = e
     /\ committedAdds' = committedAdds \cup {<<e, j>> : j \in 0..Yields[e]}
  \/ /\ att' = [att EXCEPT ![a] = [r EXCEPT !.phase = "done"]]
     /\ UNCHANGED <<cs, released, commits, lastWriter, committedAdds>>

\* BeginTurn + first segment, under the lock; a processed envelope is ignored.
Start(a) ==
  /\ att[a].phase = "pending"
  /\ IF a[1] \in cs.processed
       THEN /\ att' = [att EXCEPT ![a].phase = "done"]
            /\ UNCHANGED <<cs, released, commits, lastWriter, committedAdds>>
       ELSE Finish(a, RunSegment(att[a], a[1], Fields(cs)))

\* Re-acquire the lock, rebase, run the next segment.
Resume(a) ==
  /\ att[a].phase = "suspended"
  /\ IF a[1] \in cs.processed /\ Fault # "skip_dup_check"
       THEN /\ att' = [att EXCEPT ![a].phase = "done"]
            /\ UNCHANGED <<cs, released, commits, lastWriter, committedAdds>>
       ELSE Finish(a, RunSegment(att[a], a[1], Rebase(att[a])))

Next == \E a \in Attempts : Start(a) \/ Resume(a)

Spec == Init /\ [][Next]_vars /\ \A a \in Attempts : WF_vars(Start(a)) /\ WF_vars(Resume(a))

\* Every envelope's turn commits at most once, under any redelivery.
NoDoubleApply ==
  \A e \in Env : commits[e] <= 1 /\ (commits[e] = 1 <=> e \in cs.processed)

\* `+=` is never lost: the set holds exactly the additions of committed turns
\* (interleaved turns' additions survive a rebase; rolled-back turns leave none).
NoLostAdd == cs.items = committedAdds

\* A plain write made before a suspension is applied by the commit: the field
\* holds the value written by the last turn to commit.
PreYieldWriteSurvives == cs.tag = lastWriter

\* Staged emits leave the outbox only through a commit, exactly once.
OutboxOnlyOnCommit ==
  \A e \in Env, j \in 0..MaxY :
    released[<<e, j>>] = IF j <= Yields[e] THEN commits[e] ELSE 0

\* Every suspended turn eventually resumes and finishes.
AllTurnsFinish == <>[](\A a \in Attempts : att[a].phase = "done")
====
