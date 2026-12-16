using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutoOrg.Verify.Induction;

/// <summary>A complete finite interpretation for the Boolean / uninterpreted string fragment of regenerated premises.</summary>
internal sealed class SatWitness
{
    private sealed record Model(string Format, string IrSha256, string File, string Sha256,
        Dictionary<string, bool> Booleans, Dictionary<string, int> Atoms);

    private const string Format = "aorg-sat-witness-v1";
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true, NewLine = "\n",
        AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true
    };

    private readonly List<(string Name, string Sort)> _constants = [];
    private readonly List<SExpr> _assertions = [];
    private readonly string _file;
    private readonly string _sha256;
    private readonly string _irSha256;

    public SatWitness(string premises, string file, string sha256, string irSha256)
    {
        _file = file;
        _sha256 = sha256;
        _irSha256 = irSha256;
        // SExpr is a recursive solver-response reader. Use it only on regenerated, unquoted input.
        int depth = 0;
        foreach (var c in premises)
        {
            if (c is '"' or '|' or ';' || (c == '(' && ++depth > 256) || (c == ')' && --depth < 0))
                throw Unsupported();
        }
        if (depth != 0) throw Unsupported();
        var commands = SExpr.Parse(premises);
        if (commands.Count == 0 || commands[0].Items is not [{ Atom: "declare-sort" }, { Atom: Smt.StrSort }, { Atom: "0" }])
            throw Unsupported();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var command in commands.Skip(1))
        {
            switch (command.Items)
            {
                case [{ Atom: "declare-const" }, { Atom: { } name }, { Atom: { } sort }]
                    when sort is "Bool" or Smt.StrSort && name.Contains('!') && names.Add(name):
                    _constants.Add((name, sort));
                    break;
                case [{ Atom: "assert" }, var term]:
                    _assertions.Add(term);
                    break;
                default: throw Unsupported();
            }
        }
    }

    // Solver values are proposals only. Intern opaque AStr values as equality classes, not SMT terms.
    public byte[] Create(SmtSession solver)
    {
        var values = solver.GetValues(_constants.Select(c => c.Name).ToArray());
        var model = new Model(Format, _irSha256, _file, _sha256, new(), new());
        var classes = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < _constants.Count; i++)
        {
            var (name, sort) = _constants[i];
            if (sort == "Bool")
            {
                if (!values[i].TryGetBool(out var value)) throw new SmtSolverException($"{_file}: expected Boolean value for {name}.");
                model.Booleans.Add(name, value);
            }
            else
            {
                var label = values[i].ToString();
                classes.TryAdd(label, classes.Count);
                model.Atoms.Add(name, classes[label]);
            }
        }
        return JsonSerializer.SerializeToUtf8Bytes(model, Json);
    }

    public void Check(byte[] bytes)
    {
        Model? model;
        try { model = JsonSerializer.Deserialize<Model>(bytes, Json); }
        catch (JsonException ex) { throw new InvalidDataException($"{_file}: malformed SAT witness: {ex.Message}", ex); }
        if (model is null || model.Format != Format || model.File != _file || model.Sha256 != _sha256 || model.IrSha256 != _irSha256)
            throw new InvalidDataException($"{_file}: mismatched SAT witness.");

        var env = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (name, sort) in _constants)
        {
            env[name] = sort switch
            {
                "Bool" when model.Booleans.TryGetValue(name, out var b) => b,
                Smt.StrSort when model.Atoms.TryGetValue(name, out var a) && a >= 0 => a,
                _ => throw new InvalidDataException($"{_file}: missing or invalid SAT witness value for {name}.")
            };
        }
        if (env.Count != model.Booleans.Count + model.Atoms.Count)
            throw new InvalidDataException($"{_file}: unexpected SAT witness values.");
        foreach (var term in _assertions)
            if (Evaluate(term, env) is not true)
                throw new InvalidDataException($"{_file}: SAT witness does not satisfy assertion {term}.");
    }

    private object Evaluate(SExpr term, Dictionary<string, object> env)
    {
        if (term.TryGetBool(out var literal)) return literal;
        if (term.Atom is { } name && env.TryGetValue(name, out var value)) return value;
        if (term.Items is not [{ Atom: { } op }, ..] items) throw Unsupported();

        // Evaluate even dead branches, and check sorts before applying Boolean short-circuit rules.
        var args = items.Skip(1).Select(x => Evaluate(x, env)).ToArray();
        return op switch
        {
            "not" when args is [bool x] => !x,
            "and" when args.Length >= 2 && args.All(x => x is bool) => args.All(x => x is true),
            "or" when args.Length >= 2 && args.All(x => x is bool) => args.Any(x => x is true),
            "=>" when args is [bool a, bool b] => !a || b,
            "=" when args is [var a, var b] && a.GetType() == b.GetType() => a.Equals(b),
            "ite" when args is [bool condition, var a, var b] && a.GetType() == b.GetType() => condition ? a : b,
            _ => throw Unsupported()
        };
    }

    private NotSupportedException Unsupported() =>
        new($"{_file}: SAT witnesses support only Boolean premises with AStr equality and ite (maximum depth 256).");
}
