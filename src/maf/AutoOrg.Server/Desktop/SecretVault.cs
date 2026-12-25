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

    private readonly object _gate = new();
    private readonly ISecretStore _store;
    private readonly string _index;
    private readonly SecretRedactor _redactor;
    private readonly Dictionary<string, Entry> _entries;
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public SecretVault(ISecretStore store, string directory, SecretRedactor redactor)
    {
        _store = store;
        _index = Path.Combine(directory, "secrets.json");
        _redactor = redactor;
        _entries = (DesktopFiles.ReadJson<List<Entry>>(_index) ?? []).ToDictionary(e => e.Name, StringComparer.Ordinal);
    }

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

    /// <summary>The secrets the owner stored by name.</summary>
    public IReadOnlyList<Entry> List()
    {
        lock (_gate) return _entries.Values.Where(e => !e.Name.Contains('.')).OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
    }

    public DateTimeOffset? UpdatedAt(string name)
    {
        lock (_gate) return _entries.GetValueOrDefault(name)?.UpdatedAt;
    }

    public string? Find(string name)
    {
        lock (_gate)
        {
            if (!_entries.ContainsKey(name)) return null;
            if ((_values.TryGetValue(name, out var known) ? known : _store.Get(name)) is not { } value) return null;
            _redactor.Add(value, name);
            return _values[name] = value;
        }
    }

    public void Set(string name, string value)
    {
        lock (_gate)
        {
            if (!_entries.ContainsKey(name) && _entries.Count >= MaxSecrets) throw new InvalidOperationException("Too many secrets are stored. Remove one first.");
            _redactor.Add(value, name);
            _store.Set(name, value);
            _values[name] = value;
            _entries[name] = new Entry(name, DateTimeOffset.UtcNow);
            DesktopFiles.WritePrivateJson(_index, _entries.Values.ToList());
        }
    }

    /// <summary>Forgets everything, including the host's own credentials.</summary>
    public void RemoveAll()
    {
        lock (_gate)
            foreach (var name in _entries.Keys.ToList()) Remove(name);
    }

    public bool Remove(string name)
    {
        lock (_gate)
        {
            if (!_entries.ContainsKey(name)) return false;
            _store.Delete(name);
            _values.Remove(name);
            _entries.Remove(name);
            DesktopFiles.WritePrivateJson(_index, _entries.Values.ToList());
            return true;
        }
    }
}
