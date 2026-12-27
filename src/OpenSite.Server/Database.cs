using System.Reflection;
using Dapper;
using Npgsql;

namespace OpenSite.Server;

/// <summary>Holds the connection pool once the site is configured, and applies schema upgrades.</summary>
public sealed class Database(DataDirectory data) : IAsyncDisposable
{
    const long MigrationLock = 0x4F53495445;
    readonly object _gate = new();
    NpgsqlDataSource? _source;
    public SiteConfig? Config { get; private set; }
    public string DataRoot => data.Root;
    readonly TaskCompletionSource _upgraded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Completes once the schema matches this version. Background work waits for it.</summary>
    public Task Upgraded => _upgraded.Task;
    public void MarkUpgraded() => _upgraded.TrySetResult();

    /// <summary>True once setup has finished, including setup run by a separate command-line process.</summary>
    public bool IsConfigured
    {
        get
        {
            if (_source is not null) return true;
            lock (_gate)
            {
                if (_source is not null) return true;
                if (data.LoadConfig() is not { } c) return false;
                Config = c;
                // PostgreSQL allows 100 connections by default, for everybody. When a thousand agents call at once, they wait for each other instead of failing.
                _source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(c.Database.ConnectionString()) { MaxPoolSize = 40, Timeout = 60 });
                return true;
            }
        }
    }

    public async Task<NpgsqlConnection> Open(CancellationToken ct = default) =>
        IsConfigured ? await _source!.OpenConnectionAsync(ct) : throw new InvalidOperationException("The site is not configured.");

    static List<(string Resource, string File, int Version)> Scripts() => Assembly.GetExecutingAssembly().GetManifestResourceNames().Where(n => n.Contains(".Sql.") && n.EndsWith(".sql"))
        .Select(n => (Resource: n, File: n[(n.IndexOf(".Sql.") + 5)..])).Select(s => (s.Resource, s.File, Version: int.Parse(s.File[..3]))).OrderBy(s => s.Version).ToList();
    public static int Latest { get; } = Scripts()[^1].Version;

    /// <param name="upTo">Stops at an earlier version, for restoring a backup of it.</param>
    public static async Task Migrate(NpgsqlConnection db, int upTo = int.MaxValue)
    {
        await db.ExecuteAsync("select pg_advisory_lock(@MigrationLock)", new { MigrationLock });
        try
        {
            await db.ExecuteAsync("create table if not exists schema_version (version int primary key, name text not null, applied_at timestamptz not null default now())");
            var current = await db.ExecuteScalarAsync<int>("select coalesce(max(version), 0) from schema_version");
            var asm = Assembly.GetExecutingAssembly();
            var scripts = Scripts();
            if (current > scripts[^1].Version)
                throw new InvalidOperationException($"The database is version {current}, newer than this server supports ({scripts[^1].Version}). Upgrade the server.");
            foreach (var s in scripts.Where(s => s.Version > current && s.Version <= upTo))
            {
                using var reader = new StreamReader(asm.GetManifestResourceStream(s.Resource)!);
                await using var tx = await db.BeginTransactionAsync();
                await db.ExecuteAsync(await reader.ReadToEndAsync(), transaction: tx);
                await db.ExecuteAsync("insert into schema_version (version, name) values (@Version, @File)", new { s.Version, s.File }, tx);
                await tx.CommitAsync();
            }
        }
        finally { await db.ExecuteAsync("select pg_advisory_unlock(@MigrationLock)", new { MigrationLock }); }
    }

    public static Task Status(NpgsqlConnection db, string severity, string component, string message) =>
        db.ExecuteAsync("insert into status_message (severity, component, host_name, message) values (@severity, @component, @host, @message)",
            new { severity, component, host = Environment.MachineName, message });

    public async ValueTask DisposeAsync() { if (_source is not null) await _source.DisposeAsync(); }
}
