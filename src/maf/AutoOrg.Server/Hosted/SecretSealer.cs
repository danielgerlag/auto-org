using System.Security.Cryptography;
using System.Text;

namespace AutoOrg.Server;

/// <summary>
/// Encrypts values for the database with AES-GCM. Each is tied to what it is for, so a stored value that is moved to another
/// person or another name doesn't open. The first key encrypts; the others only open what was stored before.
/// </summary>
internal sealed class SecretSealer : IHostSealer
{
    private const int KeyBytes = 32, NonceBytes = 12, TagBytes = 16;
    private readonly List<(string Id, byte[] Key)> _keys = [];

    public SecretSealer(IReadOnlyList<string> base64Keys)
    {
        foreach (var text in base64Keys)
        {
            var key = new byte[KeyBytes];
            if (!Convert.TryFromBase64String(text, key, out var length) || length != KeyBytes)
                throw new ArgumentException($"{HostedOptions.SecretKeysVariable} must hold 32-byte keys in base64. Make one with `openssl rand -base64 32`.");
            _keys.Add((Convert.ToHexStringLower(SHA256.HashData(key))[..8], key));
        }
        if (_keys.Count == 0) throw new ArgumentException($"{HostedOptions.SecretKeysVariable} holds no key.");
        if (_keys.Select(k => k.Id).Distinct().Count() != _keys.Count) throw new ArgumentException($"{HostedOptions.SecretKeysVariable} holds the same key twice.");
    }

    public string Seal(string value, string purpose)
    {
        var (id, key) = _keys[0];
        var plain = Encoding.UTF8.GetBytes(value);
        var box = new byte[NonceBytes + TagBytes + plain.Length];
        var nonce = box.AsSpan(0, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(nonce, plain, box.AsSpan(NonceBytes + TagBytes), box.AsSpan(NonceBytes, TagBytes), Encoding.UTF8.GetBytes(purpose));
        return $"{id}.{Convert.ToBase64String(box)}";
    }

    public string Open(string sealedValue, string purpose)
    {
        var dot = sealedValue.IndexOf('.');
        var (_, key) = _keys.FirstOrDefault(k => dot > 0 && k.Id == sealedValue[..dot]);
        if (key is null) throw new InvalidOperationException($"A stored secret was encrypted with a key that isn't in {HostedOptions.SecretKeysVariable} any more.");
        var box = Convert.FromBase64String(sealedValue[(dot + 1)..]);
        var plain = new byte[box.Length - NonceBytes - TagBytes];
        using var aes = new AesGcm(key, TagBytes);
        aes.Decrypt(box.AsSpan(0, NonceBytes), box.AsSpan(NonceBytes + TagBytes), box.AsSpan(NonceBytes, TagBytes), plain, Encoding.UTF8.GetBytes(purpose));
        return Encoding.UTF8.GetString(plain);
    }

    public bool IsCurrent(string sealedValue) => sealedValue.StartsWith(_keys[0].Id + ".", StringComparison.Ordinal);
}

/// <summary>One person's secrets, encrypted in the shared store.</summary>
internal sealed class SealedSecretStore(IHostStore store, SecretSealer sealer, string owner) : ISecretStore
{
    private const string Folder = "secret-values/";
    private sealed record Sealed(string Value);

    public string Description => "this server's database, encrypted with its operator's key";
    public string? Warning => null;

    private string Purpose(string name) => $"{owner}\n{name}";

    public string? Get(string name) => store.Read<Sealed>(Folder + name) is { } found ? sealer.Open(found.Value, Purpose(name)) : null;

    public void Set(string name, string value) => store.Update<Sealed>(Folder + name, _ => new(sealer.Seal(value, Purpose(name))));

    public void Delete(string name) => store.Delete(Folder + name);

    /// <summary>Encrypts everything with the newest key, so an old one can be taken out of use.</summary>
    public int Renew()
    {
        var renewed = 0;
        foreach (var document in store.List(Folder))
        {
            var name = document.Name[Folder.Length..];
            if (store.Update<Sealed>(document.Name, current => current is null || sealer.IsCurrent(current.Value) ? null
                    : new(sealer.Seal(sealer.Open(current.Value, Purpose(name)), Purpose(name)))) is not null) renewed++;
        }
        return renewed;
    }
}
