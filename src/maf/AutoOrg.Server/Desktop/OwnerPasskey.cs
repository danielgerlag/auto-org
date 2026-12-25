using System.Collections.Concurrent;
using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Objects;

namespace AutoOrg.Server;

/// <summary>
/// The owner's passkey. Only its public key is stored, so nothing on disk or in the agent's hands can sign an approval.
/// First enrollment is trusted on first use; replacing a passkey needs `aorg-server owner reset`.
/// </summary>
internal sealed class OwnerPasskey
{
    public sealed record Credential(string Id, string PublicKey, uint SignCount, string OwnerName, DateTimeOffset EnrolledAt);
    private sealed record Pending<T>(T Options, DateTimeOffset ExpiresAt);

    private static readonly TimeSpan CeremonyLifetime = TimeSpan.FromMinutes(5);

    private readonly string _path;
    private readonly Fido2 _fido;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, Pending<AssertionOptions>> _assertions = new(StringComparer.Ordinal);
    private Pending<CredentialCreateOptions>? _enrollment;
    private Credential? _credential;

    public OwnerPasskey(string directory, string origin)
    {
        _path = PathIn(directory);
        _credential = DesktopFiles.ReadJson<Credential>(_path);
        _fido = new Fido2(new Fido2Configuration
        {
            // The relying party id ignores the port, so the passkey survives a port change.
            ServerDomain = new Uri(origin).Host,
            ServerName = "aorg",
            Origins = new HashSet<string>(StringComparer.Ordinal) { origin }
        });
    }

    public static string PathIn(string ownerDirectory) => Path.Combine(ownerDirectory, "passkey.json");

    public Credential? Current => Volatile.Read(ref _credential);

    public CredentialCreateOptions BeginEnrollment(string ownerName)
    {
        if (Current is not null) throw new InvalidOperationException("A passkey is already set up.");
        var options = _fido.RequestNewCredential(new RequestNewCredentialParams
        {
            User = new Fido2User { Id = Guid.NewGuid().ToByteArray(), Name = ownerName, DisplayName = ownerName },
            AuthenticatorSelection = new AuthenticatorSelection
            {
                ResidentKey = ResidentKeyRequirement.Preferred,
                UserVerification = UserVerificationRequirement.Required
            },
            AttestationPreference = AttestationConveyancePreference.None
        });
        _enrollment = new(options, DateTimeOffset.UtcNow + CeremonyLifetime);
        return options;
    }

    public async Task CompleteEnrollmentAsync(AuthenticatorAttestationRawResponse response, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Current is not null) throw new InvalidOperationException("A passkey is already set up.");
            var pending = Interlocked.Exchange(ref _enrollment, null);
            if (pending is null || pending.ExpiresAt < DateTimeOffset.UtcNow)
                throw new InvalidOperationException("This setup request expired. Start again.");
            var created = await _fido.MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = response,
                OriginalOptions = pending.Options,
                IsCredentialIdUniqueToUserCallback = (_, _) => Task.FromResult(true)
            }, ct).ConfigureAwait(false);
            Save(new Credential(Convert.ToBase64String(created.Id), Convert.ToBase64String(created.PublicKey), created.SignCount,
                pending.Options.User.Name, DateTimeOffset.UtcNow));
        }
        finally { _gate.Release(); }
    }

    /// <summary>Asks for a signature over <paramref name="challenge"/>, a digest of exactly what the owner is agreeing to.</summary>
    public AssertionOptions BeginAssertion(string ceremonyId, byte[] challenge)
    {
        var credential = Current ?? throw new InvalidOperationException("No passkey is set up yet.");
        foreach (var (id, stale) in _assertions)
            if (stale.ExpiresAt < DateTimeOffset.UtcNow) _assertions.TryRemove(id, out _);
        var options = _fido.GetAssertionOptions(new GetAssertionOptionsParams
        {
            AllowedCredentials = [new PublicKeyCredentialDescriptor(Convert.FromBase64String(credential.Id))],
            UserVerification = UserVerificationRequirement.Required
        });
        options.Challenge = challenge;
        _assertions[ceremonyId] = new(options, DateTimeOffset.UtcNow + CeremonyLifetime);
        return options;
    }

    public async Task VerifyAssertionAsync(string ceremonyId, AuthenticatorAssertionRawResponse response, CancellationToken ct)
    {
        // Removed before verification: one ceremony gets one attempt.
        if (!_assertions.TryRemove(ceremonyId, out var pending) || pending.ExpiresAt < DateTimeOffset.UtcNow)
            throw new InvalidOperationException("This approval request expired or was already used.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var credential = Current ?? throw new InvalidOperationException("No passkey is set up yet.");
            var result = await _fido.MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = response,
                OriginalOptions = pending.Options,
                StoredPublicKey = Convert.FromBase64String(credential.PublicKey),
                StoredSignatureCounter = credential.SignCount,
                IsUserHandleOwnerOfCredentialIdCallback = (_, _) => Task.FromResult(true)
            }, ct).ConfigureAwait(false);
            Save(credential with { SignCount = result.SignCount });
        }
        finally { _gate.Release(); }
    }

    private void Save(Credential credential)
    {
        DesktopFiles.WritePrivateJson(_path, credential);
        Volatile.Write(ref _credential, credential);
    }
}
