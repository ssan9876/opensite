using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using OpenSite.Protocol;
using Xunit;

namespace OpenSite.Server.Tests;

/// <summary>A simulated managed computer that speaks the real agent protocol over TLS.</summary>
sealed class FakeDevice : IDisposable
{
    public required SiteClient Client { get; init; }
    public required X509Certificate2 Authority { get; init; }
    public required ECDsa Key { get; init; }
    public required EnrollResponse Enrolled { get; init; }
    public string Name { get; init; } = "";
    public X509Certificate2 Identity => WithKey(Enrolled.Certificate, Key);

    public static byte[] Csr(ECDsa key) => new CertificateRequest("CN=anything", key, HashAlgorithmName.SHA256).CreateSigningRequest();
    public static X509Certificate2 WithKey(byte[] cert, ECDsa key)
    {
        using var c = X509CertificateLoader.LoadCertificate(cert);
        using var k = c.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(k.Export(X509ContentType.Pfx), null); // Windows TLS cannot use a purely in-memory key
    }

    public static async Task<FakeDevice> Enroll(SiteFixture site, string token, string name, string? hardware = null, string? domain = null)
    {
        var ca = await SiteClient.FetchAuthority("localhost", site.Port, site.Authority);
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var c = new SiteClient("localhost", site.Port, ca);
        var r = await c.Enroll(new(token, Csr(key), new(name, domain, hardware ?? Guid.NewGuid().ToString(), "SN-" + name, "x64"), "0.1.0"));
        return new() { Client = new("localhost", site.Port, ca, WithKey(r.Certificate, key)), Authority = ca, Key = key, Enrolled = r, Name = name };
    }

    public async Task<Policy> CheckIn(params long[] completed)
    {
        var nonce = Guid.NewGuid().ToString("N");
        return Trust.Open(await Client.CheckIn(new(nonce, "0.1.0", Name, null, "LAB\\someone", ["10.0.0.5"], completed)), Authority, Enrolled.DeviceId, nonce);
    }

    public Task Report(params (string Name, string Version)[] software) => Client.SendInventory(new(new()
    {
        ["system"] = [new JsonObject { ["manufacturer"] = "Contoso", ["model"] = "Model 7", ["memoryGB"] = 16 }],
        ["os"] = [new JsonObject { ["name"] = "Windows 11 Pro", ["version"] = "10.0.26100.1", ["build"] = 26100 }],
        ["software"] = new(software.Select(s => (JsonNode)new JsonObject { ["name"] = s.Name, ["version"] = s.Version }).ToArray())
    }));

    public void Dispose() { Client.Dispose(); Key.Dispose(); }
}

public sealed class DeviceTests(SiteFixture site) : IClassFixture<SiteFixture>
{
    static async Task<JsonElement> Json(HttpResponseMessage r) { var t = await r.Content.ReadAsStringAsync(); Assert.True(r.IsSuccessStatusCode, t); return JsonDocument.Parse(t.Length > 0 ? t : "{}").RootElement; }
    static async Task<JsonElement> Row(HttpClient c, string path, string name) => (await c.GetFromJsonAsync<JsonElement>(path)).EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);
    static async Task<int> Id(HttpClient c, string path, string name) => (await Row(c, path, name)).GetProperty("id").GetInt32();

    async Task<string> Token(bool replace = false, int? uses = null, string expires = "1 day")
    {
        var token = Guid.NewGuid().ToString("N");
        await using var db = await site.Sql();
        await db.ExecuteAsync($"insert into enrollment_token (name, token_hash, created_by, expires_at, max_uses, allow_replace) values ('test', @h, 'test', now() + interval '{expires}', @uses, @replace)", new { h = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)), uses, replace });
        return token;
    }

    static object Query(string match, params object[] criteria) => new { kind = "query", name = "q", query = new { match, criteria } };
    static object Has(string cls, bool not, params string[][] tests) => new { @class = cls, not, tests = tests.Select(t => new { field = t[0], op = t[1], value = t.ElementAtOrDefault(2) }) };

    async Task<int> Collection(HttpClient c, string name, int limiting, params object[] rules) => (await Json(await c.PostAsJsonAsync("/api/collections", new { name, limitingId = limiting, rules }))).GetProperty("id").GetInt32();
    static async Task<string> Members(HttpClient c, int id) => string.Join(",", (await c.GetFromJsonAsync<JsonElement>($"/api/collections/{id}/members")).EnumerateArray().Select(d => d.GetProperty("name").GetString()));

    [Fact]
    public async Task Device_enrols_reports_and_lands_in_a_query_collection()
    {
        using var admin = await site.SignIn();
        var all = await Id(admin, "/api/collections", "All Systems");
        using var d = await FakeDevice.Enroll(site, await Token(), "PC-QUERY");
        var id = await Collection(admin, "Has Contoso Tool", all, Query("all", Has("software", false, ["name", "equals", "contoso tool"], ["version", "atLeast", "2.10"])));
        Assert.Equal("", await Members(admin, id));
        await d.CheckIn();
        // The right version on a different product must not count: both tests apply to the same row
        await d.Report(("Contoso Tool", "2.9"), ("Other", "3.0"));
        await Json(await admin.PostAsync("/api/collections/update-membership", null));
        Assert.Equal("", await Members(admin, id));
        await d.Report(("Contoso Tool", "2.10.0"));
        await Json(await admin.PostAsync("/api/collections/update-membership", null));
        Assert.Equal("PC-QUERY", await Members(admin, id));
        var row = await Row(admin, "/api/devices", "PC-QUERY");
        Assert.Equal(("Online", "Windows 11 Pro", "Contoso"), (row.GetProperty("status").GetString(), row.GetProperty("osName").GetString(), row.GetProperty("manufacturer").GetString()));
    }

    [Fact]
    public async Task Inventory_updates_collections_without_being_asked()
    {
        using var admin = await site.SignIn();
        using var d = await FakeDevice.Enroll(site, await Token(), "PC-AUTO");
        var id = await Collection(admin, "Auto", await Id(admin, "/api/collections", "All Systems"), Query("all", Has("software", false, ["name", "startsWith", "autom"])));
        await d.Report(("Automatic", "1"));
        for (var i = 0; i < 20 && await Members(admin, id) == ""; i++) await Task.Delay(500);
        Assert.Equal("PC-AUTO", await Members(admin, id));
    }

    [Fact]
    public async Task Collection_rules_combine_and_circles_are_refused()
    {
        using var admin = await site.SignIn();
        var all = await Id(admin, "/api/collections", "All Systems");
        var token = await Token();
        var ids = new List<int>();
        foreach (var n in new[] { "RULE-A", "RULE-B", "RULE-C" }) { using var d = await FakeDevice.Enroll(site, token, n); if (n != "RULE-C") await d.Report((n + " app", "1")); ids.Add(await Id(admin, "/api/devices", n)); }
        var three = await Collection(admin, "Three", all, ids.Select(i => (object)new { kind = "direct", deviceId = i }).ToArray());
        Assert.Equal("RULE-A,RULE-B,RULE-C", await Members(admin, three));
        var a = await Collection(admin, "Only A", three, Query("any", Has("device", false, ["name", "equals", "rule-a"])));
        var rest = await Collection(admin, "Without A", all, new { kind = "include", otherId = three }, new { kind = "exclude", otherId = a });
        Assert.Equal("RULE-B,RULE-C", await Members(admin, rest));
        // Limiting wins over everything, and "does not have" skips a device that never reported inventory
        var limited = await Collection(admin, "Not A app", three, Query("all", Has("software", true, ["name", "equals", "RULE-A app"])));
        Assert.Equal("RULE-B", await Members(admin, limited));
        var circle = await admin.PutAsJsonAsync($"/api/collections/{three}", new { name = "Three", limitingId = a, rules = Array.Empty<object>() });
        Assert.Contains("circle", await circle.Content.ReadAsStringAsync());
        Assert.Equal("RULE-A,RULE-B,RULE-C", await Members(admin, three));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.DeleteAsync($"/api/collections/{three}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.DeleteAsync($"/api/collections/{all}")).StatusCode);
    }

    [Fact]
    public async Task Every_field_and_operator_makes_valid_sql()
    {
        using var admin = await site.SignIn();
        using var d = await FakeDevice.Enroll(site, await Token(), "PC-OPS");
        await d.Report(("x", "not.a.version"));
        var values = new Dictionary<string, (string[] Ops, string Value)>
        {
            ["text"] = (["equals", "notEquals", "contains", "notContains", "startsWith", "endsWith"], "a'b%"), ["number"] = (["equals", "notEquals", "less", "atMost", "greater", "atLeast"], "1.5"),
            ["version"] = (["equals", "notEquals", "less", "atMost", "greater", "atLeast", "startsWith"], "1.2"), ["bool"] = (["isTrue", "isFalse"], ""), ["date"] = (["withinDays", "olderThanDays"], "3")
        };
        foreach (var c in (await admin.GetFromJsonAsync<JsonElement>("/api/inventory-classes")).EnumerateArray())
            foreach (var f in c.GetProperty("fields").EnumerateArray())
                foreach (var op in values[f.GetProperty("type").GetString()!].Ops)
                    await Json(await admin.PostAsJsonAsync("/api/collections/test-query", new { match = "all", criteria = new[] { Has(c.GetProperty("id").GetString()!, true, [f.GetProperty("id").GetString()!, op, values[f.GetProperty("type").GetString()!].Value]) } }));
        await Json(await admin.PostAsJsonAsync("/api/collections/test-query", new { match = "any", criteria = new[] { Has("os", false, ["installedAt", "before", "2030-01-01"], ["lastBoot", "after", "2020-01-01"]) } }));
        foreach (var bad in new[] { Has("os", false, ["nope", "equals", "1"]), Has("pg_user", false, ["name", "equals", "1"]), Has("os", false, ["build", "equals", "1; drop table device"]), Has("os", false, ["build", "contains", "1"]), Has("os", false) })
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/collections/test-query", new { match = "all", criteria = new[] { bad } })).StatusCode);
    }

    [Fact]
    public async Task Hostile_inventory_cannot_break_queries()
    {
        using var admin = await site.SignIn();
        using var d = await FakeDevice.Enroll(site, await Token(), "PC-HOSTILE");
        await d.Client.SendInventory(new(new()
        {
            ["os"] = [new JsonObject { ["build"] = "abc", ["installedAt"] = "2026-99-99T00:00:00", ["name"] = "a\0b\ud800", ["evil"] = 1 }, 5, null],
            ["volume"] = [new JsonObject { ["sizeGB"] = 1e300 }], ["security"] = [new JsonObject { ["secureBoot"] = "yes" }], ["device"] = [new JsonObject { ["name"] = "fake" }], ["directoryGroup"] = [new JsonObject { ["name"] = "Domain Admins" }], ["unknown"] = []
        }));
        var id = await Id(admin, "/api/devices", "PC-HOSTILE");
        await using var db = await site.Sql();
        var kept = (await db.QueryAsync<string>("select class || ' ' || data::text from device_inventory where device_id = @id", new { id })).ToList();
        Assert.StartsWith("os {\"name\": \"ab", Assert.Single(kept));
        await Json(await admin.PostAsJsonAsync("/api/collections/test-query", new { match = "all", criteria = new[] { Has("os", false, ["build", "greater", "1"], ["installedAt", "olderThanDays", "1"]) } }));
    }

    [Fact]
    public async Task Run_now_reaches_a_waiting_agent_and_completes()
    {
        using var admin = await site.SignIn();
        using var d = await FakeDevice.Enroll(site, await Token(), "PC-NOW");
        await d.CheckIn();
        var id = await Id(admin, "/api/devices", "PC-NOW");
        var wait = d.Client.Wait();
        await Task.Delay(500);
        Assert.False(wait.IsCompleted);
        for (var i = 0; i < 2; i++) await Json(await admin.PostAsJsonAsync("/api/devices/actions", new { ids = new[] { id }, type = "inventory" })); // asking twice queues one
        Assert.True(await wait.WaitAsync(TimeSpan.FromSeconds(5)));
        var action = Assert.Single((await d.CheckIn()).Actions);
        Assert.Equal("inventory", action.Type);
        Assert.Empty((await d.CheckIn(action.Id)).Actions);
    }

    [Fact]
    public async Task Blocked_and_deleted_devices_lose_access()
    {
        using var admin = await site.SignIn();
        using var d = await FakeDevice.Enroll(site, await Token(), "PC-BLOCK");
        var ids = new[] { await Id(admin, "/api/devices", "PC-BLOCK") };
        await Json(await admin.PostAsJsonAsync("/api/devices/block", new { ids, blocked = true }));
        Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<SiteException>(() => d.CheckIn())).Status);
        await Json(await admin.PostAsJsonAsync("/api/devices/block", new { ids, blocked = false }));
        await d.CheckIn();
        await Json(await admin.PostAsJsonAsync("/api/devices/delete", new { ids }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Assert.ThrowsAsync<SiteException>(() => d.CheckIn())).Status);
    }

    [Fact]
    public async Task Enrolment_tokens_are_limited()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<SiteException>(() => FakeDevice.Enroll(site, "wrong", "NOPE-1"))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<SiteException>(async () => await FakeDevice.Enroll(site, await Token(expires: "-1 second"), "NOPE-2"))).Status);
        var once = await Token(uses: 1);
        (await FakeDevice.Enroll(site, once, "ONCE-1")).Dispose();
        Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<SiteException>(() => FakeDevice.Enroll(site, once, "ONCE-2"))).Status);
    }

    [Fact]
    public async Task Another_computer_cannot_take_over_a_device()
    {
        using var admin = await site.SignIn();
        const string hardware = "4c4c4544-0000-1000-8000-000000000001";
        using var first = await FakeDevice.Enroll(site, await Token(), "PC-REAL", hardware);
        var plain = await Token(uses: 1);
        Assert.Equal(HttpStatusCode.Conflict, (await Assert.ThrowsAsync<SiteException>(() => FakeDevice.Enroll(site, plain, "PC-FAKE", hardware.ToUpperInvariant()))).Status);
        (await FakeDevice.Enroll(site, plain, "PC-OTHER")).Dispose(); // a refused attempt does not use up the token
        using var again = await FakeDevice.Enroll(site, await Token(replace: true), "PC-REAL", hardware);
        Assert.Equal(first.Enrolled.DeviceId, again.Enrolled.DeviceId);
        await again.CheckIn();
        await Assert.ThrowsAsync<SiteException>(() => first.CheckIn());
    }

    [Fact]
    public async Task Device_api_needs_a_certificate_from_this_site()
    {
        using var ca = await SiteClient.FetchAuthority("localhost", site.Port, site.Authority);
        await Assert.ThrowsAsync<CryptographicException>(() => SiteClient.FetchAuthority("localhost", site.Port, new string('0', 64)));
        using (var none = new SiteClient("localhost", site.Port, ca)) Assert.Equal(HttpStatusCode.Unauthorized, (await Assert.ThrowsAsync<SiteException>(() => none.Wait())).Status);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var self = new CertificateRequest("CN=OpenSite", key, HashAlgorithmName.SHA256);
        self.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(Trust.ClientAuth)], false));
        using var forged = self.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        using (var fake = new SiteClient("localhost", site.Port, ca, FakeDevice.WithKey(forged.RawData, key))) await Assert.ThrowsAnyAsync<Exception>(() => fake.Wait());
        // An agent must refuse a server whose certificate comes from somewhere else
        using (var wrong = new SiteClient("localhost", site.Port, forged)) await Assert.ThrowsAsync<HttpRequestException>(() => wrong.Wait());
        // A browser connection never carries a device certificate, so /mp is closed to it
        using var web = site.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await web.GetAsync("/mp/wait")).StatusCode);
    }

    [Fact]
    public async Task Policies_cannot_be_replayed_redirected_or_altered()
    {
        using var d = await FakeDevice.Enroll(site, await Token(), "PC-POLICY");
        var signed = await d.Client.CheckIn(new("0123456789abcdef", "0.1.0", d.Name, null, null, [], []));
        Trust.Open(signed, d.Authority, d.Enrolled.DeviceId, "0123456789abcdef");
        Assert.Throws<CryptographicException>(() => Trust.Open(signed, d.Authority, d.Enrolled.DeviceId, "another nonce 123"));
        Assert.Throws<CryptographicException>(() => Trust.Open(signed, d.Authority, Guid.NewGuid(), "0123456789abcdef"));
        var changed = signed with { Payload = [.. signed.Payload] };
        changed.Payload[^2] ^= 1;
        Assert.Throws<CryptographicException>(() => Trust.Open(changed, d.Authority, d.Enrolled.DeviceId, "0123456789abcdef"));
        // A device's own certificate comes from the same authority but may not sign policies
        var own = signed with { Certificate = d.Enrolled.Certificate, Signature = d.Key.SignData([.. "opensite-policy-v1\n"u8, .. signed.Payload], HashAlgorithmName.SHA256) };
        Assert.Throws<CryptographicException>(() => Trust.Open(own, d.Authority, d.Enrolled.DeviceId, "0123456789abcdef"));
    }

    [Fact]
    public async Task Certificate_renewal_keeps_the_key_and_the_device()
    {
        using var d = await FakeDevice.Enroll(site, await Token(), "PC-RENEW");
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await Assert.ThrowsAsync<SiteException>(() => d.Client.Renew(new(FakeDevice.Csr(other))));
        var renewed = await d.Client.Renew(new(FakeDevice.Csr(d.Key)));
        using var c = new SiteClient("localhost", site.Port, d.Authority, FakeDevice.WithKey(renewed.Certificate, d.Key));
        var policy = Trust.Open(await c.CheckIn(new("0123456789abcdef", "0.1.0", d.Name, null, null, [], [])), d.Authority, d.Enrolled.DeviceId, "0123456789abcdef");
        Assert.Equal(d.Enrolled.DeviceId, policy.DeviceId);
        await d.CheckIn(); // the old one still works in case the new one never arrived
    }

    [Fact]
    public async Task Device_changes_need_permission_and_are_audited()
    {
        using var admin = await site.SignIn();
        var role = (await Json(await admin.PostAsJsonAsync("/api/roles", new { name = "Device viewer", permissions = new[] { "device.read" } }))).GetProperty("id").GetInt32();
        await Json(await admin.PostAsJsonAsync("/api/admin-users", new { userName = "devview", enabled = true, roleIds = new[] { role }, password = "temporary pass 12" }));
        using var v = await site.SignIn("devview", "temporary pass 12");
        await Json(await v.PostAsJsonAsync("/api/me/password", new { current = "temporary pass 12", @new = "final passphrase 34" }));
        Assert.Equal(HttpStatusCode.OK, (await v.GetAsync("/api/devices")).StatusCode);
        foreach (var path in new[] { "devices/actions", "devices/block", "devices/delete", "collections", "install-commands", "directories", "directories/test" })
            Assert.Equal(HttpStatusCode.Forbidden, (await v.PostAsJsonAsync("/api/" + path, new { })).StatusCode);
        await Collection(admin, "Audited", await Id(admin, "/api/collections", "All Systems"));
        Assert.Contains("Audited", await admin.GetStringAsync("/api/audit"));
    }
}
