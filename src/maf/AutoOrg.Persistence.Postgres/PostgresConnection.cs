using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using AutoOrg.Runtime;
using Npgsql;

namespace AutoOrg.Persistence.Postgres;

/// <summary>
/// Raised when the process-local PostgreSQL pool budget is saturated (too many queued opens or
/// advisory-lock slots exhausted), so HTTP callers can shed early with 503 + Retry-After instead
/// of piling up behind a 15-second pool timeout.
/// </summary>
public sealed class PostgresPoolSaturatedException(string message, int retryAfterSeconds = 1) : Exception(message), ITemporaryFailure
{
    public int RetryAfterSeconds { get; } = Math.Max(1, retryAfterSeconds);
}

/// <summary>
/// PostgreSQL connection settings assembled with <see cref="NpgsqlConnectionStringBuilder"/>
/// so passwords that contain ';', '=', or quotes are not spliced into a raw connection string.
/// A <see cref="PasswordFile"/> is re-read for new physical connections (RDS secret rotation).
/// </summary>
public sealed class PostgresConnectionSettings
{
    /// <summary>
    /// Default per-process pool cap when neither <c>connection_string</c> nor <c>max_pool_size</c>
    /// specifies one. Sized so a single task (and a 2x rolling deploy) stays below RDS
    /// <c>db.t4g.micro</c>'s ~80-90 usable connections instead of Npgsql's default of 100.
    /// </summary>
    public const int DefaultMaxPoolSize = 24;
    public const int DefaultPoolTimeoutSeconds = 5;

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
    public int? MaxPoolSize { get; init; }
    public int? PoolTimeoutSeconds { get; init; }
    public int? MaxPoolWaiters { get; init; }

    public int EffectiveMaxPoolSize => new NpgsqlConnectionStringBuilder(ToConnectionString()).MaxPoolSize;
    public int EffectivePoolTimeoutSeconds => new NpgsqlConnectionStringBuilder(ToConnectionString()).Timeout;
    public int EffectiveMaxPoolWaiters => MaxPoolWaiters ?? Math.Max(16, EffectiveMaxPoolSize * 2);

    public static PostgresConnectionSettings Resolve(
        IReadOnlyDictionary<string, string>? options,
        string context,
        Func<string, string?>? getenv = null)
    {
        getenv ??= Environment.GetEnvironmentVariable;
        string? Opt(params string[] keys) => OptRaw(options, keys, trim: true);
        string? PasswordOpt(params string[] keys) => OptRaw(options, keys, trim: false);

        var connectionString = Opt("connection_string");
        var normalizedConnStr = string.IsNullOrWhiteSpace(connectionString)
            ? null
            : PostgresPersistence.NormalizeConnectionString(connectionString);
        var host = Opt("host") ?? (normalizedConnStr is null ? Env(getenv, "AORG_PG_HOST", "PG_HOST") : null);
        var portText = Opt("port") ?? (normalizedConnStr is null ? Env(getenv, "AORG_PG_PORT", "PG_PORT") : null);
        var database = Opt("database", "db") ?? (normalizedConnStr is null ? Env(getenv, "AORG_PG_DATABASE", "PG_DATABASE") : null);
        var username = Opt("username", "user") ?? (normalizedConnStr is null ? Env(getenv, "AORG_PG_USER", "PG_USER") : null);
        var password = PasswordOpt("password") ?? (normalizedConnStr is null ? EnvRaw(getenv, "AORG_PG_PASSWORD", "PG_PASSWORD") : null);
        var passwordFile = Opt("password_file") ?? Env(getenv, "AORG_PG_PASSWORD_FILE", "PG_PASSWORD_FILE");
        var sslMode = Opt("ssl_mode") ?? (normalizedConnStr is null ? Env(getenv, "AORG_PG_SSL_MODE", "PG_SSL_MODE") : null);
        var trustText = Opt("trust_server_certificate") ?? (normalizedConnStr is null ? Env(getenv, "AORG_PG_TRUST_SERVER_CERTIFICATE", "PG_TRUST_SERVER_CERTIFICATE") : null);
        var refreshText = Opt("password_refresh_sec") ?? Env(getenv, "AORG_PG_PASSWORD_REFRESH_SEC", "PG_PASSWORD_REFRESH_SEC");

        var connStrHasMaxPool = HasConnectionStringKey(normalizedConnStr, "Max Pool Size", "Maximum Pool Size", "MaxPoolSize");
        var connStrHasTimeout = HasConnectionStringKey(normalizedConnStr, "Timeout", "Connection Timeout");
        var maxPoolText = Opt("max_pool_size") ?? (!connStrHasMaxPool ? Env(getenv, "AORG_PG_MAX_POOL_SIZE", "PG_MAX_POOL_SIZE") : null);
        var poolTimeoutText = Opt("pool_timeout_sec") ?? (!connStrHasTimeout ? Env(getenv, "AORG_PG_POOL_TIMEOUT_SEC", "PG_POOL_TIMEOUT_SEC") : null);
        var maxWaitersText = Opt("max_pool_waiters") ?? Env(getenv, "AORG_PG_MAX_POOL_WAITERS", "PG_MAX_POOL_WAITERS");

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

        int? maxPoolSize = null;
        if (!string.IsNullOrWhiteSpace(maxPoolText))
        {
            if (!int.TryParse(maxPoolText, out var parsedPool) || parsedPool < 1)
                throw new InvalidOperationException($"Invalid max_pool_size '{maxPoolText}' for {context}. Expected an integer >= 1.");
            maxPoolSize = parsedPool;
        }

        int? poolTimeoutSec = null;
        if (!string.IsNullOrWhiteSpace(poolTimeoutText))
        {
            if (!int.TryParse(poolTimeoutText, out var parsedTimeout) || parsedTimeout < 1)
                throw new InvalidOperationException($"Invalid pool_timeout_sec '{poolTimeoutText}' for {context}. Expected an integer >= 1.");
            poolTimeoutSec = parsedTimeout;
        }

        int? maxPoolWaiters = null;
        if (!string.IsNullOrWhiteSpace(maxWaitersText))
        {
            if (!int.TryParse(maxWaitersText, out var parsedWaiters) || parsedWaiters < 0)
                throw new InvalidOperationException($"Invalid max_pool_waiters '{maxWaitersText}' for {context}. Expected an integer >= 0.");
            maxPoolWaiters = parsedWaiters;
        }

        if (!string.IsNullOrWhiteSpace(sslMode) && !Enum.TryParse<SslMode>(sslMode, ignoreCase: true, out _))
            throw new InvalidOperationException($"Invalid ssl_mode '{sslMode}' for {context}.");

        var settings = new PostgresConnectionSettings
        {
            ConnectionString = normalizedConnStr,
            Host = host,
            Port = port,
            Database = database,
            Username = username,
            Password = password,
            PasswordFile = string.IsNullOrWhiteSpace(passwordFile) ? null : passwordFile,
            PasswordRefresh = refresh,
            SslMode = sslMode,
            TrustServerCertificate = trust,
            MaxPoolSize = maxPoolSize,
            PoolTimeoutSeconds = poolTimeoutSec,
            MaxPoolWaiters = maxPoolWaiters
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

        if (MaxPoolSize is { } maxPool)
            builder.MaxPoolSize = maxPool;
        else if (!HasConnectionStringKey(ConnectionString, "Max Pool Size", "Maximum Pool Size", "MaxPoolSize"))
            builder.MaxPoolSize = DefaultMaxPoolSize;

        if (PoolTimeoutSeconds is { } poolTimeout)
            builder.Timeout = poolTimeout;
        else if (!HasConnectionStringKey(ConnectionString, "Timeout", "Connection Timeout"))
            builder.Timeout = DefaultPoolTimeoutSeconds;

        return builder.ConnectionString;
    }

    public string CacheKey => ToConnectionString() + "\n" + (PasswordFile ?? "") + "\n" + (int)PasswordRefresh.TotalSeconds + "\n" + EffectiveMaxPoolWaiters;

    private static bool HasConnectionStringKey(string? connectionString, params string[] keys)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) return false;
        var parsed = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = connectionString };
        foreach (var key in keys)
            if (parsed.ContainsKey(key)) return true;
        return false;
    }

    public static string ReadPasswordFile(string path)
    {
        if (!File.Exists(path))
            throw new InvalidOperationException($"PostgreSQL password file '{path}' does not exist.");
        var text = StripTrailingLineEnding(File.ReadAllText(path));
        if (text.Length == 0)
            throw new InvalidOperationException($"PostgreSQL password file '{path}' is empty.");
        if (TryReadJsonPassword(text, out var jsonPassword))
            return jsonPassword;
        return text;
    }

    private static string? OptRaw(IReadOnlyDictionary<string, string>? options, string[] keys, bool trim)
    {
        if (options is null) return null;
        foreach (var key in keys)
        {
            if (!options.TryGetValue(key, out var value) || value is null) continue;
            if (trim) value = value.Trim();
            if (value.Length > 0) return value;
        }
        return null;
    }

    private static string? Env(Func<string, string?> getenv, params string[] names)
        => EnvRaw(getenv, names, trim: true);

    private static string? EnvRaw(Func<string, string?> getenv, params string[] names)
        => EnvRaw(getenv, names, trim: false);

    private static string? EnvRaw(Func<string, string?> getenv, string[] names, bool trim)
    {
        foreach (var name in names)
        {
            var value = getenv(name);
            if (value is null) continue;
            if (trim) value = value.Trim();
            if (value.Length > 0) return value;
        }
        return null;
    }

    private static string StripTrailingLineEnding(string text)
    {
        if (text.EndsWith("\r\n", StringComparison.Ordinal)) return text[..^2];
        if (text.EndsWith('\n') || text.EndsWith('\r')) return text[..^1];
        return text;
    }

    private static bool TryReadJsonPassword(string text, out string password)
    {
        password = "";
        if (!text.TrimStart().StartsWith('{')) return false;
        try
        {
            using var doc = JsonDocument.Parse(text.TrimStart());
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("password", out var property)
                && property.ValueKind == JsonValueKind.String
                && property.GetString() is { Length: > 0 } value)
            {
                password = value;
                return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }
        return false;
    }
}

/// <summary>
/// Bounded connection-pool gate: sheds early with <see cref="PostgresPoolSaturatedException"/> when too many
/// callers are concurrently queued to open a connection, and caps long-held advisory-lock connections after
/// reserving slots for long-lived LISTEN sessions so short-lived queries, saves, and ingress admits always retain headroom.
/// </summary>
public sealed class PostgresPoolBudget
{
    /// <summary>Slots reserved for long-lived LISTEN sessions (inbox + reminders) before sizing lock concurrency.</summary>
    public const int ReservedListenerSlots = 2;

    private readonly SemaphoreSlim _lockSlots;
    private int _pendingOpens;

    public int MaxPoolSize { get; }
    public TimeSpan PoolTimeout { get; }
    public int MaxPoolWaiters { get; }
    public int MaxConcurrentLocks { get; }
    public int PendingOpens => Volatile.Read(ref _pendingOpens);
    public int AvailableLockSlots => _lockSlots.CurrentCount;

    public PostgresPoolBudget(int maxPoolSize, TimeSpan poolTimeout, int maxPoolWaiters)
    {
        if (maxPoolSize < 1) throw new ArgumentOutOfRangeException(nameof(maxPoolSize));
        if (maxPoolWaiters < 0) throw new ArgumentOutOfRangeException(nameof(maxPoolWaiters));
        MaxPoolSize = maxPoolSize;
        PoolTimeout = poolTimeout;
        MaxPoolWaiters = maxPoolWaiters;
        MaxConcurrentLocks = Math.Max(1, (maxPoolSize - ReservedListenerSlots) / 2);
        _lockSlots = new SemaphoreSlim(MaxConcurrentLocks, MaxConcurrentLocks);
    }

    public OpenSlot AcquireOpenSlot()
    {
        var count = Interlocked.Increment(ref _pendingOpens);
        if (MaxPoolWaiters > 0 && count > MaxPoolWaiters)
        {
            Interlocked.Decrement(ref _pendingOpens);
            throw new PostgresPoolSaturatedException(
                $"PostgreSQL connection pool is saturated (max_pool_size={MaxPoolSize}, max_pool_waiters={MaxPoolWaiters}).",
                retryAfterSeconds: 1);
        }
        return new OpenSlot(this);
    }

    public async ValueTask<LockSlot> AcquireLockSlotAsync(CancellationToken ct = default)
    {
        if (!await _lockSlots.WaitAsync(PoolTimeout, ct).ConfigureAwait(false))
        {
            throw new PostgresPoolSaturatedException(
                $"PostgreSQL advisory-lock budget is saturated (max_concurrent_locks={MaxConcurrentLocks}, max_pool_size={MaxPoolSize}).",
                retryAfterSeconds: 1);
        }
        return new LockSlot(this);
    }

    public struct OpenSlot : IDisposable
    {
        private PostgresPoolBudget? _owner;
        internal OpenSlot(PostgresPoolBudget owner) => _owner = owner;
        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is not null) Interlocked.Decrement(ref owner._pendingOpens);
        }
    }

    public sealed class LockSlot : IDisposable
    {
        private PostgresPoolBudget? _owner;
        internal LockSlot(PostgresPoolBudget owner) => _owner = owner;
        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?._lockSlots.Release();
        }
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
    private readonly bool _multiplexing;

    public PostgresPoolBudget Budget { get; }
    public int MaxPoolSize => Budget.MaxPoolSize;
    public TimeSpan PoolTimeout => Budget.PoolTimeout;
    public int MaxPoolWaiters => Budget.MaxPoolWaiters;

    private PostgresConnectionSource(NpgsqlDataSource dataSource, PostgresPoolBudget budget, bool multiplexing)
    {
        _dataSource = dataSource;
        _multiplexing = multiplexing;
        Budget = budget;
    }

    public static PostgresConnectionSource ForBinding(IReadOnlyDictionary<string, string>? options, string context)
        => Shared(PostgresConnectionSettings.Resolve(options, context));

    public static PostgresConnectionSource ForConnectionString(string connectionString)
        => Shared(PostgresConnectionSettings.FromConnectionString(connectionString));

    public NpgsqlConnection CreateConnection() => _dataSource.CreateConnection();

    internal static void RecordDuration(Histogram<double> metric, long start, string? kind = null)
    {
        // MeterListener callbacks run synchronously, including during connection and lock handoff.
        try
        {
            double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
            if (kind is null) metric.Record(seconds);
            else metric.Record(seconds, new KeyValuePair<string, object?>("lock.kind", kind));
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("PostgreSQL metric {0} failed: {1}", metric.Name, ex.Message);
        }
    }

    public async ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct = default)
    {
        using var slot = Budget.AcquireOpenSlot();
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            return await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            RecordDuration(OrgTelemetry.DbPoolWait, t0);
        }
    }

    public NpgsqlConnection OpenConnection()
    {
        using var slot = Budget.AcquireOpenSlot();
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            return _dataSource.OpenConnection();
        }
        finally
        {
            RecordDuration(OrgTelemetry.DbPoolWait, t0);
        }
    }

    /// <summary>
    /// Opens a connection reserved for a session-scoped advisory lock, bounded by
    /// <see cref="PostgresPoolBudget.MaxConcurrentLocks"/> so locked actor/thread turns never exhaust the pool.
    /// </summary>
    public async ValueTask<(NpgsqlConnection Connection, PostgresPoolBudget.LockSlot Slot)> OpenLockConnectionAsync(CancellationToken ct = default)
    {
        if (_multiplexing)
            throw new InvalidOperationException("PostgreSQL advisory locks require a pinned session. Disable Multiplexing.");
        var lockSlot = await Budget.AcquireLockSlotAsync(ct).ConfigureAwait(false);
        try
        {
            var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            return (conn, lockSlot);
        }
        catch
        {
            lockSlot.Dispose();
            throw;
        }
    }

    private static PostgresConnectionSource Shared(PostgresConnectionSettings settings)
        => Cache.GetOrAdd(settings.CacheKey, _ => Create(settings));

    private static PostgresConnectionSource Create(PostgresConnectionSettings settings)
    {
        var connStr = settings.ToConnectionString();
        var parsed = new NpgsqlConnectionStringBuilder(connStr);
        var builder = new NpgsqlDataSourceBuilder(connStr);
        if (settings.PasswordFile is { } file)
        {
            var path = file;
            builder.UsePeriodicPasswordProvider(
                (_, _) => new ValueTask<string>(PostgresConnectionSettings.ReadPasswordFile(path)),
                settings.PasswordRefresh,
                TimeSpan.FromSeconds(Math.Min(5, Math.Max(1, settings.PasswordRefresh.TotalSeconds))));
        }
        var budget = new PostgresPoolBudget(
            parsed.MaxPoolSize,
            TimeSpan.FromSeconds(Math.Max(1, parsed.Timeout)),
            settings.EffectiveMaxPoolWaiters);
        return new PostgresConnectionSource(builder.Build(), budget, parsed.Multiplexing);
    }
}
