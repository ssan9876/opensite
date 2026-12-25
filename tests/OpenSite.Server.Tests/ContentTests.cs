using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using OpenSite.DistributionPoint;
using OpenSite.Protocol;
using Xunit;

namespace OpenSite.Server.Tests;

/// <summary>The real distribution point program, running inside the test.</summary>
sealed class TestDp(string dir, int port) : IAsyncDisposable
{
    WebApplication? _app;
    public int Id { get; private set; }
    public string Name { get; private set; } = "";
    public DpState State => DpState.Load(dir)!;
    public ContentLocation At => new("localhost", port, State.Config.DpId);
    public ChunkStore Store => new(Path.Combine(dir, "content", "store"));
    public FileInfo[] Chunks => Directory.Exists(Store.Root) ? new DirectoryInfo(Store.Root).GetFiles("*", SearchOption.AllDirectories).Where(f => f.Extension != ".tmp").ToArray() : [];

    public static async Task<TestDp> Create(SiteFixture site, HttpClient admin, string name, object? settings = null)
    {
        int port;
        using (var l = new TcpListener(IPAddress.Loopback, 0)) { l.Start(); port = ((IPEndPoint)l.LocalEndpoint).Port; }
        var dp = new TestDp(Path.Combine(site.Root, "dp-" + name), port) { Name = name };
        var s = JsonSerializer.SerializeToNode(settings ?? new { })!.AsObject();
        s["hostName"] = name; s["port"] = port; s["validateDays"] ??= 30;
        dp.Id = (await ContentTests.Json(await admin.PostAsJsonAsync("/api/distribution-points", s))).GetProperty("id").GetInt32();
        var token = Guid.NewGuid().ToString("N");
        await using (var db = await site.Sql()) await db.ExecuteAsync("update distribution_point set token_hash = @h, token_expires = now() + interval '1 hour' where id = @Id", new { h = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)), dp.Id });
        await DpState.Enroll(Path.Combine(site.Root, "dp-" + name), "localhost", site.Port, site.Authority, token, port, Path.Combine(site.Root, "dp-" + name, "content"));
        await Assert.ThrowsAsync<SiteException>(() => DpState.Enroll(Path.Combine(site.Root, "again-" + name), "localhost", site.Port, site.Authority, token, port, "x")); // works once
        return dp;
    }

    public async Task Start() { _app = DpApp.Build(State); await _app.StartAsync(); }
    public async Task Stop() { if (_app is null) return; await _app.StopAsync(); await _app.DisposeAsync(); _app = null; }
    public async ValueTask DisposeAsync() => await Stop();
}

public sealed class ContentTests(SiteFixture site) : IClassFixture<SiteFixture>
{
    public static async Task<JsonElement> Json(HttpResponseMessage r) { var t = await r.Content.ReadAsStringAsync(); Assert.True(r.IsSuccessStatusCode, t); return JsonDocument.Parse(t.Length > 0 ? t : "{}").RootElement; }
    static async Task<string> Refused(HttpResponseMessage r) { Assert.False(r.IsSuccessStatusCode); return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!; }
    string Source(string name) => Path.Combine(site.Root, "content", "source", name);

    string Fill(string name, int megabytes, int seed)
    {
        Directory.CreateDirectory(Path.Combine(Source(name), "sub folder"));
        var data = new byte[megabytes * 1024 * 1024];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(Path.Combine(Source(name), "sub folder", "big.bin"), data);
        File.WriteAllText(Path.Combine(Source(name), "setup.cmd"), "echo " + name);
        File.WriteAllText(Path.Combine(Source(name), "empty.txt"), "");
        return Source(name);
    }

    static async Task<int> Package(HttpClient admin, string name, string source, params int[] dps) => (await Json(await admin.PostAsJsonAsync("/api/packages", new { name, version = "1.0", source, dpIds = dps }))).GetProperty("id").GetInt32();
    static async Task<JsonElement> Row(HttpClient admin, string path, int id) => (await admin.GetFromJsonAsync<JsonElement>(path)).EnumerateArray().SingleOrDefault(x => x.GetProperty("id").GetInt32() == id);

    static async Task<JsonElement> Until(string what, Func<Task<JsonElement>> look, Func<JsonElement, bool> good, int seconds = 60)
    {
        JsonElement last = default;
        for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; await Task.Delay(200)) if ((last = await look()).ValueKind == JsonValueKind.Object && good(last)) return last;
        throw new Exception($"Timed out: {what}. Last seen: {last}");
    }
    static Task<JsonElement> Status(HttpClient admin, int package, TestDp dp, string state, Func<JsonElement, bool>? also = null, int seconds = 60) =>
        Until($"{dp.Name} {state}", () => Row(admin, $"/api/packages/{package}/status", dp.Id), r => r.GetProperty("state").GetString() == state && (also is null || also(r)), seconds);
    static Task<JsonElement> Ready(HttpClient admin, int package, int number = 1) => Until("package ready", () => Row(admin, "/api/packages", package), r => r.GetProperty("status").GetString() == "Ready" && r.GetProperty("number").ValueKind == JsonValueKind.Number && r.GetProperty("number").GetInt32() == number);

    static void SameFiles(string source, ChunkStore store, string manifest)
    {
        var m = store.ReadManifest(manifest)!;
        Assert.Equal(Directory.GetFiles(source, "*", SearchOption.AllDirectories).Length, m.Files.Length);
        foreach (var f in m.Files) Assert.Equal(File.ReadAllBytes(Path.Combine(source, f.Path)), f.Chunks.SelectMany(c => File.ReadAllBytes(store.PathOf(c.Hash))).ToArray());
    }

    [Fact]
    public void Inserting_data_changes_only_the_chunks_around_it()
    {
        var data = new byte[60 * 1024 * 1024];
        new Random(1).NextBytes(data);
        static List<string> Hashes(byte[] d) => Chunker.Split(new MemoryStream(d)).Select(c => ChunkStore.Hash(c.Span)).ToList();
        Assert.Equal(data, Chunker.Split(new MemoryStream(data)).SelectMany(c => c.ToArray()).ToArray());
        var before = Hashes(data);
        var after = Hashes([.. data[..5_000_000], 1, 2, 3, .. data[5_000_000..]]);
        Assert.InRange(before.Count, 6, 40);
        Assert.InRange(after.Except(before).Count(), 1, 2);
    }

    [Theory]
    [InlineData("../x"), InlineData("a/../b"), InlineData("/etc/passwd"), InlineData("a//b"), InlineData("C:/x"), InlineData("a\\b"), InlineData("x."), InlineData("x "), InlineData("sub/nul.txt"), InlineData("COM1"), InlineData("a\nb"), InlineData("")]
    public void Dangerous_file_names_are_refused(string path)
    {
        Assert.NotNull(Manifest.PathProblem(path));
        Assert.Throws<InvalidDataException>(() => Manifest.Parse(new Manifest([new(path, 0, [])]).ToBytes()));
    }

    [Fact]
    public async Task Content_reaches_distribution_points_and_updates_send_only_changes()
    {
        using var admin = await site.SignIn();
        await using var dp = await TestDp.Create(site, admin, "dp-main");
        await using var other = await TestDp.Create(site, admin, "dp-other");
        await dp.Start();
        await other.Start();
        var source = Fill("app", 30, 7);
        var id = await Package(admin, "App", source, dp.Id);
        var first = await Ready(admin, id);
        await Status(admin, id, dp, "Complete");
        SameFiles(source, dp.Store, first.GetProperty("manifest").GetString()!);
        Assert.Empty(other.Chunks);

        // Through a group, content also reaches members that join later
        var group = (await Json(await admin.PostAsJsonAsync("/api/dp-groups", new { name = "Branch", dpIds = Array.Empty<int>() }))).GetProperty("id").GetInt32();
        await Json(await admin.PutAsJsonAsync($"/api/packages/{id}/targets", new { dpIds = new[] { dp.Id }, groupIds = new[] { group } }));
        await Json(await admin.PutAsJsonAsync($"/api/dp-groups/{group}", new { name = "Branch", dpIds = new[] { other.Id } }));
        await Status(admin, id, other, "Complete");

        var old = dp.Chunks.ToDictionary(f => f.Name, f => f.LastWriteTimeUtc);
        var big = Path.Combine(source, "sub folder", "big.bin");
        File.WriteAllBytes(big, [9, 9, 9, .. File.ReadAllBytes(big)]);
        await Json(await admin.PostAsync($"/api/packages/{id}/update", null));
        var second = await Ready(admin, id, 2);
        Assert.InRange(second.GetProperty("newBytes").GetInt64(), 1, 17 * 1024 * 1024);
        await Status(admin, id, dp, "Complete");
        SameFiles(source, dp.Store, second.GetProperty("manifest").GetString()!);
        Assert.True(dp.Chunks.Count(f => old.TryGetValue(f.Name, out var t) && t == f.LastWriteTimeUtc) >= old.Count - 3); // the rest was not sent again
        await Until("the old version is cleaned up", () => Task.FromResult(JsonSerializer.SerializeToElement(new { gone = dp.Store.Has(first.GetProperty("manifest").GetString()!) })), r => !r.GetProperty("gone").GetBoolean());

        // Taking it away deletes it there, and nowhere else
        await Json(await admin.PutAsJsonAsync($"/api/packages/{id}/targets", new { dpIds = Array.Empty<int>(), groupIds = new[] { group } }));
        await Until("content is removed", () => Task.FromResult(JsonSerializer.SerializeToElement(new { n = dp.Chunks.Length })), r => r.GetProperty("n").GetInt32() == 0);
        await Status(admin, id, other, "Complete");
    }

    [Fact]
    public async Task Interrupted_transfers_resume_where_they_stopped()
    {
        using var admin = await site.SignIn();
        await using var dp = await TestDp.Create(site, admin, "dp-resume", new { limitMbps = 40 }); // 5 MB per second
        await dp.Start();
        var source = Fill("resume", 60, 8);
        var id = await Package(admin, "Resume", source, dp.Id);
        var started = DateTime.UtcNow;
        await Status(admin, id, dp, "Downloading", r => r.GetProperty("doneBytes").GetInt64() > 0);
        await dp.Stop();
        var kept = dp.Chunks.ToDictionary(f => f.Name, f => f.LastWriteTimeUtc);
        Assert.InRange(kept.Values.Count, 2, 20);
        Assert.InRange(dp.Chunks.Sum(f => f.Length), 1, 50L << 20);
        await dp.Start();
        var done = await Status(admin, id, dp, "Complete");
        Assert.True(DateTime.UtcNow - started > TimeSpan.FromSeconds(9), "the speed limit was ignored");
        SameFiles(source, dp.Store, (await Ready(admin, id)).GetProperty("manifest").GetString()!);
        Assert.All(dp.Chunks.Where(f => kept.ContainsKey(f.Name)), f => Assert.Equal(kept[f.Name], f.LastWriteTimeUtc));
        Assert.Equal(kept.Count, dp.Chunks.Count(f => kept.ContainsKey(f.Name)));
    }

    [Fact]
    public async Task Validation_finds_and_repairs_damage_on_a_distribution_point_and_on_the_site_server()
    {
        using var admin = await site.SignIn();
        await using var dp = await TestDp.Create(site, admin, "dp-check");
        await dp.Start();
        var builtIn = (await admin.GetFromJsonAsync<JsonElement>("/api/distribution-points")).EnumerateArray().Single(d => d.GetProperty("builtIn").GetBoolean()).GetProperty("id").GetInt32();
        var source = Fill("check", 12, 9);
        var id = await Package(admin, "Check", source, dp.Id, builtIn);
        var manifest = (await Ready(admin, id)).GetProperty("manifest").GetString()!;
        await Status(admin, id, dp, "Complete");
        static void Damage(ChunkStore store, string manifest) { var f = store.PathOf(store.ReadManifest(manifest)!.Files.Single(f => f.Path.EndsWith("big.bin")).Chunks[0].Hash); var b = File.ReadAllBytes(f); b[100] ^= 1; File.WriteAllBytes(f, b); }
        Damage(dp.Store, manifest);
        await Json(await admin.PostAsJsonAsync($"/api/packages/{id}/validate", new { dpId = dp.Id }));
        await Status(admin, id, dp, "Complete", r => r.GetProperty("message").GetString()!.StartsWith("1 damaged part was found and replaced"));
        SameFiles(source, dp.Store, manifest);

        var own = new ChunkStore(Path.Combine(site.Root, "content", "store"));
        Damage(own, manifest);
        // The damaged library copy must not spread
        await using var late = await TestDp.Create(site, admin, "dp-late");
        await late.Start();
        await Json(await admin.PutAsJsonAsync($"/api/packages/{id}/targets", new { dpIds = new[] { dp.Id, builtIn, late.Id } }));
        await Status(admin, id, late, "Failed", r => r.GetProperty("message").GetString()!.Contains("damaged"));
        await Json(await admin.PostAsJsonAsync($"/api/packages/{id}/validate", new { }));
        await Status(admin, id, late, "Complete");
        SameFiles(source, own, manifest);
        SameFiles(source, late.Store, manifest);
    }

    [Fact]
    public async Task Transfers_wait_for_the_allowed_hours()
    {
        using var admin = await site.SignIn();
        var h = DateTime.Now.Hour;
        await using var dp = await TestDp.Create(site, admin, "dp-hours", new { hoursStart = (h + 3) % 24, hoursEnd = (h + 5) % 24 });
        await dp.Start();
        var id = await Package(admin, "Hours", Fill("hours", 2, 10), dp.Id);
        await Status(admin, id, dp, "Waiting", r => r.GetProperty("message").GetString()!.Contains("transfer hours"));
        await Json(await admin.PutAsJsonAsync($"/api/distribution-points/{dp.Id}", new { port = 1, validateDays = 30 }));
        await Status(admin, id, dp, "Complete");
    }

    [Fact]
    public async Task Only_computers_with_a_ticket_can_download()
    {
        using var admin = await site.SignIn();
        await using var dp = await TestDp.Create(site, admin, "dp-ticket");
        await using var empty = await TestDp.Create(site, admin, "dp-empty");
        await dp.Start();
        await empty.Start();
        var source = Fill("ticket", 3, 11);
        var id = await Package(admin, "Ticket", source, dp.Id);
        var manifest = (await Ready(admin, id)).GetProperty("manifest").GetString()!;
        await Status(admin, id, dp, "Complete");

        var token = Guid.NewGuid().ToString("N");
        await using (var db = await site.Sql()) await db.ExecuteAsync("insert into enrollment_token (name, token_hash, created_by, expires_at) values ('t', @h, 't', now() + interval '1 day')", new { h = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)) });
        using var pc = await FakeDevice.Enroll(site, token, "PC-CONTENT");
        using var stranger = await FakeDevice.Enroll(site, token, "PC-STRANGER");
        var pki = new Pki(site.Data);
        SignedPolicy Ticket(FakeDevice d, string m, int minutes = 10) => Trust.SignTicket(new(Convert.ToHexStringLower(Trust.KeyHash(new PublicKey(d.Key))), m, DateTimeOffset.UtcNow.AddMinutes(minutes)), pki.SigningCertificate);
        SiteClient Client(FakeDevice d, ContentLocation at, SignedPolicy t) => SiteClient.ForContent(at, d.Authority, FakeDevice.WithKey(d.Enrolled.Certificate, d.Key), t);

        foreach (var at in new[] { dp.At, new ContentLocation("localhost", site.Port, null) })
        {
            var store = new ChunkStore(Path.Combine(site.Root, "pc-" + (at.DpId is null ? "site" : "dp")));
            using (var c = Client(pc, at, Ticket(pc, manifest))) await ContentDownload.Run(store, c, manifest, null, _ => { }, null, default);
            SameFiles(source, store, manifest);
            var forged = Ticket(pc, manifest);
            forged.Payload[^3] ^= 1;
            foreach (var bad in new[] { Ticket(stranger, manifest), Ticket(pc, manifest, -1), Ticket(pc, new string('0', 64)), forged })
                using (var c = Client(pc, at, bad)) Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<SiteException>(() => c.OpenManifest(manifest, default))).Status);
            using (var c = Client(pc, at, Ticket(pc, manifest))) Assert.Equal(HttpStatusCode.NotFound, (await Assert.ThrowsAsync<SiteException>(() => c.OpenChunk(manifest, new string('a', 64), default))).Status);
        }
        // A client that expects another distribution point, or the site server, must not accept this one
        using (var c = Client(pc, dp.At with { DpId = Guid.NewGuid() }, Ticket(pc, manifest))) await Assert.ThrowsAsync<HttpRequestException>(() => c.OpenManifest(manifest, default));
        using (var c = Client(pc, dp.At with { DpId = null }, Ticket(pc, manifest))) await Assert.ThrowsAsync<HttpRequestException>(() => c.OpenManifest(manifest, default));

        // Certificates only open the doors they were made for
        using var asDp = empty.State.Connect();
        Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<SiteException>(() => asDp.OpenManifest(manifest, default))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Assert.ThrowsAsync<SiteException>(() => asDp.Wait())).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Assert.ThrowsAsync<SiteException>(() => pc.Client.WaitDp())).Status);
        await Json(await admin.DeleteAsync($"/api/distribution-points/{empty.Id}"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Assert.ThrowsAsync<SiteException>(() => asDp.WaitDp())).Status);
    }

    [Fact]
    public async Task Package_sources_cannot_reach_the_rest_of_the_server()
    {
        using var admin = await site.SignIn();
        var outside = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "opensite-src-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            File.WriteAllText(Path.Combine(outside, "a.txt"), "a");
            async Task<string> Create(string s) => await Refused(await admin.PostAsJsonAsync("/api/packages", new { name = "No " + s, source = s }));
            foreach (var s in new[] { outside, Path.Combine(site.Root, "pki"), Path.Combine(site.Root, "content", "store"), Path.Combine(Source("x"), "..", "..", "..", "pki") }) Assert.Contains("outside the folders", await Create(s));
            Assert.Contains("not a full path", await Create("source"));
            foreach (var s in new[] { site.Root, Path.Combine(site.Root, "pki"), Path.GetPathRoot(site.Root)!, "relative" }) await Refused(await admin.PutAsJsonAsync("/api/content-settings", new { sourceRoots = new[] { s } }));
            await Json(await admin.PutAsJsonAsync("/api/content-settings", new { sourceRoots = new[] { outside } }));
            var id = await Package(admin, "Allowed", outside);
            await Ready(admin, id);
            Assert.Contains("a.txt", await admin.GetStringAsync($"/api/packages/{id}/files"));
            Assert.Equal("a.txt", (await admin.GetFromJsonAsync<JsonElement>("/api/sources?path=" + Uri.EscapeDataString(outside))).GetProperty("files")[0].GetProperty("name").GetString());

            using var body = new ByteArrayContent([1, 2, 3]);
            foreach (var p in new[] { "../evil.txt", "a/../../evil.txt", "/x/evil.txt", "C:/evil.txt", "alone.txt", "a\\..\\evil.txt" }) await Refused(await admin.PutAsync("/api/sources/upload?path=" + Uri.EscapeDataString(p), new ByteArrayContent([1])));
            using var large = new ByteArrayContent(new byte[3 * 1024 * 1024]);
            await Json(await admin.PutAsync("/api/sources/upload?path=" + Uri.EscapeDataString("uploaded/deep/file one.bin"), large));
            Assert.Equal(3 * 1024 * 1024, new FileInfo(Path.Combine(Source("uploaded"), "deep", "file one.bin")).Length);

            var empty = await Package(admin, "Empty", Directory.CreateDirectory(Path.Combine(outside, "none")).FullName);
            Assert.Contains("no files", (await Until("failed", () => Row(admin, "/api/packages", empty), r => r.GetProperty("status").GetString() == "Failed")).GetProperty("error").GetString());
        }
        finally { await admin.PutAsJsonAsync("/api/content-settings", new { sourceRoots = Array.Empty<string>() }); Directory.Delete(outside, true); }
    }

    [Fact]
    public async Task Boundary_groups_choose_the_distribution_point()
    {
        using var admin = await site.SignIn();
        await using var near = await TestDp.Create(site, admin, "dp-near");
        await using var far = await TestDp.Create(site, admin, "dp-far");
        async Task<int> Group(string name, bool useDefault, int dp, params (string, string)[] b) => (await Json(await admin.PostAsJsonAsync("/api/boundary-groups", new { name, useDefault, dpIds = new[] { dp }, boundaries = b.Select(x => new { kind = x.Item1, value = x.Item2 }) }))).GetProperty("id").GetInt32();
        async Task<string> Locate(string? address, string? adSite = null, int? packageId = null) => string.Join(",", (await Json(await admin.PostAsJsonAsync("/api/boundary-groups/locate", new { address, adSite, packageId }))).EnumerateArray().Select(x => x.GetProperty("host").GetString()));
        await Group("Near", false, near.Id, ("range", "10.20.0.0/16"), ("range", "10.30.0.5-10.30.0.9"), ("site", "Branch-A"), ("range", "2001:db8::/33"));
        await Group("Far", true, far.Id, ("range", "10.40.1.0/25"));
        foreach (var (address, expected) in new[] { ("10.20.255.255", "dp-near"), ("10.21.0.0", "localhost"), ("10.30.0.4", "localhost"), ("10.30.0.5", "dp-near"), ("10.30.0.9", "dp-near"), ("10.30.0.10", "localhost"), ("10.40.1.127", "dp-far,localhost"), ("10.40.1.128", "localhost"), ("2001:db8:7fff::1", "dp-near"), ("2001:db8:8000::1", "localhost") })
            Assert.Equal((address, expected), (address, await Locate(address)));
        Assert.Equal("dp-near", await Locate("192.0.2.1", "branch-a"));
        var id = await Package(admin, "Located", Fill("located", 1, 12), near.Id);
        await Ready(admin, id);
        Assert.Equal("", await Locate("10.20.0.1", null, id)); // not copied there yet
        await near.Start();
        await Status(admin, id, near, "Complete");
        Assert.Equal("dp-near", await Locate("10.20.0.1", null, id));
        foreach (var bad in new[] { "10.0.0.0/33", "10.0.0", "10.1/16", "x", "10.0.0.9-10.0.0.1", "10.0.0.1-::1", "" })
            await Refused(await admin.PostAsJsonAsync("/api/boundary-groups", new { name = "Bad", boundaries = new[] { new { kind = "range", value = bad } } }));
    }
}
