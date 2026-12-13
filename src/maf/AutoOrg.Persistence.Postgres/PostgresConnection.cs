using System.Collections.Concurrent;
using System.Text.Json;
using Npgsql;

namespace AutoOrg.Persistence.Postgres;

/// <summary>
/// PostgreSQL connection settings assembled with <see cref="NpgsqlConnectionStringBuilder"/>
/// so passwords that contain ';', '=', or quotes are not spliced into a raw connection string.
/// A <see cref="PasswordFile"/> is re-read for new physical connections (RDS secret rotation).
/// </summary>
public sealed class PostgresConnectionSettings
{
    public string? ConnectionString { get; init; }
    public string? Host { get; init; }
    public int? Port { get; init; }
    public string? Database { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? PasswordFile { get; init; }
    public TimeSpan PasswordRefresh { get; init; } = TimeSpan.FromSeconds(60);
    public string? SslMode { get; init; }
    public bool? TrustServerCertificate { get; init; }

    public static PostgresConnectionSettings Resolve(
        IReadOnlyDictionary<string, string>? options,
        string context,
        Func<string, string?>? getenv = null)
    {
        getenv ??= Environment.GetEnvironmentVariable;
        string? Opt(params string[] keys)
        {
            if (options is null) return null;
            foreach (var key in keys)
                if (options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            return null;
        }

        var connectionString = Opt("connection_string");
        var host = Opt("host") ?? (connectionString is null ? Env(getenv, "AORG_PG_HOST", "PG_HOST") : null);
        var portText = Opt("port") ?? (connectionString is null ? Env(getenv, "AORG_PG_PORT", "PG_PORT") : null);
        var database = Opt("database", "db") ?? (connectionString is null ? Env(getenv, "AORG_PG_DATABASE", "PG_DATABASE") : null);
        var username = Opt("username", "user") ?? (connectionString is null ? Env(getenv, "AORG_PG_USER", "PG_USER") : null);
        var password = Opt("password") ?? (connectionString is null ? Env(getenv, "AORG_PG_PASSWORD", "PG_PASSWORD") : null);
        var passwordFile = Opt("password_file") ?? Env(getenv, "AORG_PG_PASSWORD_FILE", "PG_PASSWORD_FILE");
        var sslMode = Opt("ssl_mode") ?? (connectionString is null ? Env(getenv, "AORG_PG_SSL_MODE", "PG_SSL_MODE") : null);
        var trustText = Opt("trust_server_certificate") ?? (connectionString is null ? Env(getenv, "AORG_PG_TRUST_SERVER_CERTIFICATE", "PG_TRUST_SERVER_CERTIFICATE") : null);
        var refreshText = Opt("password_refresh_sec") ?? Env(getenv, "AORG_PG_PASSWORD_REFRESH_SEC", "PG_PASSWORD_REFRESH_SEC");

        int? port = null;
        if (!string.IsNullOrWhiteSpace(portText))
        {
            if (!int.TryParse(portText, out var parsed) || parsed < 1 || parsed > 65535)
                throw new InvalidOperationException($"Invalid PostgreSQL port '{portText}' for {context}.");
            port = parsed;
        }

        bool? trust = null;
        if (!string.IsNullOrWhiteSpace(trustText))
        {
            if (!bool.TryParse(trustText, out var parsedTrust))
                throw new InvalidOperationException($"Invalid trust_server_certificate '{trustText}' for {context}. Expected true or false.");
            trust = parsedTrust;
        }

        var refresh = TimeSpan.FromSeconds(60);
        if (!string.IsNullOrWhiteSpace(refreshText))
        {
            if (!int.TryParse(refreshText, out var seconds) || seconds < 1)
                throw new InvalidOperationException($"Invalid password_refresh_sec '{refreshText}' for {context}. Expected an integer >= 1.");
            refresh = TimeSpan.FromSeconds(seconds);
        }

        if (!string.IsNullOrWhiteSpace(sslMode) && !Enum.TryParse<SslMode>(sslMode, ignoreCase: true, out _))
            throw new InvalidOperationException($"Invalid ssl_mode '{sslMode}' for {context}.");

        var settings = new PostgresConnectionSettings
        {
            ConnectionString = string.IsNullOrWhiteSpace(connectionString) ? null : PostgresPersistence.NormalizeConnectionString(connectionString),
            Host = host,
            Port = port,
            Database = database,
            Username = username,
            Password = password,
            PasswordFile = string.IsNullOrWhiteSpace(passwordFile) ? null : passwordFile,
            PasswordRefresh = refresh,
            SslMode = sslMode,
            TrustServerCertificate = trust
        };

        var built = new NpgsqlConnectionStringBuilder(settings.ToConnectionString());
        if (string.IsNullOrWhiteSpace(built.Host))
            throw new InvalidOperationException(
                $"Missing PostgreSQL connection settings for {context}. Set connection_string, or host/port/database/username/password (binding keys or AORG_PG_HOST, AORG_PG_PORT, AORG_PG_DATABASE, AORG_PG_USER, AORG_PG_PASSWORD).");
        return settings;
    }

    public static PostgresConnectionSettings FromConnectionString(string connectionString, Func<string, string?>? getenv = null)
        => Resolve(new Dictionary<string, string>(StringComparer.Ordinal) { ["connection_string"] = connectionString }, "connection_string", getenv);

    public string ToConnectionString()
    {
        var builder = new NpgsqlConnectionStringBuilder(ConnectionString ?? "");
        if (!string.IsNullOrWhiteSpace(Host)) builder.Host = Host;
        if (Port is { } port) builder.Port = port;
        if (!string.IsNullOrWhiteSpace(Database)) builder.Database = Database;
        if (!string.IsNullOrWhiteSpace(Username)) builder.Username = Username;
        if (PasswordFile is null)
        {
            if (Password is not null) builder.Password = Password;
        }
        else
        {
            builder.Password = null;
        }
        if (!string.IsNullOrWhiteSpace(SslMode))
            builder.SslMode = Enum.Parse<SslMode>(SslMode, ignoreCase: true);
        else if (TrustServerCertificate is true)
            builder.SslMode = Npgsql.SslMode.Require;
        else if (TrustServerCertificate is false)
            builder.SslMode = Npgsql.SslMode.VerifyFull;
        return builder.ConnectionString;
    }

    public string CacheKey => ToConnectionString() + "\n" + (PasswordFile ?? "") + "\n" + (int)PasswordRefresh.TotalSeconds;

    public static string ReadPasswordFile(string path)
    {
        if (!File.Exists(path))
            throw new InvalidOperationException($"PostgreSQL password file '{path}' does not exist.");
        var text = File.ReadAllText(path).Trim();
        if (text.Length == 0)
            throw new InvalidOperationException($"PostgreSQL password file '{path}' is empty.");
        if (text.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("password", out var password) && password.ValueKind == JsonValueKind.String)
                {
                    var value = password.GetString();
                    if (!string.IsNullOrEmpty(value)) return value;
                }
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"PostgreSQL password file '{path}' is not valid JSON.", ex);
            }
            throw new InvalidOperationException($"PostgreSQL password file '{path}' is JSON but has no string 'password' property.");
        }
        return text;
    }

    private static string? Env(Func<string, string?> getenv, params string[] names)
    {
        foreach (var name in names)
        {
            var value = getenv(name);
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return null;
    }
}

/// <summary>
/// One pooled <see cref="NpgsqlDataSource"/> per distinct settings. When a password file is configured,
/// Npgsql's periodic password provider re-reads it so new physical connections pick up a rotated secret
/// without restarting the process. Already-open sessions (including LISTEN) keep their login until they drop.
/// </summary>
public sealed class PostgresConnectionSource
{
    private static readonly ConcurrentDictionary<string, PostgresConnectionSource> Cache = new(StringComparer.Ordinal);
    private readonly NpgsqlDataSource _dataSource;

    private PostgresConnectionSource(NpgsqlDataSource dataSource) => _dataSource = dataSource;

    public static PostgresConnectionSource ForBinding(IReadOnlyDictionary<string, string>? options, string context)
        => Shared(PostgresConnectionSettings.Resolve(options, context));

    public static PostgresConnectionSource ForConnectionString(string connectionString)
        => Shared(PostgresConnectionSettings.FromConnectionString(connectionString));

    public NpgsqlConnection CreateConnection() => _dataSource.CreateConnection();

    private static PostgresConnectionSource Shared(PostgresConnectionSettings settings)
        => Cache.GetOrAdd(settings.CacheKey, _ => Create(settings));

    private static PostgresConnectionSource Create(PostgresConnectionSettings settings)
    {
        var builder = new NpgsqlDataSourceBuilder(settings.ToConnectionString());
        if (settings.PasswordFile is { } file)
        {
            var path = file;
            builder.UsePeriodicPasswordProvider(
                (_, _) => new ValueTask<string>(PostgresConnectionSettings.ReadPasswordFile(path)),
                settings.PasswordRefresh,
                TimeSpan.FromSeconds(Math.Min(5, Math.Max(1, settings.PasswordRefresh.TotalSeconds))));
        }
        return new PostgresConnectionSource(builder.Build());
    }
}
