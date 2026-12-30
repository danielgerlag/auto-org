using AutoOrg.Core;
using AutoOrg.Runtime;
using Orleans.Metadata;
using Orleans.Runtime;

namespace AutoOrg.Runtime.Orleans;

/// <summary>
/// The bundle a silo's actor grains start from and the bindings they run it with. Every silo must register it as a singleton.
/// </summary>
public sealed class OrleansActorSettings
{
    private readonly IReadOnlyDictionary<string, double>? _tunables;

    /// <exception cref="OrgBindingsValidationException">
    /// A <c>[tunables]</c> override isn't declared by <paramref name="bundle"/>, or is outside the range it was proven for.
    /// </exception>
    public OrleansActorSettings(OrgBundle bundle, OrgRuntimeConfig config)
    {
        _tunables = config.TunableOverrides;
        Bundle = bundle;
        Kernel = CreateKernel(bundle.Spec);
    }

    public OrgBundle Bundle { get; }

    /// <summary>The kernel for <see cref="Bundle"/>, with the overrides.</summary>
    internal OrgStepKernel Kernel { get; }

    /// <summary>A kernel for a bundle a grain migrated to, whose tunables may differ.</summary>
    internal OrgStepKernel CreateKernel(OrgSpec spec)
    {
        OrgBindingsLoader.ValidateTunables(_tunables, spec);
        return new OrgStepKernel(spec, _tunables);
    }
}

/// <summary>Stops a silo from starting without <see cref="OrleansActorSettings"/>: Orleans reads grain properties at startup.</summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class RequiresActorSettingsAttribute : Attribute, IGrainPropertiesProviderAttribute
{
    public void Populate(IServiceProvider services, Type grainClass, GrainType grainType, Dictionary<string, string> properties)
    {
        if (services.GetService(typeof(OrleansActorSettings)) is null)
            throw new OrgConfigurationException(
                $"{grainClass.Name} needs the bundle and its bindings. Register them with services.AddSingleton(new OrleansActorSettings(bundle, config)).");
    }
}
