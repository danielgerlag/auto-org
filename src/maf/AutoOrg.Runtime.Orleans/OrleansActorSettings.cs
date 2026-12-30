using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AutoOrg.Core;
using AutoOrg.Runtime;
using Orleans;
using Orleans.Metadata;
using Orleans.Runtime;

namespace AutoOrg.Runtime.Orleans;

/// <summary>
/// The bundle a silo's actor grains start from, the bindings they run it with, and the proof the host requires of it and of every
/// bundle a grain migrated to. Every silo must register it as a singleton.
/// </summary>
public sealed class OrleansActorSettings
{
    private const int MaxRememberedBundles = 64;

    private readonly IReadOnlyDictionary<string, double>? _tunables;
    private readonly ProofPolicy _proofPolicy;
    private readonly ProofTrustOptions _proofTrust;
    private readonly ConcurrentDictionary<string, Lazy<Task<BundleAdmission>>> _admissions = new(StringComparer.Ordinal);

    /// <param name="proofPolicy">The least proof a grain accepts, also for a bundle stored before this host started.</param>
    /// <param name="proofTrust">The keys and checks for <paramref name="proofPolicy"/>. <see cref="ProofTrustOptions.None"/> trusts no key.</param>
    /// <exception cref="OrgBundleIntegrityException"><paramref name="bundle"/> doesn't meet <paramref name="proofPolicy"/>.</exception>
    /// <exception cref="OrgBindingsValidationException">
    /// A <c>[tunables]</c> override isn't declared by <paramref name="bundle"/>, or is outside the range it was proven for.
    /// </exception>
    public OrleansActorSettings(OrgBundle bundle, OrgRuntimeConfig config, ProofPolicy proofPolicy, ProofTrustOptions proofTrust)
    {
        ArgumentNullException.ThrowIfNull(proofTrust);
        bundle.VerifyIntegrity(proofPolicy, proofTrust);
        _proofPolicy = proofPolicy;
        _proofTrust = proofTrust;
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

    /// <summary>
    /// Checks a stored or offered bundle against the host's policy. All grains of the silo share the answer, and the check runs off
    /// the grain's scheduler, because re-verifying a proof can take long.
    /// </summary>
    internal Task<BundleAdmission> AdmitAsync(string manifestJson)
    {
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifestJson)));
        if (_admissions.Count >= MaxRememberedBundles && !_admissions.ContainsKey(id)) _admissions.Clear();
        return _admissions.GetOrAdd(id, _ => new(() => Task.Run(() => Admit(manifestJson)))).Value;
    }

    private BundleAdmission Admit(string manifestJson)
    {
        try { return new(OrgBundle.FromManifestJson(manifestJson, _proofPolicy, _proofTrust), null); }
        catch (Exception ex)
        {
            // A stored manifest can be damaged in ways that the checks don't expect. The grain must still activate.
            OrgBundle? unverified = null;
            try { unverified = OrgBundle.ReadWithoutVerifying(manifestJson); } catch { }
            return new(unverified, ex.Message);
        }
    }
}

/// <summary>
/// The host's answer for one bundle. With a <paramref name="Refusal"/>, <paramref name="Bundle"/> is unverified and must not run. It is
/// null when the manifest can't be read.
/// </summary>
internal sealed record BundleAdmission(OrgBundle? Bundle, string? Refusal);

/// <summary>
/// The grain's stored bundle doesn't meet the host's proof policy. The grain runs no turns and delivers no effects until it is
/// migrated to a bundle that does.
/// </summary>
[GenerateSerializer]
public sealed class ActorBundleRejectedException(string message) : Exception(message);

/// <summary>Stops a silo from starting without <see cref="OrleansActorSettings"/>: Orleans reads grain properties at startup.</summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class RequiresActorSettingsAttribute : Attribute, IGrainPropertiesProviderAttribute
{
    public void Populate(IServiceProvider services, Type grainClass, GrainType grainType, Dictionary<string, string> properties)
    {
        if (services.GetService(typeof(OrleansActorSettings)) is null)
            throw new OrgConfigurationException(
                $"{grainClass.Name} needs the bundle and its bindings. Register them with services.AddSingleton(new OrleansActorSettings(bundle, config, proofPolicy, proofTrust)).");
    }
}
