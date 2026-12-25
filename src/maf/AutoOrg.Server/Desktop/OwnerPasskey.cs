using Fido2NetLib;
using Fido2NetLib.Objects;

namespace AutoOrg.Server;

/// <summary>
/// The owner's passkeys. Only public keys are stored, so nothing the host keeps or the agent holds can sign an approval.
/// First enrollment is trusted on first use. Adding or replacing one afterwards needs a signature from one already there,
/// or a reset by whoever runs the host.
/// </summary>
internal sealed class OwnerPasskey
{
    /// <param name="Others">Further passkeys of the same owner, for their other devices.</param>
    /// <param name="Resetting">The passkeys are gone but the reset isn't finished, so a new one must wait.</param>
    public sealed record Credential(string Id, string PublicKey, uint SignCount, string OwnerName, DateTimeOffset EnrolledAt,
        IReadOnlyList<Credential>? Others = null, bool? Resetting = null)
    {
        public IEnumerable<Credential> All() => [this, .. Others ?? []];
    }

    public const string DocumentName = "passkey";
    public const string Add = "add", Replace = "replace";
    private const string EnrollmentId = "passkey-enrollment", ChangeId = "passkey-change";
    private const int MaxPasskeys = 10;
    private static readonly TimeSpan CeremonyLifetime = TimeSpan.FromMinutes(5);

    private readonly IHostStore _store;
    private readonly Fido2 _fido;

    public OwnerPasskey(IHostStore store, string origin)
    {
        _store = store;
        _fido = new Fido2(new Fido2Configuration
        {
            // The relying party id ignores the port, so the passkey survives a port change.
            ServerDomain = new Uri(origin).Host,
            ServerName = "aorg",
            Origins = new HashSet<string>(StringComparer.Ordinal) { origin }
        });
    }

    public Credential? Current => _store.Read<Credential>(DocumentName) is { Resetting: not true } found ? found : null;

    /// <summary>Lets the next enrollment add to or replace the existing passkeys. Call only for a signed request.</summary>
    public void AllowChange(string kind) => _store.Keep(ChangeId, kind is Add or Replace ? kind : throw new ArgumentException("Choose add or replace."), CeremonyLifetime);

    public CredentialCreateOptions BeginEnrollment(string ownerName)
    {
        var options = _fido.RequestNewCredential(new RequestNewCredentialParams
        {
            User = new Fido2User { Id = Guid.NewGuid().ToByteArray(), Name = ownerName, DisplayName = ownerName },
            ExcludeCredentials = Current?.All().Select(Describe).ToList() ?? [],
            AuthenticatorSelection = new AuthenticatorSelection
            {
                ResidentKey = ResidentKeyRequirement.Preferred,
                UserVerification = UserVerificationRequirement.Required
            },
            AttestationPreference = AttestationConveyancePreference.None
        });
        _store.Keep(EnrollmentId, options.ToJson(), CeremonyLifetime);
        return options;
    }

    /// <summary>Stores a new passkey and returns it. Without an allowed change it can only be the first.</summary>
    public async Task<Credential> CompleteEnrollmentAsync(AuthenticatorAttestationRawResponse response, CancellationToken ct)
    {
        if (_store.Take(EnrollmentId) is not { } pending) throw new InvalidOperationException("This setup request expired. Start again.");
        var options = CredentialCreateOptions.FromJson(pending);
        var created = await _fido.MakeNewCredentialAsync(new MakeNewCredentialParams
        {
            AttestationResponse = response,
            OriginalOptions = options,
            IsCredentialIdUniqueToUserCallback = (_, _) => Task.FromResult(true)
        }, ct).ConfigureAwait(false);
        var added = new Credential(Convert.ToBase64String(created.Id), Convert.ToBase64String(created.PublicKey), created.SignCount, options.User.Name, DateTimeOffset.UtcNow);
        var change = _store.Take(ChangeId);
        return _store.Update<Credential>(DocumentName, current => (current, change) switch
        {
            ({ Resetting: true }, _) => throw new InvalidOperationException("The passkey is being reset. Try again in a moment."),
            (null, _) or (_, Replace) => added,
            (_, Add) when current.All().Count() < MaxPasskeys => added with { Others = [.. current.All().Select(c => c with { Others = null })] },
            (_, Add) => throw new InvalidOperationException("There are already too many passkeys. Replace them instead."),
            _ => throw new InvalidOperationException("A passkey is already set up.")
        })!;
    }

    private static PublicKeyCredentialDescriptor Describe(Credential credential) => new(Convert.FromBase64String(credential.Id));

    /// <summary>Asks for a signature over <paramref name="challenge"/>, a digest of exactly what the owner is agreeing to.</summary>
    public AssertionOptions BeginAssertion(string ceremonyId, byte[] challenge)
    {
        var current = Current ?? throw new InvalidOperationException("No passkey is set up yet.");
        var options = _fido.GetAssertionOptions(new GetAssertionOptionsParams
        {
            AllowedCredentials = current.All().Select(Describe).ToList(),
            UserVerification = UserVerificationRequirement.Required
        });
        options.Challenge = challenge;
        _store.Keep($"assertion/{ceremonyId}", options.ToJson(), CeremonyLifetime);
        return options;
    }

    /// <summary>Returns the passkey that signed.</summary>
    public async Task<Credential> VerifyAssertionAsync(string ceremonyId, AuthenticatorAssertionRawResponse response, CancellationToken ct)
    {
        // Taken before verification: one ceremony gets one attempt.
        if (_store.Take($"assertion/{ceremonyId}") is not { } pending)
            throw new InvalidOperationException("This approval request expired or was already used.");
        var id = Convert.ToBase64String(response.RawId);
        var used = Current?.All().FirstOrDefault(c => c.Id == id) ?? throw new InvalidOperationException("That passkey isn't set up here.");
        var result = await _fido.MakeAssertionAsync(new MakeAssertionParams
        {
            AssertionResponse = response,
            OriginalOptions = AssertionOptions.FromJson(pending),
            StoredPublicKey = Convert.FromBase64String(used.PublicKey),
            StoredSignatureCounter = used.SignCount,
            IsUserHandleOwnerOfCredentialIdCallback = (_, _) => Task.FromResult(true)
        }, ct).ConfigureAwait(false);

        Credential Counted(Credential c) => c.Id == id ? c with { SignCount = Math.Max(c.SignCount, result.SignCount) } : c;
        // Also proves the passkey wasn't removed while it was being checked.
        return _store.Update<Credential>(DocumentName, current => current is { Resetting: not true } && current.All().Any(c => c.Id == id)
            ? Counted(current) with { Others = current.Others?.Select(Counted).ToList() } : null) is null
            ? throw new InvalidOperationException("That passkey isn't set up any more.") : used;
    }

    /// <summary>Removes every passkey at once. Until <see cref="FinishReset"/>, nothing can be approved and none can be added.</summary>
    public void BeginReset() => _store.Update<Credential>(DocumentName, _ => new("", "", 0, "", DateTimeOffset.UtcNow, Resetting: true));

    public void FinishReset() => _store.Delete(DocumentName);
}
