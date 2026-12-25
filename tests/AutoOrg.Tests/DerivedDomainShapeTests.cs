using AutoOrg.Core;
using AutoOrg.Verify;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>
/// Derived domains for optional, collection and unsupported field types (#248), and thresholds reached through
/// `min`/`max` offsets and utility scores (#250).
/// </summary>
public sealed class DerivedDomainShapeTests
{
    private static string Spec(string fields, string body, string extra = "", string bounds = "") => $$"""
        org Shapes version "1.0.0"
          msg Go(id: Id, {{fields}})
          {{extra}}
          actor A[id: Id] {
            state { bad = false }
            on m: Go from Client {
              {{body}}
            }
          }
          verify V {
            {{bounds}}
            input Client: Go -> A
            invariant Never: forall a in A: !a.bad
          }
        """;

    private static VerificationReport Verify(string src)
    {
        var spec = AorgParser.Parse(src);
        return OrgModelChecker.Verify(spec, spec.Verifications[0]);
    }

    [Theory]
    [InlineData("tags: Set<Str>", """if "admin" in m.tags { bad = true }""")]
    [InlineData("tags: List<Str>", """if "admin" in m.tags { bad = true }""")]
    [InlineData("tags: Set<Str>", "if size(m.tags) == 2 { bad = true }")]
    [InlineData("tags: List<Str>", "if size(m.tags) == 3 { bad = true }")]
    [InlineData("tags: Set<Int>", "if 7 in m.tags { bad = true }")]
    [InlineData("tags: Set<Str>", "if is_empty(m.tags) { bad = true }")]
    [InlineData("note: Str?", "if is_empty(m.note) { bad = true }")]
    [InlineData("note: Option<Str>", """if m.note == "x" { bad = true }""")]
    [InlineData("n: Int?", "if m.n == 3 { bad = true }")]
    public void OptionalAndCollectionFields_ReachTheComparedValues(string field, string body)
    {
        var rep = Verify(Spec(field, body));
        Assert.False(rep.Passed);
        Assert.Equal("SafetyInvariant", rep.FailureKind);
    }

    [Fact]
    public void OptionalField_IncludesNullAndKeepsItsPayloadType()
    {
        var rep = Verify(Spec("n: Int?", "if m.n == 3 { bad = true }"));
        Assert.Equal("SafetyInvariant", rep.FailureKind);
        Assert.Contains("null", rep.DerivedDomains!["msg:Go.n"], StringComparison.Ordinal);
    }

    [Fact]
    public void CollectionDomain_UsesTheRuntimeRepresentation()
    {
        var spec = AorgParser.Parse(Spec("tags: Set<Str>", """if "admin" in m.tags { bad = true }"""));
        var msg = spec.Messages.Single(m => m.Name == "Go");
        var domain = ValueDomains.For(spec, spec.Verifications[0]).MessageFieldDomain(msg, msg.Fields.Single(f => f.Name == "tags"));
        Assert.All(domain, v => Assert.IsType<HashSet<string>>(v));
        Assert.Contains(domain, v => ((HashSet<string>)v).Count == 0);
        Assert.Contains(domain, v => ((HashSet<string>)v).SetEquals(["admin"]));
        Assert.Contains(domain, v => !((HashSet<string>)v).Contains("admin") && ((HashSet<string>)v).Count > 0);
    }

    [Theory]
    // Lists may repeat elements: `[false, false, false]` has size 3.
    [InlineData("tags: List<Bool>", "if size(m.tags) == 3 { bad = true }")]
    [InlineData("tags: Set<Bool>", "if true in m.tags && false in m.tags { bad = true }")]
    // Only the subset {admin, user} of the compared members takes the branch.
    [InlineData("tags: Set<Str>", """if "admin" in m.tags && "user" in m.tags && !("blocked" in m.tags) { bad = true }""")]
    [InlineData("tags: List<Str>", """if "admin" in m.tags && "user" in m.tags && size(m.tags) == 3 { bad = true }""")]
    public void CollectionDomain_CoversRepeatedElementsAndMemberCombinations(string field, string body)
    {
        var rep = Verify(Spec(field, body));
        Assert.Equal("SafetyInvariant", rep.FailureKind);
    }

    [Theory]
    // Elements compared through other fields: `x=0, y=1, tags={0,1}` takes the branch.
    [InlineData("x: Int, y: Int, tags: Set<Int>", "if m.x != m.y && m.x in m.tags && m.y in m.tags { bad = true }")]
    [InlineData("x: Str, y: Str, tags: List<Str>", "if m.x != m.y && m.x in m.tags && m.y in m.tags { bad = true }")]
    // Lists compare positionally: `[false, true]` and `[true, false]` differ.
    [InlineData("a: List<Bool>, b: List<Bool>",
        "if size(m.a) == 2 && size(m.b) == 2 && true in m.a && false in m.a && true in m.b && false in m.b && m.a != m.b { bad = true }")]
    // The empty collection and `{""}` are different candidates.
    [InlineData("tags: Set<Str>", """if "" in m.tags { bad = true }""")]
    [InlineData("tags: List<Str>", """if "" in m.tags { bad = true }""")]
    // Sizes compared through a local alias, against another collection's size, and subsets of non-literal members.
    [InlineData("tags: List<Str>", "let xs = m.tags\n      if size(xs) == 2 { bad = true }")]
    [InlineData("a: List<Str>, b: List<Str>", "if size(m.a) > 0 && size(m.b) > 0 && size(m.a) != size(m.b) { bad = true }")]
    [InlineData("a: Set<Str>, b: Set<Str>", "if non_empty(m.a) && non_empty(m.b) && m.a subset_of m.b && m.a != m.b { bad = true }")]
    // A compared member plus a non-member, and non-string literals matched by their string form.
    [InlineData("tags: Set<Str>", """if "admin" in m.tags && m.tags != {"admin"} { bad = true }""")]
    [InlineData("tags: Set<Str>", "if true in m.tags { bad = true }")]
    [InlineData("tags: List<Str>", "if 7 in m.tags { bad = true }")]
    // Numeric strings match numeric elements; lists can reach a size by repeating only their members; file lists.
    [InlineData("tags: Set<Int>", """if "7" in m.tags { bad = true }""")]
    [InlineData("tags: List<Str>", """if size(m.tags) == 3 && m.tags subset_of {"admin", "user"} && "admin" in m.tags && "user" in m.tags { bad = true }""")]
    [InlineData("files: List<File>", "if size(m.files) == 2 { bad = true }")]
    public void CollectionDomain_CoversRelationalMembersOrderingsAndEmptyStrings(string fields, string body)
    {
        var rep = Verify(Spec(fields, body));
        Assert.Equal("SafetyInvariant", rep.FailureKind);
    }

    [Fact]
    public void SetOfAFiniteType_CannotExceedItsCardinality()
    {
        Assert.True(Verify(Spec("tags: Set<Bool>", "if size(m.tags) == 3 { bad = true }")).Passed);
    }

    [Fact]
    public void CollectionDomain_FailsClosedWhenMemberCombinationsExceedTheLimit()
    {
        var members = Enumerable.Range(0, ValueDomains.MaxCollectionSubsetMembers + 1).Select(i => $"\"t{i}\" in m.tags");
        var rep = Verify(Spec("tags: Set<Str>", $"if {string.Join(" && ", members)} {{ bad = true }}"));
        Assert.False(rep.Passed);
        Assert.Equal("Unsupported", rep.FailureKind);
    }

    [Theory]
    // Every one of the ten compared values of `m.x` may be a member.
    [InlineData("x: Str, tags: Set<Str>", "if m.x in m.tags && (m.x == \"a\" || m.x == \"b\" || m.x == \"c\" || m.x == \"d\" || m.x == \"e\" || m.x == \"f\" || m.x == \"g\" || m.x == \"h\" || m.x == \"i\" || m.x == \"j\") { bad = true }")]
    // Orderings of size-12 Bool lists exceed the candidate limit.
    [InlineData("a: List<Bool>, b: List<Bool>", "if size(m.a) == 12 && m.a != m.b { bad = true }")]
    public void CollectionDomain_FailsClosedWhenRelationalMembersOrOrderingsExceedTheLimit(string fields, string body)
    {
        var rep = Verify(Spec(fields, body));
        Assert.False(rep.Passed);
        Assert.Equal("Unsupported", rep.FailureKind);
    }

    [Theory]
    [InlineData("extern lookup(id: Id) -> List<Str>", "let xs = extern lookup(m.id)")]
    [InlineData("readonly tool Dir { lookup(id: Id) -> List<Str> }", "let xs = call Dir.lookup(m.id)")]
    public void CollectionResultsOfExternsAndTools_ReachComparedSizes(string decl, string let)
    {
        var rep = Verify(Spec("n: Int", $"{let}\n      if size(xs) == 2 {{ bad = true }}", decl));
        Assert.Equal("SafetyInvariant", rep.FailureKind);
    }

    [Theory]
    [InlineData("p: Foo")]
    [InlineData("p: Set<Set<Str>>")]
    public void FieldWithoutAFiniteDomain_IsUnsupportedUnlessBounded(string field)
    {
        var rep = Verify(Spec(field, "bad = false"));
        Assert.False(rep.Passed);
        Assert.Equal("Unsupported", rep.FailureKind);

        Assert.True(Verify(Spec(field, "bad = false", bounds: """bounds { p: {"a"} }""")).Passed);
    }

    [Theory]
    // min equals `m.x + 100` below 1000: the threshold 500 is at x = 400.
    [InlineData("if min(m.x + 100, 1000) <= 500 { bad = true }")]
    // Only negative x make `-m.x` exceed 1.
    [InlineData("if min(-m.x, 3) > 1 { bad = true }")]
    [InlineData("if max(m.x - 1000, 0) > 5 { bad = true }")]
    public void MinMax_SolveComparedConstantsThroughArgumentOffsets(string body)
    {
        var rep = Verify(Spec("x: Int", body));
        Assert.Equal("SafetyInvariant", rep.FailureKind);
    }

    [Fact]
    public void UtilityScoreThreshold_IsInvertedToTheTermInput()
    {
        var rep = Verify(Spec("x: Int", "let s = Score(m.x)\n    if s > 0.6 && s < 0.7 { bad = true }",
            "decision Score(x: Int) -> Float utility { maximize 1.0 * linear(x, 0..100) }"));
        Assert.Equal("SafetyInvariant", rep.FailureKind);
        // Other terms can shift the score, so the domain is reported as approximate.
        Assert.Contains(rep.Warnings!, w => w.Contains("msg:Go.x", StringComparison.Ordinal) && w.Contains("utility", StringComparison.Ordinal));
    }
}
