using System.Collections.Concurrent;
using System.Globalization;
using AutoOrg.Core;
using AutoOrg.Runtime.Foundry;
using Wasmtime;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Server;

/// <summary>
/// Zero-capability sandboxed WebAssembly `extern` dispatcher powered by Wasmtime.
/// Enforces deterministic fuel budgets (`fuel`), denies WASI/filesystem/network access,
/// maps `.aorg` declared parameter order to exported WASM scalars, and returns typed results
/// so `.aorg` `ensures` postconditions still validate and roll back violations cleanly.
/// </summary>
public sealed class WasmExternDispatcher : IOrgExternDispatcher, IDisposable
{
    private readonly IReadOnlyDictionary<string, ExternBindingEntry> _bindings;
    private readonly Dictionary<string, ExternFnDecl> _decls;
    private readonly string? _baseDir;
    private readonly bool _restrictToBaseDir;
    private readonly Engine _engine;
    private readonly ConcurrentDictionary<string, (long LastWriteUtcTicks, Module Module)> _modules = new(StringComparer.Ordinal);

    public WasmExternDispatcher(
        IReadOnlyDictionary<string, ExternBindingEntry> bindings,
        IReadOnlyList<ExternFnDecl> externDecls,
        string? baseDirectory = null,
        bool restrictToBaseDir = false)
    {
        _bindings = bindings;
        _decls = externDecls.ToDictionary(e => e.Name, StringComparer.Ordinal);
        _baseDir = baseDirectory;
        _restrictToBaseDir = restrictToBaseDir;
        // With signals, a module that divides by zero or reads past its memory ends the whole server on Windows, where .NET
        // turns on hardware shadow stacks (https://github.com/bytecodealliance/wasmtime-dotnet/issues/374).
        _engine = new Engine(new Config().WithFuelConsumption(true).WithSignalsBasedTraps(false));
    }

    public Task<object?> InvokeAsync(
        string externName,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct = default)
    {
        if (!_bindings.TryGetValue(externName, out var entry))
            throw new InvalidOperationException($"No [externs.{externName}] binding configured.");
        if (!string.Equals(entry.Backend, "wasm", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"WasmExternDispatcher cannot execute backend '{entry.Backend}' for '{externName}'.");
        if (string.IsNullOrWhiteSpace(entry.ModulePath))
            throw new InvalidOperationException($"WASM extern '{externName}' requires 'module' path in bindings.");

        var baseRoot = Path.GetFullPath(_baseDir ?? Directory.GetCurrentDirectory());
        if (_restrictToBaseDir && Path.IsPathRooted(entry.ModulePath))
            throw new UnauthorizedAccessException($"WASM module path '{entry.ModulePath}' cannot be absolute in multi-tenant API mode.");

        var resolvedPath = Path.IsPathRooted(entry.ModulePath)
            ? Path.GetFullPath(entry.ModulePath)
            : Path.GetFullPath(Path.Combine(baseRoot, entry.ModulePath));

        if (_restrictToBaseDir)
        {
            var rootWithSep = baseRoot.EndsWith(Path.DirectorySeparatorChar) ? baseRoot : baseRoot + Path.DirectorySeparatorChar;
            if (!resolvedPath.StartsWith(rootWithSep, StringComparison.Ordinal))
                throw new UnauthorizedAccessException($"WASM module path '{entry.ModulePath}' escapes allowed base directory.");
        }

        long mtime = File.GetLastWriteTimeUtc(resolvedPath).Ticks;
        var cached = _modules.AddOrUpdate(
            resolvedPath,
            p => (mtime, Module.FromFile(_engine, p)),
            (p, existing) =>
            {
                if (existing.LastWriteUtcTicks == mtime) return existing;
                var reloaded = Module.FromFile(_engine, p);
                try { existing.Module.Dispose(); } catch { }
                return (mtime, reloaded);
            });
        var module = cached.Module;
        var exportName = string.IsNullOrWhiteSpace(entry.ExportName) ? externName : entry.ExportName;

        using var linker = new Linker(_engine);
        using var store = new Store(_engine);
        store.Fuel = (ulong)Math.Max(1, entry.FuelLimit);

        var instance = linker.Instantiate(store, module);
        var fn = instance.GetFunction(exportName)
            ?? throw new InvalidOperationException($"WASM module '{resolvedPath}' does not export function '{exportName}'.");

        var decl = _decls.TryGetValue(externName, out var d) ? d : null;
        var wasmArgs = BuildWasmArgs(fn, decl, args);
        var rawResult = fn.Invoke(wasmArgs);
        return Task.FromResult(ConvertResult(rawResult, decl?.ReturnType));
    }

    private static ValueBox[] BuildWasmArgs(
        Function fn,
        ExternFnDecl? decl,
        IReadOnlyDictionary<string, object?> args)
    {
        var paramKinds = fn.Parameters;
        var orderedNames = decl is not null
            ? decl.Params.Select(p => p.Name).ToList()
            : args.Keys.ToList();

        if (orderedNames.Count != paramKinds.Count)
            throw new InvalidOperationException($"WASM function expects {paramKinds.Count} parameter(s) but {orderedNames.Count} supplied.");

        var result = new ValueBox[paramKinds.Count];
        for (int i = 0; i < paramKinds.Count; i++)
        {
            args.TryGetValue(orderedNames[i], out var val);
            result[i] = paramKinds[i] switch
            {
                ValueKind.Int32 => (ValueBox)(val is bool b ? (b ? 1 : 0) : Convert.ToInt32(val ?? 0, CultureInfo.InvariantCulture)),
                ValueKind.Int64 => (ValueBox)Convert.ToInt64(val ?? 0L, CultureInfo.InvariantCulture),
                ValueKind.Float32 => (ValueBox)Convert.ToSingle(val ?? 0f, CultureInfo.InvariantCulture),
                ValueKind.Float64 => (ValueBox)Convert.ToDouble(val ?? 0d, CultureInfo.InvariantCulture),
                _ => throw new NotSupportedException($"Unsupported WASM parameter kind '{paramKinds[i]}'.")
            };
        }
        return result;
    }

    private static object? ConvertResult(object? raw, string? returnType)
    {
        if (raw is null) return null;
        return returnType switch
        {
            "Bool" => raw is int i ? i != 0 : raw is long l ? l != 0 : Convert.ToBoolean(raw, CultureInfo.InvariantCulture),
            "Int" => Convert.ToInt32(raw, CultureInfo.InvariantCulture),
            "Float" => Convert.ToDouble(raw, CultureInfo.InvariantCulture),
            _ => raw
        };
    }

    public void Dispose()
    {
        foreach (var (_, entry) in _modules)
        {
            try { entry.Module.Dispose(); } catch { }
        }
        _modules.Clear();
        _engine.Dispose();
    }
}

/// <summary>
/// Routes `.aorg` `extern` calls to the right declarative backend (`http` or `wasm`) per extern name.
/// </summary>
public sealed class CompositeExternDispatcher : IOrgExternDispatcher, IDisposable
{
    private readonly Dictionary<string, IOrgExternDispatcher> _routes = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _owned = [];

    public static IOrgExternDispatcher? CreateFromBindings(OrgRuntimeConfig config, OrgSpec spec, bool restrictWasmToBaseDir = false)
    {
        if (config.ExternBindings is null || config.ExternBindings.Count == 0) return null;
        var httpBindings = new Dictionary<string, ExternBindingEntry>(StringComparer.Ordinal);
        var wasmBindings = new Dictionary<string, ExternBindingEntry>(StringComparer.Ordinal);

        foreach (var (name, entry) in config.ExternBindings)
        {
            var kind = (entry.Backend ?? "http").ToLowerInvariant();
            if (kind == "wasm") wasmBindings[name] = entry;
            else if (kind == "http") httpBindings[name] = entry;
            else throw new NotSupportedException($"Unsupported extern backend '{entry.Backend}' for '{name}'. Expected 'http' or 'wasm'.");
        }

        if (wasmBindings.Count == 0)
            return new HttpExternDispatcher(httpBindings);
        if (httpBindings.Count == 0)
            return new WasmExternDispatcher(wasmBindings, spec.ExternFunctions, config.BaseDirectory, restrictWasmToBaseDir);

        var comp = new CompositeExternDispatcher();
        var httpDisp = new HttpExternDispatcher(httpBindings);
        var wasmDisp = new WasmExternDispatcher(wasmBindings, spec.ExternFunctions, config.BaseDirectory, restrictWasmToBaseDir);
        comp._owned.Add(httpDisp);
        comp._owned.Add(wasmDisp);
        foreach (var k in httpBindings.Keys) comp._routes[k] = httpDisp;
        foreach (var k in wasmBindings.Keys) comp._routes[k] = wasmDisp;
        return comp;
    }

    public Task<object?> InvokeAsync(string externName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
    {
        if (!_routes.TryGetValue(externName, out var target))
            throw new InvalidOperationException($"No [externs.{externName}] binding configured.");
        return target.InvokeAsync(externName, ctx, args, ct);
    }

    public void Dispose()
    {
        foreach (var d in _owned)
        {
            try { d.Dispose(); } catch { }
        }
    }
}
