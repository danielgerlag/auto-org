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

    /// <summary><paramref name="bundle"/> without bindings, on a host that requires no proof.</summary>
    public static OrleansActorSettings For(OrgBundle bundle) => For(bundle, new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>()));

    /// <summary>A host that requires no proof.</summary>
    public static OrleansActorSettings For(OrgBundle bundle, OrgRuntimeConfig config) => new(bundle, config, ProofPolicy.UnsafeUnverified, ProofTrustOptions.None);
}
