using System.Reflection;
using System.Text.Json;
using AutoOrg.Core;
using Microsoft.Extensions.AI;

namespace AutoOrg.Runtime.Foundry;

public interface IOrgExternDispatcher
{
    Task<object?> InvokeAsync(string externName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default);
}

/// <summary>
/// Attenuated capability handle passed to Plane 3 `external_impl` custom agents.
/// Exposes ONLY the agent's declared tools, memory read/propose context, and typed emit capabilities.
/// </summary>
public sealed record AgentCapabilityShell(
    string AgentName,
    string CorrelationId,
    int MaxTurns,
    string EscalatesToRole,
    string CompiledInstructions,
    IList<AITool> BoundTools,
    IChatClient? ChatClient);

/// <summary>
/// Bridges strongly-typed Plane 2 Roslyn-generated interfaces (`[OrgToolContract]`, `[OrgToolOp]`, `[OrgExternFn]`)
/// into Plane 1's generic `OrgFabricEngine` with zero boilerplate.
/// </summary>
public static class TypedContractBridge
{
    public static IOrgToolAdapter AdaptTool<TInterface>(TInterface implementation) where TInterface : class
    {
        var iface = typeof(TInterface);
        var contractAttr = iface.GetCustomAttribute<OrgToolContractAttribute>()
            ?? throw new InvalidOperationException($"Interface '{iface.Name}' is missing [OrgToolContract].");

        var opMap = new Dictionary<string, MethodInfo>(StringComparer.Ordinal);
        foreach (var method in iface.GetMethods())
        {
            var opAttr = method.GetCustomAttribute<OrgToolOpAttribute>();
            if (opAttr is not null)
                opMap[opAttr.OpName] = method;
        }

        return new ReflectedToolAdapter(contractAttr.ToolName, implementation, opMap);
    }

    public static IOrgExternDispatcher AdaptExterns(object implementation)
    {
        var map = new Dictionary<string, MethodInfo>(StringComparer.Ordinal);
        foreach (var iface in implementation.GetType().GetInterfaces().Append(implementation.GetType()))
        {
            foreach (var method in iface.GetMethods())
            {
                var attr = method.GetCustomAttribute<OrgExternFnAttribute>();
                if (attr is not null)
                    map[attr.ExternName] = method;
            }
        }
        return new ReflectedExternDispatcher(implementation, map);
    }

    private sealed class ReflectedToolAdapter(
        string toolName,
        object target,
        Dictionary<string, MethodInfo> ops) : IOrgToolAdapter
    {
        public string ToolName => toolName;

        public Task<object?> InvokeAsync(
            string opName,
            OrgCallContext ctx,
            IReadOnlyDictionary<string, object?> args,
            CancellationToken ct = default)
        {
            if (!ops.TryGetValue(opName, out var method))
                throw new InvalidOperationException($"Tool '{toolName}' does not expose op '{opName}'.");
            return InvokeMethodAsync(target, method, ctx, args, ct);
        }
    }

    private sealed class ReflectedExternDispatcher(
        object target,
        Dictionary<string, MethodInfo> fns) : IOrgExternDispatcher
    {
        public Task<object?> InvokeAsync(
            string externName,
            OrgCallContext ctx,
            IReadOnlyDictionary<string, object?> args,
            CancellationToken ct = default)
        {
            if (!fns.TryGetValue(externName, out var method))
                throw new InvalidOperationException($"No Plane 3 extern fn implementation registered for '{externName}'.");
            return InvokeMethodAsync(target, method, ctx, args, ct);
        }
    }

    private static async Task<object?> InvokeMethodAsync(
        object target,
        MethodInfo method,
        OrgCallContext ctx,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct)
    {
        var pars = method.GetParameters();
        var invokeArgs = new object?[pars.Length];
        int positionalIdx = 0;

        for (int i = 0; i < pars.Length; i++)
        {
            var p = pars[i];
            if (p.ParameterType == typeof(OrgCallContext))
            {
                invokeArgs[i] = ctx;
            }
            else if (p.ParameterType == typeof(CancellationToken))
            {
                invokeArgs[i] = ct;
            }
            else
            {
                var raw = FindArgValue(args, p.Name!, positionalIdx++);
                invokeArgs[i] = CoerceArg(raw, p.ParameterType);
            }
        }

        var ret = method.Invoke(target, invokeArgs);
        if (ret is Task task)
        {
            await task.ConfigureAwait(false);
            var taskType = task.GetType();
            if (taskType.IsGenericType)
                return taskType.GetProperty("Result")?.GetValue(task);
            return null;
        }
        return ret;
    }

    private static object? FindArgValue(IReadOnlyDictionary<string, object?> args, string csParamName, int positionalIdx)
    {
        if (args.TryGetValue(csParamName, out var exact)) return exact;
        var snake = ToSnakeCase(csParamName);
        if (args.TryGetValue(snake, out var bySnake)) return bySnake;
        foreach (var kv in args)
        {
            if (string.Equals(kv.Key.Replace("_", ""), csParamName, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }
        if (args.TryGetValue($"arg{positionalIdx}", out var byPos)) return byPos;
        return null;
    }

    private static object? CoerceArg(object? raw, Type targetType)
    {
        if (raw is null) return targetType.IsValueType ? Activator.CreateInstance(targetType) : null;
        if (targetType.IsInstanceOfType(raw)) return raw;
        if (raw is JsonElement je)
        {
            if (targetType == typeof(string)) return je.ValueKind == JsonValueKind.String ? je.GetString() : je.GetRawText();
            if (targetType == typeof(int)) return je.GetInt32();
            if (targetType == typeof(bool)) return je.GetBoolean();
            if (targetType == typeof(double)) return je.GetDouble();
        }
        if (targetType.IsEnum) return Enum.Parse(targetType, raw.ToString()!, ignoreCase: true);
        if (targetType == typeof(string)) return raw.ToString();
        if (targetType == typeof(int)) return Convert.ToInt32(raw);
        if (targetType == typeof(bool)) return Convert.ToBoolean(raw);
        if (targetType == typeof(double)) return Convert.ToDouble(raw);
        return Convert.ChangeType(raw, targetType);
    }

    private static string ToSnakeCase(string s)
    {
        var chars = new List<char>(s.Length + 4);
        for (int i = 0; i < s.Length; i++)
        {
            if (i > 0 && char.IsUpper(s[i])) chars.Add('_');
            chars.Add(char.ToLowerInvariant(s[i]));
        }
        return new string(chars.ToArray());
    }
}
