using System.Text.RegularExpressions;

namespace AutoOrg.Server;

/// <summary>
/// Named secrets. Names and dates are listed; values only go to the code that uses them, and every value that passes through
/// is registered with the <see cref="SecretRedactor"/>. The host's own credentials have a dot in their name, which a
/// `${secret:name}` reference can't contain, so an organization's bindings can never ask for them.
/// </summary>
internal sealed partial class SecretVault
{
    public const int MinLength = 8;
    private const int MaxLength = 32 * 1024;
    private const int MaxSecrets = 500;

    public sealed record Entry(string Name, DateTimeOffset UpdatedAt);

    private const string Index = "secrets";

    private readonly Lock _gate = new();
    private readonly ISecretStore _store;
    private readonly IHostStore _host;
    private readonly SecretRedactor _redactor;
    private readonly Dictionary<string, (DateTimeOffset UpdatedAt, string Value)> _values = new(StringComparer.Ordinal);

    public SecretVault(ISecretStore store, IHostStore host, SecretRedactor redactor) => (_store, _host, _redactor) = (store, host, redactor);

    public ISecretStore Store => _store;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z")]
    private static partial Regex OwnerName();

    public static void Validate(string name, string? value)
    {
        if (!OwnerName().IsMatch(name)) throw new ArgumentException("A secret's name is 1 to 64 letters, digits, - or _.");
        if (value is null) return;
        // Shorter values would also be blanked out of ordinary text.
        if (value.Length < MinLength) throw new ArgumentException($"A secret needs at least {MinLength} characters.");
        if (value.Length > MaxLength) throw new ArgumentException("That secret is too long.");
        if (value.Any(c => c is '\0')) throw new ArgumentException("That secret contains a character that can't be stored.");
    }

    private List<Entry> Entries() => _host.Read<List<Entry>>(Index) ?? [];

    /// <summary>The secrets the owner stored by name.</summary>
    public IReadOnlyList<Entry> List() => Entries().Where(e => !e.Name.Contains('.')).OrderBy(e => e.Name, StringComparer.Ordinal).ToList();

    public DateTimeOffset? UpdatedAt(string name) => Entries().FirstOrDefault(e => e.Name == name)?.UpdatedAt;

    /// <summary>When each of these was stored, read together.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset> UpdatedAt(IReadOnlyCollection<string> names)
        => names.Count == 0 ? new Dictionary<string, DateTimeOffset>() : Entries().Where(e => names.Contains(e.Name)).ToDictionary(e => e.Name, e => e.UpdatedAt, StringComparer.Ordinal);

    public string? Find(string name)
    {
        // Another process may have replaced it, so a value is remembered only for as long as its date stays the same.
        if (UpdatedAt(name) is not { } updatedAt) return null;
        lock (_gate)
        {
            if ((_values.TryGetValue(name, out var known) && known.UpdatedAt == updatedAt ? known.Value : _store.Get(name)) is not { } value) return null;
            _redactor.Add(value, name);
            _values[name] = (updatedAt, value);
            return value;
        }
    }

    public void Set(string name, string value)
    {
        lock (_gate)
        {
            var known = Entries();
            if (known.All(e => e.Name != name) && known.Count >= MaxSecrets) throw new InvalidOperationException("Too many secrets are stored. Remove one first.");
            _redactor.Add(value, name);
            _store.Set(name, value);
            // Always later than before: the time is how others notice that a value changed.
            var (now, before) = (DateTimeOffset.UtcNow, known.FirstOrDefault(e => e.Name == name)?.UpdatedAt ?? default);
            var entry = new Entry(name, now > before ? now : before.AddTicks(1));
            _values[name] = (entry.UpdatedAt, value);
            _host.Update<List<Entry>>(Index, all => [.. (all ?? []).Where(e => e.Name != name), entry]);
        }
    }

    /// <summary>Forgets everything, including the host's own credentials.</summary>
    public void RemoveAll()
    {
        foreach (var entry in Entries()) Remove(entry.Name);
    }

    public bool Remove(string name)
    {
        lock (_gate)
        {
            if (Entries().All(e => e.Name != name)) return false;
            _store.Delete(name);
            _values.Remove(name);
            _host.Update<List<Entry>>(Index, all => all?.Where(e => e.Name != name).ToList());
            return true;
        }
    }
}
