using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using OpenSite.Protocol;

namespace OpenSite.Server;

public sealed class BackupException(string message) : Exception(message);

/// <summary>
/// An encrypted file: pieces of up to 64 KB, each sealed with AES-256-GCM under a key made from a password. The nonce counts the pieces and the last piece
/// is marked, so pieces that were changed, swapped or cut off are noticed.
/// </summary>
sealed class SealedStream : Stream
{
    static readonly byte[] Magic = "OPENSITE-BACKUP-1\n"u8.ToArray();
    const int Piece = 65536, Tag = 16, Iterations = 600_000;
    readonly Stream _file;
    readonly AesGcm _key;
    readonly bool _writing;
    readonly byte[] _plain = new byte[Piece];
    int _at, _have;
    long _count;
    bool _last;

    SealedStream(Stream file, string password, byte[] salt, bool writing) { _file = file; _writing = writing; _key = new(Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32), Tag); }

    public static SealedStream Create(Stream file, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        file.Write(Magic);
        file.Write(salt);
        return new(file, password, salt, true);
    }

    public static SealedStream Open(Stream file, string password)
    {
        var head = new byte[Magic.Length + 16];
        if (file.ReadAtLeast(head, head.Length, false) < head.Length || !head.AsSpan(0, Magic.Length).SequenceEqual(Magic)) throw new BackupException("This is not an OpenSite backup.");
        return new(file, password, head[Magic.Length..], false);
    }

    byte[] Nonce() { var n = new byte[12]; BinaryPrimitives.WriteInt64BigEndian(n.AsSpan(4), _count++); return n; }

    void Seal(bool last)
    {
        var head = new byte[5];
        head[0] = last ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(1), _at);
        byte[] cipher = new byte[_at], tag = new byte[Tag];
        _key.Encrypt(Nonce(), _plain.AsSpan(0, _at), cipher, tag, head);
        _file.Write(head);
        _file.Write(cipher);
        _file.Write(tag);
        _at = 0;
    }

    /// <summary>Marks the end. Without this the file counts as damaged, so a backup that failed halfway can never be restored by mistake.</summary>
    public void Finish() { Seal(true); _file.Flush(); }

    bool Unseal()
    {
        if (_last) return false;
        var head = new byte[5];
        try
        {
            _file.ReadExactly(head);
            var size = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(1));
            if (size is < 0 or > Piece) throw new BackupException("The backup is damaged.");
            byte[] cipher = new byte[size], tag = new byte[Tag];
            _file.ReadExactly(cipher);
            _file.ReadExactly(tag);
            var first = _count == 0;
            try { _key.Decrypt(Nonce(), cipher, tag, _plain.AsSpan(0, size), head); }
            catch (CryptographicException) { throw new BackupException(first ? "The password is not correct, or the backup is damaged." : "The backup is damaged."); }
            (_at, _have, _last) = (0, size, head[0] == 1);
        }
        catch (EndOfStreamException) { throw new BackupException("The backup is not complete."); }
        return _have > 0 || Unseal();
    }

    public override void Write(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            var n = Math.Min(data.Length, Piece - _at);
            data[..n].CopyTo(_plain.AsSpan(_at));
            _at += n;
            data = data[n..];
            if (_at == Piece) Seal(false);
        }
    }
    public override int Read(Span<byte> to)
    {
        if (to.Length == 0 || _at == _have && !Unseal()) return 0;
        var n = Math.Min(to.Length, _have - _at);
        _plain.AsSpan(_at, n).CopyTo(to);
        _at += n;
        return n;
    }
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override void Flush() { }
    public override bool CanRead => !_writing;
    public override bool CanWrite => _writing;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) _key.Dispose(); base.Dispose(disposing); }
}

public sealed record BackupInfo(string SiteCode, string HostName, string Version, int Schema, DateTimeOffset At, Dictionary<string, string[]> Tables);

/// <summary>Copies the whole site, except the content library, into one encrypted file, and makes a site out of such a file again. Needs no PostgreSQL tools.</summary>
public static class Backup
{
    public const string Extension = ".osbackup";
    public const int MinPassword = 12;
    // Sign-ins end with the server. The version table is written by the migrations.
    static readonly string[] Skipped = ["session", "schema_version"];
    public static FileStream NewFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new(path, options);
    }
    static string Quote(string name) => '"' + name.Replace("\"", "\"\"") + '"';
    static string Columns(IEnumerable<string> c) => string.Join(", ", c.Select(Quote));

    /// <summary>A series of named parts, each in blocks. A block of length zero ends a part, and a part without a name ends the series.</summary>
    static void Begin(Stream to, string name) { var b = Encoding.UTF8.GetBytes(name); Number(to, b.Length); to.Write(b); }
    static void Number(Stream to, int n) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, n); to.Write(b); }
    static int Number(Stream from) { Span<byte> b = stackalloc byte[4]; from.ReadExactly(b); return BinaryPrimitives.ReadInt32BigEndian(b); }
    static void Whole(Stream to, string name, byte[] data) { Begin(to, name); if (data.Length > 0) { Number(to, data.Length); to.Write(data); } Number(to, 0); }

    sealed class Part(Stream from) : Stream
    {
        int _left; bool _end;
        public override int Read(Span<byte> to)
        {
            if (_left == 0 && !_end) { _left = Number(from); _end = _left == 0; }
            if (_end || to.Length == 0) return 0;
            var n = from.Read(to[..Math.Min(to.Length, _left)]);
            if (n == 0) throw new BackupException("The backup is not complete.");
            _left -= n;
            return n;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true; public override bool CanWrite => false; public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { } public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException(); public override void SetLength(long v) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
        public byte[] All() { var m = new MemoryStream(); CopyTo(m); return m.ToArray(); }
    }

    public static async Task Write(NpgsqlConnection db, DataDirectory data, string password, Stream file, CancellationToken ct)
    {
        var config = data.LoadConfig() ?? throw new BackupException("This server has not been set up yet.");
        using var secret = SealedStream.Create(file, password);
        await using (var zip = new GZipStream(secret, CompressionLevel.Fastest, true))
        {
            // One moment for all tables, while the site goes on working
            await using var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
            var tables = (await db.QueryAsync<(string Table, string Column)>("""
                select c.relname::text, a.attname::text from pg_class c join pg_namespace n on n.oid = c.relnamespace and n.nspname = 'public' join pg_attribute a on a.attrelid = c.oid and a.attnum > 0 and not a.attisdropped and a.attgenerated = ''
                where c.relkind = 'r' and c.relname <> all(@Skipped) order by c.relname, a.attnum
                """, new { Skipped }, tx)).GroupBy(x => x.Table, x => x.Column).ToDictionary(g => g.Key, g => g.ToArray());
            var info = new BackupInfo(config.SiteCode, config.HostName, Info.Version, await db.ExecuteScalarAsync<int>("select max(version) from schema_version", transaction: tx), DateTimeOffset.UtcNow, tables);
            Whole(zip, "info", JsonSerializer.SerializeToUtf8Bytes(info, DataDirectory.Json));
            Whole(zip, "server.json", await File.ReadAllBytesAsync(data.ConfigFile, ct));
            foreach (var f in Directory.GetFiles(data.PkiDir).Where(f => !f.EndsWith(".tmp")).Order()) Whole(zip, "pki/" + Path.GetFileName(f), await File.ReadAllBytesAsync(f, ct));
            var buffer = new byte[65536];
            foreach (var (table, columns) in tables)
            {
                Begin(zip, "table/" + table);
                await using (var rows = await db.BeginRawBinaryCopyAsync($"copy {Quote(table)} ({Columns(columns)}) to stdout (format binary)", ct))
                    for (int n; (n = await rows.ReadAsync(buffer, ct)) > 0;) { Number(zip, n); zip.Write(buffer, 0, n); }
                Number(zip, 0);
            }
            Number(zip, 0);
        }
        secret.Finish();
    }

    static IEnumerable<(string Name, Part Data)> Parts(Stream zip)
    {
        while (Number(zip) is > 0 and < 1000 and var size)
        {
            var name = new byte[size];
            zip.ReadExactly(name);
            var part = new Part(zip);
            yield return (Encoding.UTF8.GetString(name), part);
            part.CopyTo(Stream.Null); // what the caller did not read
        }
    }

    static T Read<T>(string password, Stream file, Func<IEnumerable<(string Name, Part Data)>, T> use)
    {
        try
        {
            using var secret = SealedStream.Open(file, password);
            using var zip = new GZipStream(secret, CompressionMode.Decompress);
            var result = use(Parts(zip));
            zip.CopyTo(Stream.Null); // reaches the marked end, so nothing is missing
            secret.CopyTo(Stream.Null);
            return result;
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { throw new BackupException("The backup is damaged."); }
    }

    /// <summary>Reads everything without using it.</summary>
    public static BackupInfo Check(string password, Stream file) => Read(password, file, parts =>
    {
        BackupInfo? info = null;
        foreach (var (name, data) in parts) if (name == "info") info = JsonSerializer.Deserialize<BackupInfo>(data.All(), DataDirectory.Json); else data.CopyTo(Stream.Null);
        return info ?? throw new BackupException("The backup is damaged.");
    });

    /// <summary>Makes this server the site in the backup. It must not be set up yet, and the database must be new or empty.</summary>
    /// <param name="database">Where to restore to, if not the database that the backup names.</param>
    public static async Task<BackupInfo> Restore(DataDirectory data, string password, Func<Stream> open, DatabaseSettings? database, string? content, Action<string> progress)
    {
        if (data.LoadConfig() is not null) throw new BackupException("This server is set up already. Restore only to a server that was just installed.");
        progress("Checking the backup");
        BackupInfo info;
        using (var f = open()) info = Check(password, f);
        if (info.Schema > Database.Latest) throw new BackupException($"The backup is from version {info.Version}, which is newer than this server. Install that version or a later one first.");
        SiteConfig config;
        using (var f = open()) config = Read(password, f, parts => JsonSerializer.Deserialize<SiteConfig>(parts.First(p => p.Name == "server.json").Data.All(), DataDirectory.Json)!);
        config = config with { Database = database ?? config.Database, ContentPath = content ?? config.ContentPath };
        if (!Path.IsPathFullyQualified(config.ContentPath)) throw new BackupException($"The content folder {config.ContentPath} is not a path on this system. Choose one with --content.");
        progress("Checking the content folder");
        if (SetupEngine.CheckContentPath(config.ContentPath) is { Status: "Fail" } c) throw new BackupException($"{c.Detail} {c.Fix}");
        progress("Checking the database");
        if (await SetupEngine.CheckDatabase(config.Database) is { Status: "Fail" } d) throw new BackupException($"{d.Detail} {d.Fix}");
        var created = await SetupEngine.CreateDatabase(config.Database);
        var files = new Dictionary<string, byte[]>();
        try
        {
            await using var db = new NpgsqlConnection(config.Database.ConnectionString());
            await db.OpenAsync();
            await Database.Migrate(db, info.Schema);
            await using var tx = await db.BeginTransactionAsync();
            // The tables refer to each other in every direction, so the references are put back after the rows
            var links = (await db.QueryAsync<(string Table, string Name, string Text)>("select c.conrelid::regclass::text, quote_ident(c.conname), pg_get_constraintdef(c.oid) from pg_constraint c join pg_namespace n on n.oid = c.connamespace and n.nspname = 'public' where c.contype = 'f'", transaction: tx)).ToList();
            foreach (var l in links) await db.ExecuteAsync($"alter table {l.Table} drop constraint {l.Name}", transaction: tx);
            var known = (await db.QueryAsync<string>("select tablename::text from pg_tables where schemaname = 'public' and tablename <> 'schema_version'", transaction: tx)).ToHashSet();
            await db.ExecuteAsync($"truncate {string.Join(", ", known.Select(Quote))}", transaction: tx);
            using (var f = open())
                Read(password, f, parts =>
                {
                    foreach (var (name, part) in parts)
                    {
                        if (name.StartsWith("pki/") && Path.GetFileName(name[4..]) == name[4..] && !name.Contains('\\')) { files[name[4..]] = part.All(); continue; }
                        if (!name.StartsWith("table/")) continue;
                        var table = name[6..];
                        if (!known.Contains(table) || !info.Tables.TryGetValue(table, out var columns)) throw new BackupException($"The backup has a table {table} that this version does not know.");
                        progress($"Restoring {table}");
                        using var rows = db.BeginRawBinaryCopy($"copy {Quote(table)} ({Columns(columns)}) from stdin (format binary)");
                        part.CopyTo(rows);
                    }
                    return true;
                });
            progress("Checking the references between tables");
            foreach (var l in links) await db.ExecuteAsync($"alter table {l.Table} add constraint {l.Name} {l.Text}", transaction: tx);
            foreach (var (table, column) in await db.QueryAsync<(string, string)>("select table_name::text, column_name::text from information_schema.columns where table_schema = 'public' and is_identity = 'YES'", transaction: tx))
                await db.ExecuteAsync($"select setval(pg_get_serial_sequence(@quoted, @column), coalesce(max({Quote(column)}), 1), max({Quote(column)}) is not null) from {Quote(table)}", new { quoted = Quote(table), column }, tx);
            await db.ExecuteAsync("insert into audit_log (user_name, action, object_type, object_name, detail) values ('command line', 'Restore site', 'Site', @SiteCode, @detail)", new { info.SiteCode, detail = $"Backup of {info.At:u}" }, tx);
            await tx.CommitAsync();
            foreach (var (name, bytes) in files) DataDirectory.WritePrivate(Path.Combine(data.PkiDir, name), bytes);
            data.SaveConfig(config);
            File.Delete(data.TokenFile);
            return info;
        }
        catch when (created && data.LoadConfig() is null) { await SetupEngine.DropDatabase(config.Database); throw; }
    }
}

/// <summary>Makes the daily backup, and one on request.</summary>
public sealed class BackupService(Database data, DataDirectory folder, Pki pki, ILogger<BackupService> log) : BackgroundService
{
    readonly SemaphoreSlim _one = new(1, 1);
    public bool Running => _one.CurrentCount == 0;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try { await data.Upgraded.WaitAsync(stop); } catch (OperationCanceledException) { return; }
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var db = await data.Open(stop);
                var s = await db.QuerySingleAsync<(string Folder, int Hour, DateTime? Last, bool Password)>("select folder, hour, last_attempt, password is not null from backup_settings");
                if (s.Folder.Length > 0 && s.Password && Due(DateTime.Now, s.Hour, s.Last?.ToLocalTime())) await Run(stop);
            }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogError(e, "The backup schedule could not be checked"); }
            try { await Task.Delay(TimeSpan.FromMinutes(1), stop); } catch (OperationCanceledException) { }
        }
    }

    /// <summary>Once after the chosen hour of each day, or later if the server was off then.</summary>
    public static bool Due(DateTime now, int hour, DateTime? last) { var turn = now.Date.AddHours(hour); if (turn > now) turn = turn.AddDays(-1); return last is null ? now.Hour == hour : last < turn; }

    /// <returns>The problem, or null.</returns>
    public async Task<string?> Run(CancellationToken stop)
    {
        if (!await _one.WaitAsync(0, stop)) return "A backup is running already.";
        try
        {
            await using var db = await data.Open(stop);
            var s = await db.QuerySingleAsync<(string Folder, int Keep, byte[]? Password)>("update backup_settings set last_attempt = now() returning folder, keep, password");
            if (s.Folder.Length == 0 || s.Password is null) return "Choose a folder and a password first.";
            string? problem = null;
            string name = $"opensite-{data.Config!.SiteCode}-", path = Path.Combine(s.Folder, name + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + Backup.Extension);
            try
            {
                var password = pki.Unprotect(s.Password);
                await using (var f = Backup.NewFile(path + ".tmp"))
                {
                    await Backup.Write(db, folder, password, f, stop);
                    f.Flush(true);
                    f.Position = 0;
                    Backup.Check(password, f); // a backup that cannot be read is worse than none
                }
                File.Move(path + ".tmp", path);
                foreach (var old in Directory.GetFiles(s.Folder, name + "????????-??????" + Backup.Extension).OrderDescending().Skip(s.Keep)) File.Delete(old);
                await db.ExecuteAsync("update backup_settings set last_success = now(), last_file = @file, last_error = ''", new { file = Path.GetFileName(path) });
                await Database.Status(db, "Information", "Backup", $"The site was backed up to {path}.");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or BackupException or NpgsqlException or CryptographicException)
            {
                problem = e.Message;
                try { File.Delete(path + ".tmp"); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
                await db.ExecuteAsync("update backup_settings set last_error = @problem", new { problem });
                await Database.Status(db, "Error", "Backup", $"The site could not be backed up to {s.Folder}. {problem}");
            }
            return problem;
        }
        finally { _one.Release(); }
    }
}
