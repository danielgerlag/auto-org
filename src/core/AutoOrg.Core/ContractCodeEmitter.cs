using System.Text;

namespace AutoOrg.Core;

/// <summary>
/// Plane 2 Zero-Logic Contract Emitter for C# and Python.
/// Emits ONLY immutable DTOs, enums, typed tool/extern interfaces, and entity name constants —
/// ZERO actor logic, ZERO agent loops, and ZERO framework SDK imports.
/// </summary>
public static class ContractCodeEmitter
{
    public static string EmitPythonContracts(OrgSpec spec)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# AUTO-GENERATED Plane 2 Zero-Logic Contracts — DO NOT EDIT");
        sb.AppendLine($"# Source Org: {spec.Name} v{spec.Version}");
        sb.AppendLine("from __future__ import annotations");
        sb.AppendLine("from typing import Literal, Protocol, TypedDict");
        sb.AppendLine();

        // Name constants
        sb.AppendLine($"class {spec.Name}Names:");
        if (spec.Actors.Count > 0)
        {
            sb.AppendLine("    class Actors:");
            foreach (var a in spec.Actors) sb.AppendLine($"        {a.Name} = \"{a.Name}\"");
        }
        if (spec.Agents.Count > 0)
        {
            sb.AppendLine("    class Agents:");
            foreach (var a in spec.Agents) sb.AppendLine($"        {a.Name} = \"{a.Name}\"");
        }
        if (spec.Roles.Count > 0)
        {
            sb.AppendLine("    class Roles:");
            foreach (var r in spec.Roles) sb.AppendLine($"        {r.Name} = \"{r.Name}\"");
        }
        if (spec.RoleTaskDecls.Count > 0)
        {
            sb.AppendLine("    class RoleTasks:");
            foreach (var rt in spec.RoleTaskDecls) sb.AppendLine($"        {SafeIdent(rt.Name)} = \"{rt.Name}\"");
        }
        if (spec.Memories.Count > 0)
        {
            sb.AppendLine("    class Memories:");
            foreach (var m in spec.Memories) sb.AppendLine($"        {m.Name} = \"{m.Name}\"");
        }
        sb.AppendLine();

        var enumNames = spec.Enums.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var e in spec.Enums)
        {
            var lits = string.Join(", ", e.Values.Select(v => $"\"{v}\""));
            sb.AppendLine($"{SafeIdent(e.Name)} = Literal[{lits}]");
        }
        if (spec.Enums.Count > 0) sb.AppendLine();

        sb.AppendLine("class OrgCallContext(TypedDict, total=False):");
        sb.AppendLine("    correlation_id: str");
        sb.AppendLine("    caller_principal: str");
        sb.AppendLine("    idempotency_key: str | None");
        sb.AppendLine();
        sb.AppendLine("class OrgFile(TypedDict):");
        sb.AppendLine("    id: str");
        sb.AppendLine("    sha256: str");
        sb.AppendLine("    media_type: str");
        sb.AppendLine("    filename: str");
        sb.AppendLine("    size_bytes: int");
        sb.AppendLine();

        foreach (var m in spec.Messages)
        {
            sb.AppendLine($"class {SafeIdent(m.Name)}(TypedDict):");
            if (m.Fields.Count == 0)
                sb.AppendLine("    pass");
            else
                foreach (var f in m.Fields)
                    sb.AppendLine($"    {f.Name}: {MapPyType(f.TypeName, enumNames)}");
            sb.AppendLine();
        }

        foreach (var rt in spec.RoleTaskDecls)
        {
            sb.AppendLine($"class {SafeIdent(rt.Name)}Context(TypedDict):");
            if (rt.Params.Count == 0)
                sb.AppendLine("    pass");
            else
                foreach (var p in rt.Params)
                    sb.AppendLine($"    {p.Name}: {MapPyType(p.TypeName, enumNames)}");
            sb.AppendLine();

            sb.AppendLine($"class {SafeIdent(rt.Name)}Response(TypedDict):");
            foreach (var rf in rt.ResponseFields)
                sb.AppendLine($"    {rf.Name}: {MapPyType(rf.TypeName, enumNames)}");
            sb.AppendLine();
        }

        foreach (var t in spec.Tools)
        {
            sb.AppendLine($"class {SafeIdent(t.Name)}Tool(Protocol):");
            if (t.OpDecls.Count == 0)
                sb.AppendLine("    ...");
            else
                foreach (var op in t.OpDecls)
                {
                    var pars = new List<string> { "self", "ctx: OrgCallContext" };
                    foreach (var p in op.Params)
                        pars.Add($"{p.Name}: {MapPyType(p.TypeName, enumNames)}");
                    sb.AppendLine($"    async def {op.Name}({string.Join(", ", pars)}) -> {MapPyType(op.ReturnType, enumNames)}: ...");
                }
            sb.AppendLine();
        }

        if (spec.ExternFunctions.Count > 0)
        {
            sb.AppendLine($"class {spec.Name}Externs(Protocol):");
            foreach (var fn in spec.ExternFunctions)
            {
                var pars = new List<string> { "self", "ctx: OrgCallContext" };
                foreach (var p in fn.Params)
                    pars.Add($"{p.Name}: {MapPyType(p.TypeName, enumNames)}");
                sb.AppendLine($"    async def {fn.Name}({string.Join(", ", pars)}) -> {MapPyType(fn.ReturnType, enumNames)}: ...");
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static string EmitCSharpContracts(OrgSpec spec)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/> Plane 2 Zero-Logic Data & Interface Contracts");
        sb.AppendLine($"// Source Org: {spec.Name} v{spec.Version}");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Threading;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine("using AutoOrg.Core;");
        sb.AppendLine();
        sb.AppendLine($"namespace {spec.Name}.Contracts;");
        sb.AppendLine();

        var enumNames = spec.Enums.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var e in spec.Enums)
            sb.AppendLine($"public enum {SafeIdent(e.Name)} {{ {string.Join(", ", e.Values)} }}");
        if (spec.Enums.Count > 0) sb.AppendLine();

        foreach (var m in spec.Messages)
        {
            var ctor = string.Join(", ", m.Fields.Select(f => $"{MapCsType(f.TypeName, enumNames)} {ToPascal(f.Name)}"));
            sb.AppendLine($"public sealed record {SafeIdent(m.Name)}({ctor});");
        }
        foreach (var rt in spec.RoleTaskDecls)
        {
            var ctxCtor = string.Join(", ", rt.Params.Select(p => $"{MapCsType(p.TypeName, enumNames)} {ToPascal(p.Name)}"));
            sb.AppendLine($"public sealed record {SafeIdent(rt.Name)}Context({ctxCtor});");
            var resCtor = string.Join(", ", rt.ResponseFields.Select(rf => $"{MapCsType(rf.TypeName, enumNames)} {ToPascal(rf.Name)}"));
            sb.AppendLine($"public sealed record {SafeIdent(rt.Name)}Response({resCtor});");
        }
        sb.AppendLine();

        foreach (var t in spec.Tools)
        {
            sb.AppendLine($"[OrgToolContract(\"{t.Name}\")]");
            sb.AppendLine($"public interface I{SafeIdent(t.Name)}Tool");
            sb.AppendLine("{");
            foreach (var op in t.OpDecls)
            {
                var pars = new List<string> { "OrgCallContext ctx" };
                foreach (var p in op.Params) pars.Add($"{MapCsType(p.TypeName, enumNames)} {ToCamel(p.Name)}");
                pars.Add("CancellationToken ct = default");
                sb.AppendLine($"    [OrgToolOp(\"{op.Name}\")]");
                sb.AppendLine($"    Task<{MapCsType(op.ReturnType, enumNames)}> {ToPascal(op.Name)}Async({string.Join(", ", pars)});");
            }
            sb.AppendLine("}");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string SafeIdent(string name) => name.Replace('.', '_');

    private static string MapPyType(string t, HashSet<string> enums)
    {
        var trimmed = t.Trim();
        if (trimmed.EndsWith('?'))
            return $"{MapPyType(trimmed[..^1], enums)} | None";
        if (trimmed.Length > 8 && trimmed.StartsWith("Option<", StringComparison.Ordinal) && trimmed[^1] == '>')
            return $"{MapPyType(trimmed[7..^1], enums)} | None";
        if (trimmed.Length > 6 && trimmed.StartsWith("List<", StringComparison.Ordinal) && trimmed[^1] == '>')
            return $"list[{MapPyType(trimmed[5..^1], enums)}]";
        return trimmed switch
        {
            "Int" => "int",
            "Bool" => "bool",
            "Float" => "float",
            "File" => "OrgFile",
            "Str" or "Id" or "Hash" => "str",
            var e when enums.Contains(e) => e,
            _ => "str"
        };
    }

    private static string MapCsType(string t, HashSet<string> enums)
    {
        var trimmed = t.Trim();
        if (trimmed.EndsWith('?'))
            return $"{MapCsType(trimmed[..^1], enums)}?";
        if (trimmed.Length > 8 && trimmed.StartsWith("Option<", StringComparison.Ordinal) && trimmed[^1] == '>')
            return $"{MapCsType(trimmed[7..^1], enums)}?";
        if (trimmed.Length > 6 && trimmed.StartsWith("List<", StringComparison.Ordinal) && trimmed[^1] == '>')
            return $"IReadOnlyList<{MapCsType(trimmed[5..^1], enums)}>";
        return trimmed switch
        {
            "Int" => "int",
            "Bool" => "bool",
            "Float" => "double",
            "File" => "OrgFile",
            "Str" or "Id" or "Hash" => "string",
            var e when enums.Contains(e) => e,
            _ => "string"
        };
    }

    private static string ToPascal(string name)
        => string.Concat(name.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(p => char.ToUpperInvariant(p[0]) + (p.Length > 1 ? p[1..] : "")));

    private static string ToCamel(string name)
    {
        var p = ToPascal(name);
        return p.Length == 0 ? p : char.ToLowerInvariant(p[0]) + p[1..];
    }
}
