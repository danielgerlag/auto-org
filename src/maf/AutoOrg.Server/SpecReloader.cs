using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;

namespace AutoOrg.Server;

/// <summary>Swaps the running program for the edited `--spec` file, when the new one verifies and keeps the contract or can migrate to it.</summary>
internal sealed class SpecReloader(
    string? specPath, OrgFabricEngine engine, string source, DeferredRoleTaskInbox? deferredInbox, WebhookRoleTaskBroker? webhookBroker) : IDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IReadOnlyList<RoleDecl> _appliedRoles = engine.ActiveBundle.Spec.Roles;
    private string _latestSource = source;

    /// <summary>The text of the program in force.</summary>
    public string LatestSource => Volatile.Read(ref _latestSource);

    public void Dispose() => _lock.Dispose();

    public async Task<(bool Reloaded, string Detail)> TryReloadAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(specPath))
            return (false, "No --spec path configured.");
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (nextBundle, nextRaw, _) = await ApplianceHostBuilder.CompileAndVerifySpecAsync(specPath, ct).ConfigureAwait(false);
            var current = engine.ActiveBundle;
            bool rolesChanged = !_appliedRoles.SequenceEqual(nextBundle.Spec.Roles)
                || !current.Spec.Roles.SequenceEqual(nextBundle.Spec.Roles);
            if (!rolesChanged && nextBundle.LawSha256 == current.LawSha256 && nextBundle.ContractSha256 == current.ContractSha256)
                return (false, "No changes detected.");

            string detail;
            if (nextBundle.ContractSha256 == current.ContractSha256)
            {
                engine.HotSwapBundle(nextBundle);
                detail = $"Hot-swapped law {current.LawSha256[..8]} -> {nextBundle.LawSha256[..8]}";
            }
            else if (nextBundle.CanHotSwapFrom(current, ProofPolicy.DevBfs, out var reason))
            {
                await engine.UpgradeBundleAsync(nextBundle, UpgradePolicy.MigrateInPlace, ct).ConfigureAwait(false);
                detail = $"Migrated in-place to v{nextBundle.Spec.Version} ({nextBundle.LawSha256[..8]})";
            }
            else
                return (false, $"Reload rejected (breaking contract change): {reason}");

            if (deferredInbox is not null)
                await deferredInbox.UpdateRolesAsync(nextBundle.Spec.Roles, ct).ConfigureAwait(false);
            webhookBroker?.UpdateRoles(nextBundle.Spec.Roles);
            _appliedRoles = nextBundle.Spec.Roles;
            Volatile.Write(ref _latestSource, nextRaw);
            return (true, detail);
        }
        catch (Exception ex)
        {
            return (false, $"Reload failed: {ex.Message}");
        }
        finally
        {
            _lock.Release();
        }
    }
}
