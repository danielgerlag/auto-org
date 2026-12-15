using System.Runtime.CompilerServices;

namespace AutoOrg.Core;

/// <summary>1-based line/column span of an AST node in its `.aorg` source. <see cref="File"/> is null for the root document.</summary>
public sealed record SourceSpan(int Line, int Column, int EndLine, int EndColumn, string? File = null)
{
    public override string ToString() => File is null ? $"line {Line}:{Column}" : $"{Path.GetFileName(File)}:{Line}:{Column}";
}

/// <summary>
/// Side table mapping parsed AST nodes (by reference identity) to their source spans. Populated by
/// <see cref="AorgParser"/> for actors, handlers, statements, verify blocks, invariants, and decision rows,
/// without changing the shape (or value equality / law hashes) of the AST records themselves.
/// Nodes rebuilt by other code (e.g. bundle round-trips, `with` copies) simply have no span.
/// </summary>
public static class AorgSourceMap
{
    private static readonly ConditionalWeakTable<object, SourceSpan> Spans = new();
    private static readonly ConditionalWeakTable<NamedAssertion, SourceSpan> Targets = new();

    public static void Record(object node, SourceSpan span) => Spans.AddOrUpdate(node, span);

    public static SourceSpan? Get(object? node) => node is not null && Spans.TryGetValue(node, out var span) ? span : null;

    internal static void RecordTarget(NamedAssertion assertion, SourceSpan span) => Targets.Add(assertion, span);

    internal static SourceSpan? GetTarget(NamedAssertion assertion) => Targets.TryGetValue(assertion, out var span) ? span : null;
}
