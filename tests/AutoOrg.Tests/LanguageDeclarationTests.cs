using AutoOrg.Core;

namespace AutoOrg.Tests;

public sealed class LanguageDeclarationTests
{
    [Fact]
    public void CompactGrantsResolveForwardDeclarationsWithoutGrantingOtherOperations()
    {
        var spec = AorgParser.Parse("""
            org Inbox
            agent Reviewer[ticket] {
              model "fast" turns 4 tokens 800
              tools Store.read, Store.search
              memory Context(read | propose)
              receives Question
              emits Answer -> Gate | Audit, Note -> Gate
              escalates Lead
              "Review the question."
            }
            agent Observer { receives Question }
            readonly tool Store { read() search() export() }
            """);

        var agent = spec.Agents[0];
        Assert.Equal(("ticket", "fast", 4, 800), (agent.ThreadByField, agent.ModelTier, agent.MaxTurns, agent.MaxTokens));
        var tool = Assert.Single(agent.Tools);
        Assert.Equal("Store", tool.ToolName);
        Assert.Equal(["read", "search"], tool.AllowedOps);
        Assert.Equal(["read", "propose"], Assert.Single(agent.MemoryGroups).AttenuatedPerms);
        Assert.Equal(["Gate", "Audit"], agent.Emits[0].Targets);
        Assert.Equal(["Gate"], agent.Emits[1].Targets);
        Assert.Empty(spec.Agents[1].Tools);
        Assert.Empty(spec.Agents[1].Emits);
    }

    [Fact]
    public void ApprovalIsAnAuthorizingTaskWithARequiredBooleanAndOptionalContext()
    {
        var approval = AorgParser.Parse("""
            org Desk
            approval Review(id: Id) { prompt "Approve?" optional reason: Str = "" }
            """);
        var task = AorgParser.Parse("""
            org Desk
            task Review(id: Id) {
              prompt "Approve?"
              response { approved: Bool optional reason: Str = "" }
              authorizes when approved
            }
            """);
        Assert.Equal(OrgBundle.ComputeIrSha256(task), OrgBundle.ComputeIrSha256(approval));
    }

    [Fact]
    public void DecisionRowsCanStartWithParenthesesOrNegationAfterASymbol()
    {
        var spec = AorgParser.Parse("""
            org Desk
            decision Route(x: Int) first {
              x == 0 => Zero
              (x > 0) => Positive
              -x > 0 => Negative
              else => Zero
            }
            """);
        Assert.Equal(["Zero", "Positive", "Negative"], Assert.Single(spec.Enums).Values);
        Assert.Equal(4, Assert.Single(spec.Decisions).Rows.Count);
    }

    [Theory]
    [InlineData("decision Pick() -> Choice first { else => Typo } enum Choice { Yes, No }")]
    [InlineData("decision Pick(x: Str) -> Choice first { else => x } enum Choice { Yes, No }")]
    [InlineData("decision Pick() -> Choice first { else => true } enum Choice { Yes, No }")]
    [InlineData("decision Allowed(x: Bool) -> Bool first { else => false } decision Wrapper() -> Bool first { else => Allowed(true) }")]
    [InlineData("decision Wrapper() -> Bool first { else => Alowed(true) }")]
    [InlineData("actor Gate { state { ok: Bool = Alowed(true) } }")]
    [InlineData("agent Worker { decisions Alowed }")]
    [InlineData("enum R { Yes, No } decision Pass(x: R) -> R first { else => x } actor Gate { on Start from Client { let r = Pass(\"Typo\") } }")]
    [InlineData("actor Gate[id: Id] { on Start {other: id} from Client {} } msg Start(id: Id, other: Str)")]
    public void InvalidDecisionValuesCallsAndKeyAliasesAreRejected(string declaration)
        => Assert.Throws<FormatException>(() => AorgParser.Parse($"org Desk {declaration}"));

    [Theory]
    [InlineData("")]
    [InlineData("decision Roles(big: Bool) -> Set<Role> collect { big => {Lead} }")]
    [InlineData("decision Roles(flag: Int) -> Set<Role> collect { flag > 0 => {Lead} }")]
    [InlineData("decision Roles(flag: Bool) -> Str first { else => \"Lead\" }")]
    [InlineData("decision Roles(flag: Bool) -> Set<Role> protocol(daci) { approvers: Govern(flag) }")]
    public void ProtocolDelegationRequiresAMatchingCollectSignature(string declaration)
    {
        var error = Assert.Throws<FormatException>(() => AorgParser.Parse($$"""
            org Desk
            role Lead
            decision Govern(flag: Bool) -> Set<Role> protocol(daci) { approvers: Roles(flag) }
            {{declaration}}
            """));
        Assert.Contains("collect decision", error.Message);
    }

    [Theory]
    [InlineData("org Desk {}")]
    [InlineData("org Desk decision D(x: Int) first { else => x }")]
    [InlineData("org Desk decision D() first { else => \"Auto\" }")]
    [InlineData("org Desk decision D() unique { else => Auto }")]
    [InlineData("org Desk decision D() first { else => Auto true => Review }")]
    [InlineData("org Desk approval A { approved: Bool }")]
    [InlineData("org Desk agent A { tools Store() }")]
    [InlineData("org Desk agent A { tools Store.typo } readonly tool Store { read() }")]
    [InlineData("org Desk agent A { tools: [] }")]
    [InlineData("org Desk agent A { \"unterminated")]
    public void InvalidAndObsoleteDeclarationsAreRejected(string source)
        => Assert.Throws<FormatException>(() => AorgParser.Parse(source));
}
