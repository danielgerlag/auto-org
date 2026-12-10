namespace AutoOrg.Core;

[AttributeUsage(AttributeTargets.Interface)]
public sealed class OrgToolContractAttribute(string toolName) : Attribute
{
    public string ToolName { get; } = toolName;
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class OrgToolOpAttribute(string opName) : Attribute
{
    public string OpName { get; } = opName;
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class OrgExternFnAttribute(string externName) : Attribute
{
    public string ExternName { get; } = externName;
}
