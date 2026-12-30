using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Orleans;

namespace AutoOrg.Tests;

internal static class OrleansTestSettings
{
    private const string NoActorsSource = """
        org NoActors version "1.0.0"
          msg Unused(id: Id)
        """;

    /// <summary>For silos whose tests use only the inbox or role task grains.</summary>
    public static OrleansActorSettings NoActors { get; } = For(OrgBundle.Build(AorgParser.Parse(NoActorsSource), NoActorsSource));

    /// <summary><paramref name="bundle"/> without bindings.</summary>
    public static OrleansActorSettings For(OrgBundle bundle)
        => new(bundle, new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()));
}
