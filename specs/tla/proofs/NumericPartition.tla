------------------------- MODULE NumericPartition -------------------------
(* Ranks 0..Top represent any finite total order. Lo..Hi is the possibly
   clipped interval passed to NumericPartition.Complete. The successor of
   Top is a sentinel, never a sample. For binary64, identify signed zeros.
   The rank embedding and EqualityEdge's computation of L and U from
   ExprEvaluator.ValuesEqual are not proved here. *)
EXTENDS Naturals, NaturalsInduction, TLAPS

CONSTANTS Top, Lo, Hi, Cuts, EqualCuts, L, U, Equal(_, _), Seed, Pick(_)
D == Lo..Hi
ASSUME Bounds ==
    /\ Top \in Nat /\ Lo \in 0..Top /\ Hi \in Lo..Top
    /\ Cuts \subseteq 0..Top /\ EqualCuts \subseteq Cuts
ASSUME Bands ==
    \A c \in EqualCuts :
        /\ L[c] \in 0..c /\ U[c] \in c..Top
        /\ \A x \in D : Equal(x,c) <=> L[c] <= x /\ x <= U[c]

(* Split ignores out-of-range starts. Cell(s) ends just before the next
   start, or at Hi. Fill reuses a seed when possible, otherwise it may
   select ANY element of the interval (no midpoint arithmetic assumed). *)
Edges == Cuts \cup {c+1 : c \in Cuts}
              \cup {L[c] : c \in EqualCuts} \cup {U[c]+1 : c \in EqualCuts}
Starts == {Lo} \cup (Edges \cap D)
Cell(s) == {x \in D : s <= x /\ \A t \in Starts : t <= x => t <= s}
ASSUME Choice == \A S \in SUBSET D : S # {} => Pick(S) \in S
Fill(s) == IF Cell(s) \cap Seed = {} THEN Pick(Cell(s))
           ELSE Pick(Cell(s) \cap Seed)
Samples == Seed \cup {Fill(s) : s \in Starts}

LEMMA StartBounds == Lo \in Starts /\ Starts \subseteq D
  BY Bounds, SMT DEF Starts, D

LEMMA StartsOwnCell == \A s \in Starts : s \in Cell(s)
  BY StartBounds, Bounds, SMT DEF Cell, D

(* Construct the last start at or before each x by induction on rank. *)
LEMMA Cover == \A x \in D : \E s \in Starts : x \in Cell(s)
<1> DEFINE P(n) == n \in D => \E s \in Starts : n \in Cell(s)
<1>1. P(0)
  <2>1. 0 \in D => 0 \in Starts BY Bounds, StartBounds, SMT DEF D
  <2>. QED BY <2>1, StartsOwnCell DEF P
<1>2. \A n \in Nat : P(n) => P(n+1)
  <2>. SUFFICES ASSUME NEW n \in Nat, P(n), n+1 \in D, n+1 \notin Starts
                PROVE \E s \in Starts : n+1 \in Cell(s)
    BY StartsOwnCell DEF P
  <2>1. n \in D BY Bounds, StartBounds, SMT DEF D
  <2>2. PICK s \in Starts : n \in Cell(s) BY <2>1 DEF P
  <2>3. \A t \in Starts : t <= n+1 => t <= n
    BY Bounds, StartBounds, SMT DEF D
  <2>4. n+1 \in Cell(s)
    BY <2>2, <2>3, Bounds, StartBounds, SMT DEF Cell, D
  <2>. QED BY <2>2, <2>4
<1>3. \A n \in Nat : P(n)
  <2>. HIDE DEF P
  <2>. QED BY <1>1, <1>2, NatInduction
<1>4. D \subseteq Nat BY Bounds, SMT DEF D
<1>. QED BY <1>3, <1>4 DEF P

LEMMA FillWorks ==
    ASSUME NEW s \in Starts
    PROVE  Fill(s) \in Cell(s) \cap Samples
<1>1. Cell(s) \in SUBSET D /\ Cell(s) \cap Seed \in SUBSET D BY DEF Cell
<1>2. Cell(s) # {} BY StartsOwnCell
<1>3. Fill(s) \in Cell(s) BY <1>1, <1>2, Choice DEF Fill
<1>. QED BY <1>3 DEF Samples

(* On a cell, every edge test is constant, including clipped edges. *)
LEMMA EdgeTest ==
    ASSUME NEW s \in Starts, NEW x \in Cell(s), NEW b \in Edges, b \in Nat
    PROVE  b <= x <=> b <= s
<1>1. b \in D => b \in Starts BY DEF Starts
<1>2. b \in Starts /\ b <= x => b <= s BY DEF Cell
<1>3. x \in D /\ s <= x BY DEF Cell
<1>. QED BY <1>1, <1>2, <1>3, Bounds, StartBounds, SMT DEF D

LT(c) == {x \in D : x < c}
LE(c) == {x \in D : x <= c}
GT(c) == {x \in D : x > c}
GE(c) == {x \in D : x >= c}
EQ(c) == {x \in D : Equal(x,c)}
NE(c) == {x \in D : ~Equal(x,c)}

LEMMA OrderTests ==
    ASSUME NEW s \in Starts, NEW x \in Cell(s), NEW c \in Cuts
    PROVE  /\ (x \in LT(c) <=> s \in LT(c)) /\ (x \in LE(c) <=> s \in LE(c))
           /\ (x \in GT(c) <=> s \in GT(c)) /\ (x \in GE(c) <=> s \in GE(c))
<1>1. c \in Edges /\ c+1 \in Edges BY DEF Edges
<1>2. c \in Nat /\ c+1 \in Nat BY Bounds, SMT
<1>3. (c <= x <=> c <= s) /\ (c+1 <= x <=> c+1 <= s)
  BY <1>1, <1>2, EdgeTest
<1>4. x \in D /\ s \in D BY StartBounds DEF Cell
<1>. QED BY <1>2, <1>3, <1>4, Bounds, SMT DEF D, LT, LE, GT, GE

LEMMA EqualityTests ==
    ASSUME NEW s \in Starts, NEW x \in Cell(s), NEW c \in EqualCuts
    PROVE  (x \in EQ(c) <=> s \in EQ(c)) /\ (x \in NE(c) <=> s \in NE(c))
<1>1. L[c] \in Edges /\ U[c]+1 \in Edges BY DEF Edges
<1>2. L[c] \in Nat /\ U[c] \in Nat /\ U[c]+1 \in Nat BY Bounds, Bands, SMT
<1>3. (L[c] <= x <=> L[c] <= s) /\ (U[c]+1 <= x <=> U[c]+1 <= s)
  BY <1>1, <1>2, EdgeTest
<1>4. x \in D /\ s \in D BY StartBounds DEF Cell
<1>5. (L[c] <= x /\ x <= U[c]) <=> (L[c] <= s /\ s <= U[c])
  BY <1>2, <1>3, <1>4, Bounds, SMT DEF D
<1>. QED BY <1>4, <1>5, Bands DEF EQ, NE

(* A condition denotes its set of satisfying ranks. Take the least family
   containing the atoms and closed under !, &&, || and implies. With other
   inputs fixed, a test independent of this scalar denotes D or {}. *)
Closed(F) ==
    /\ D \in F /\ {} \in F
    /\ \A c \in Cuts : LT(c) \in F /\ LE(c) \in F /\ GT(c) \in F /\ GE(c) \in F
    /\ \A c \in EqualCuts : EQ(c) \in F /\ NE(c) \in F
    /\ \A A \in F : D \ A \in F
    /\ \A A,B \in F :
          /\ A \cap B \in F /\ A \cup B \in F /\ (D \ A) \cup B \in F
Conditions == {A \in SUBSET D : \A F \in SUBSET (SUBSET D) : Closed(F) => A \in F}

(* Check the other direction too: every generator and every Boolean
   construction really does belong to the quantified language. *)
LEMMA Generated == Closed(Conditions)
<1>1. \A F \in SUBSET (SUBSET D) : Closed(F) => Conditions \subseteq F
  BY DEF Conditions
<1>2. Conditions \subseteq SUBSET D BY DEF Conditions
<1>3. D \in Conditions /\ {} \in Conditions BY DEF Conditions, Closed
<1>4. \A c \in Cuts :
         LT(c) \in Conditions /\ LE(c) \in Conditions /\
         GT(c) \in Conditions /\ GE(c) \in Conditions
  BY DEF Conditions, Closed, LT, LE, GT, GE
<1>5. \A c \in EqualCuts : EQ(c) \in Conditions /\ NE(c) \in Conditions
  BY DEF Conditions, Closed, EQ, NE
<1>6. \A A \in Conditions : D \ A \in Conditions
  BY <1>1 DEF Conditions, Closed
<1>7. \A A,B \in Conditions :
         /\ A \cap B \in Conditions /\ A \cup B \in Conditions
         /\ (D \ A) \cup B \in Conditions
  BY <1>1, <1>2 DEF Conditions, Closed
<1>. QED BY <1>3, <1>4, <1>5, <1>6, <1>7 DEF Closed

LEMMA Lift ==
    ASSUME NEW s \in Starts, NEW x \in Cell(s)
    PROVE  \A A \in Conditions : x \in A <=> s \in A
<1> DEFINE Stable == {A \in SUBSET D : x \in A <=> s \in A}
<1>1. x \in D /\ s \in D BY StartBounds DEF Cell
<1>2. D \in Stable /\ {} \in Stable BY <1>1 DEF Stable
<1>3. \A c \in Cuts :
         LT(c) \in Stable /\ LE(c) \in Stable /\ GT(c) \in Stable /\ GE(c) \in Stable
  BY OrderTests DEF Stable, LT, LE, GT, GE
<1>4. \A c \in EqualCuts : EQ(c) \in Stable /\ NE(c) \in Stable
  BY EqualityTests DEF Stable, EQ, NE
<1>5. \A A \in Stable : D \ A \in Stable BY <1>1 DEF Stable
<1>6. \A A,B \in Stable :
         /\ A \cap B \in Stable /\ A \cup B \in Stable /\ (D \ A) \cup B \in Stable
  BY <1>1 DEF Stable
<1>7. Closed(Stable) BY <1>2, <1>3, <1>4, <1>5, <1>6 DEF Closed
<1>8. Stable \in SUBSET (SUBSET D) BY DEF Stable
<1>9. Conditions \subseteq Stable BY <1>7, <1>8 DEF Conditions
<1>. QED BY <1>9 DEF Stable

THEOREM Completeness ==
    \A x \in D : \E y \in Samples \cap D :
        \A A \in Conditions : x \in A <=> y \in A
<1>. SUFFICES ASSUME NEW x \in D
              PROVE \E y \in Samples \cap D :
                      \A A \in Conditions : x \in A <=> y \in A
  OBVIOUS
<1>1. PICK s \in Starts : x \in Cell(s) BY Cover
<1>2. Fill(s) \in Cell(s) /\ Fill(s) \in Samples BY <1>1, FillWorks
<1>3. Fill(s) \in Samples \cap D BY <1>2 DEF Cell
<1>4. \A A \in Conditions : x \in A <=> Fill(s) \in A BY <1>1, <1>2, Lift
<1>. QED BY <1>3, <1>4

(* Preserve row identities, even when two guards denote the same set. *)
Matches(rows, x) == {i \in DOMAIN rows : x \in rows[i]}
THEOREM RowPatterns ==
    ASSUME NEW I, NEW rows \in [I -> Conditions]
    PROVE  {Matches(rows,x) : x \in D} = {Matches(rows,y) : y \in Samples \cap D}
<1>1. \A x \in D : \E y \in Samples \cap D : Matches(rows,x) = Matches(rows,y)
  <2>. SUFFICES ASSUME NEW x \in D
                PROVE \E y \in Samples \cap D : Matches(rows,x) = Matches(rows,y)
    OBVIOUS
  <2>1. PICK y \in Samples \cap D : \A A \in Conditions : x \in A <=> y \in A
    BY Completeness
  <2>2. Matches(rows,x) = Matches(rows,y) BY <2>1 DEF Matches
  <2>. QED BY <2>1, <2>2
<1>. QED BY <1>1
=============================================================================
