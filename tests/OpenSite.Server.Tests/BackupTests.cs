using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Npgsql;
using Xunit;

namespace OpenSite.Server.Tests;

public sealed class BackupTests(SiteFixture site) : IClassFixture<SiteFixture>
{
    const string Password = "a long backup password";

    [Theory, InlineData(2026, 5, 1, 1, 30, null, false), InlineData(2026, 5, 1, 2, 30, null, true), InlineData(2026, 5, 1, 9, 0, "2026-05-01 02:10", false), InlineData(2026, 5, 2, 1, 0, "2026-05-01 02:10", false), InlineData(2026, 5, 2, 2, 0, "2026-05-01 02:10", true), InlineData(2026, 5, 4, 1, 0, "2026-05-01 02:10", true)]
    public void The_schedule_runs_once_a_day_and_catches_up(int y, int m, int d, int h, int min, string? last, bool due) => Assert.Equal(due, BackupService.Due(new(y, m, d, h, min, 0), 2, last is null ? null : DateTime.Parse(last, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public async Task A_backup_becomes_the_same_site_on_another_server()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "BCK-1");
        await using var db = await site.Sql();
        var all = await db.ExecuteScalarAsync<int>("select id from collection where built_in and not unknown and not users");
        (await admin.PostAsJsonAsync("/api/collections", new { name = "Ümläut \t\\ \"odd\"", limitingId = all, rules = new[] { new { kind = "direct", deviceId = pc.Id } } })).EnsureSuccessStatusCode();
        await pc.Device.Report(("App", "1.2.3"));

        var folder = Path.Combine(site.Root, "backups");
        object Settings(string? password, int keep = 2) => new { folder, hour = 3, keep, password };
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/backup", Settings(null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/backup", Settings("short"))).StatusCode);
        (await admin.PutAsJsonAsync("/api/backup", Settings(Password))).EnsureSuccessStatusCode();
        for (var i = 0; i < 3; i++, await Task.Delay(1100)) (await admin.PostAsync("/api/backup/run", null)).EnsureSuccessStatusCode();
        var state = await admin.GetFromJsonAsync<JsonElement>("/api/backup");
        Assert.Equal("OK", state.GetProperty("status").GetString());
        Assert.DoesNotContain(Password, state.ToString());
        var file = Directory.GetFiles(folder).Order().Last();
        Assert.Equal(2, Directory.GetFiles(folder).Length);

        // Damage of any kind is noticed, and nothing readable is inside
        var bytes = File.ReadAllBytes(file);
        Assert.Equal(-1, bytes.AsSpan().IndexOf("BCK-1"u8));
        string Refused(byte[] b, string password = Password) => Assert.Throws<BackupException>(() => Backup.Check(password, new MemoryStream(b))).Message;
        Assert.Contains("password", Refused(bytes, "another long password"));
        Assert.Contains("not complete", Refused(bytes[..^30]));
        Assert.Contains("not an OpenSite", Refused([1, 2, 3]));
        var flipped = bytes.ToArray(); flipped[^40] ^= 1;
        Assert.Contains("damaged", Refused(flipped));

        var target = new DataDirectory(Path.Combine(site.Root, "second"));
        var there = site.Db with { Name = "t_r" + Guid.NewGuid().ToString("N") };
        try
        {
            await Assert.ThrowsAsync<BackupException>(() => Backup.Restore(site.Data, Password, () => File.OpenRead(file), there, null, _ => { })); // this server is a site already
            await Assert.ThrowsAsync<BackupException>(() => Backup.Restore(target, Password, () => File.OpenRead(file), null, null, _ => { })); // and its database is in use
            await Assert.ThrowsAsync<BackupException>(() => Backup.Restore(target, Password, () => new MemoryStream(flipped), there, null, _ => { }));
            Assert.False(await db.ExecuteScalarAsync<bool>("select exists (select 1 from pg_database where datname = @Name)", new { there.Name }));
            await Backup.Restore(target, Password, () => File.OpenRead(file), there, Path.Combine(site.Root, "second-content"), _ => { });

            await using var copy = new NpgsqlConnection(there.ConnectionString());
            await copy.OpenAsync();
            foreach (var table in await db.QueryAsync<string>("select tablename from pg_tables where schemaname = 'public' and tablename not in ('schema_version', 'session', 'status_message', 'audit_log', 'collection', 'backup_settings', 'site_system', 'device', 'distribution_point')"))
            {
                var sum = $"select coalesce(md5(string_agg(t::text, '|' order by t::text)), '') from \"{table}\" t";
                Assert.True(await db.ExecuteScalarAsync<string>(sum) == await copy.ExecuteScalarAsync<string>(sum), table);
            }
            const string names = "select string_agg(name || description || coalesce(limiting_id, 0), '|' order by id) from collection";
            Assert.Equal(await db.ExecuteScalarAsync<string>(names), await copy.ExecuteScalarAsync<string>(names));
            const string links = "select count(*) from pg_constraint where contype = 'f'";
            Assert.Equal(await db.ExecuteScalarAsync<int>(links), await copy.ExecuteScalarAsync<int>(links));
            Assert.Equal(new Pki(site.Data).CaPublic.RawData, new Pki(target).CaPublic.RawData);

            // It runs, the same accounts work, new rows get new numbers, and the computer is known by its certificate
            int port;
            using (var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0)) { l.Start(); port = ((IPEndPoint)l.LocalEndpoint).Port; }
            var app = ServerApp.Build(target, port);
            await app.StartAsync();
            try
            {
                using var c = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true, CookieContainer = new() }) { BaseAddress = new($"https://localhost:{port}") };
                c.DefaultRequestHeaders.Add("X-OpenSite", "1");
                (await c.PostAsJsonAsync("/api/login", new { userName = "admin", password = SiteFixture.AdminPassword })).EnsureSuccessStatusCode();
                (await c.PostAsJsonAsync("/api/collections", new { name = "New after restore", limitingId = all })).EnsureSuccessStatusCode();
                using var agent = new OpenSite.Protocol.SiteClient("localhost", port, pc.Device.Authority, pc.Device.Identity);
                Assert.NotNull(await agent.CheckIn(new(Guid.NewGuid().ToString("N"), "0.1.0", "BCK-1", "", "", [], [])));
            }
            finally { await app.StopAsync(); await app.DisposeAsync(); }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var x = await site.Sql();
            await x.ExecuteAsync($"drop database if exists {there.Name} with (force)");
        }
    }
}
