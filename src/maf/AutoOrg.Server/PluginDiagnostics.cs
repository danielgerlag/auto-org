using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using AutoOrg.Plugin.Sdk;
using AutoOrg.Runtime;

namespace AutoOrg.Server;

// The registry is the lifetime boundary, including on failed startup attempts.
internal static class PluginDiagnostics
{
    internal sealed record Report(string Id, string Version, string Source, string State, string Health,
        double RegistrationMs, double StartupMs, string[] Exports, string[] Dependencies);

    private sealed class Package(PluginManifest manifest, string source)
    {
        internal volatile string State = "inactive";
        internal double RegistrationMs;
        internal double StartupMs;
        internal IPluginLifecycle[] Resources = [];

        internal Report Read()
        {
            var health = PluginHealth.Unknown;
            if (State == "active")
            {
                foreach (var probe in Resources.OfType<IPluginHealth>())
                {
                    PluginHealth value;
                    try { value = probe.Health; }
                    catch (Exception) { value = PluginHealth.Unhealthy; }
                    if (value > health) health = value;
                }
            }
            return new(manifest.Id, manifest.Version, source, State, health.ToString().ToLowerInvariant(),
                Math.Round(RegistrationMs, 2), Math.Round(StartupMs, 2), manifest.Exports,
                manifest.Requires?.Values.SelectMany(a => a).Distinct().Order(StringComparer.Ordinal).ToArray() ?? []);
        }
    }

    private static readonly ConditionalWeakTable<RuntimeProviders, Dictionary<string, Package>> Hosts = new();
    private static readonly Meter Meter = new("AutoOrg.Server.Plugins");
    private static readonly Counter<long> Failures = Meter.CreateCounter<long>("autoorg.plugin.failures");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("autoorg.plugin.duration", "ms");

    internal static void Record(RuntimeProviders providers, PluginManifest manifest, string source)
        => Hosts.GetOrCreateValue(providers).Add(manifest.Id, new Package(manifest, source));

    internal static void Registered(RuntimeProviders providers, string id, int first, long start)
    {
        var package = Hosts.GetOrCreateValue(providers)[id];
        package.Resources = providers.Lifecycles.Skip(first).ToArray();
        package.State = "registered";
        package.RegistrationMs = Elapsed(id, "registration", start);
    }

    internal static void Activate(RuntimeProviders providers)
    {
        if (Hosts.TryGetValue(providers, out var packages))
            foreach (var p in packages.Values)
                if (p.State == "registered") p.State = "active";
    }

    internal static void Deactivate(RuntimeProviders providers)
    {
        if (Hosts.TryGetValue(providers, out var packages))
            foreach (var p in packages.Values)
                if (p.State == "active") p.State = "stopped";
    }

    internal static string Owner(RuntimeProviders providers, IPluginLifecycle resource)
    {
        if (Hosts.TryGetValue(providers, out var packages))
            foreach (var (id, p) in packages)
                if (p.Resources.Contains(resource, ReferenceEqualityComparer.Instance)) return id;
        return "(host)";
    }

    internal static void Started(RuntimeProviders providers, string id, long start)
    {
        var ms = Elapsed(id, "startup", start);
        if (Hosts.TryGetValue(providers, out var packages) && packages.TryGetValue(id, out var package))
            package.StartupMs += ms;
    }

    private static double Elapsed(string id, string phase, long start)
    {
        var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Duration.Record(ms, new("plugin", id), new("phase", phase));
        return ms;
    }

    internal static void Failed(string id, string phase)
        => Failures.Add(1, new("plugin", id), new("phase", phase));

    internal static Report[] Snapshot(RuntimeProviders providers) =>
        Hosts.TryGetValue(providers, out var packages) ? packages.Values.Select(p => p.Read()).ToArray() : [];
}
