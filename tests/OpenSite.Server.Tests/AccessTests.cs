using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using OpenSite.Server.Api;
using Xunit;

namespace OpenSite.Server.Tests;

public sealed class AccessRuleTests
{
    [Theory]
    [InlineData("192.168.1.7", "192.168.1.7/32")]
    [InlineData(" 192.168.1.7/24 ", "192.168.1.0/24")]
    [InlineData("10.200.3.4/9", "10.128.0.0/9")]
    [InlineData("0.0.0.0/0", "0.0.0.0/0")]
    [InlineData("fd00:1:2::5/48", "fd00:1:2::/48")]
    [InlineData("192.168.1", null)]
    [InlineData("192.168.1.0/33", null)]
    [InlineData("192.168.1.0/-1", null)]
    [InlineData("1.2.3.4/8/8", null)]
    [InlineData("pc1", null)]
    public void Networks_are_normalised(string text, string? expected) => Assert.Equal(expected, ConsoleAccess.Network(text));

    [Fact]
    public void Addresses_are_matched()
    {
        bool Match(string from, params string[] nets) => ConsoleAccess.Matches(nets, IPAddress.Parse(from));
        Assert.True(Match("8.8.8.8"));
        Assert.True(Match("192.168.1.9", "10.0.0.0/8", "192.168.1.0/24"));
        Assert.True(Match("::ffff:192.168.1.9", "192.168.1.0/24"));
        Assert.False(Match("192.168.2.9", "192.168.1.0/24"));
        Assert.False(Match("::ffff:192.168.2.9", "192.168.1.0/24"));
        Assert.True(Match("127.0.0.1", "192.168.1.0/24"));
        Assert.False(ConsoleAccess.Matches(["10.0.0.0/8"], null));
    }

    [Fact]
    public void Several_groups_never_add_up_to_more_than_one_of_them_allows()
    {
        // Same limit: the roles add up
        var same = GroupAccess.Combine([(["a"], [1, 2]), (["b"], [2, 1])]);
        Assert.Equal(["a", "b"], same.Permissions); Assert.Equal([1, 2], same.Scope);
        // Full rights in one collection and reading everywhere must not become full rights everywhere
        var mixed = GroupAccess.Combine([(["*"], [1]), (["read"], [])]);
        Assert.Equal(["read"], mixed.Permissions); Assert.Empty(mixed.Scope);
        var apart = GroupAccess.Combine([(["read", "deploy"], [1]), (["read"], [2])]);
        Assert.Equal(["read"], apart.Permissions); Assert.Equal([1, 2], apart.Scope.Order());
        Assert.Empty(GroupAccess.Combine([]).Permissions);
    }
}

public sealed class AccessTests(SiteFixture site) : IClassFixture<SiteFixture>
{
    static async Task<object> Proof(HttpClient c, ECDsa key, string name = "PC1 (seth)", string prefix = ConsoleAccess.Prefix)
    {
        var challenge = (await c.GetFromJsonAsync<JsonElement>("/api/console/challenge")).GetProperty("challenge").GetString()!;
        return new { name, key = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), challenge, signature = Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(prefix + challenge), HashAlgorithmName.SHA256)) };
    }
    async Task<(HttpClient Client, HttpResponseMessage Answer)> Desktop(ECDsa key, string password = SiteFixture.AdminPassword)
    {
        var c = site.Client();
        return (c, await c.PostAsJsonAsync("/api/login", new { userName = "admin", password, console = await Proof(c, key) }));
    }
    static async Task Refused(HttpResponseMessage r, HttpStatusCode status, string text) { var t = await r.Content.ReadAsStringAsync(); Assert.True(status == r.StatusCode, t); Assert.Contains(text, t); }
    static async Task Ok(HttpResponseMessage r) => Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
    static async Task<JsonElement[]> Consoles(HttpClient c) => (await c.GetFromJsonAsync<JsonElement>("/api/consoles")).EnumerateArray().ToArray();

    [Fact]
    public async Task Only_approved_consoles_can_sign_in_when_browsers_are_off()
    {
        using var browser = await site.SignIn();
        using ECDsa first = ECDsa.Create(ECCurve.NamedCurves.nistP256), second = ECDsa.Create(ECCurve.NamedCurves.nistP256), wrong = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        // A browser cannot turn this on, nor can a console that nobody approved
        await Refused(await browser.PutAsJsonAsync("/api/console-access", new { approvedOnly = true }), HttpStatusCode.BadRequest, "approved OpenSite Console app");
        var (one, answer) = await Desktop(first);
        await Ok(answer);
        await Refused(await one.PutAsJsonAsync("/api/console-access", new { approvedOnly = true }), HttpStatusCode.BadRequest, "approved OpenSite Console app");

        // A signature by another key, over other text, or over an invented challenge proves nothing
        var c = site.Client();
        var real = JsonSerializer.SerializeToElement(await Proof(c, first));
        var forged = JsonSerializer.SerializeToElement(await Proof(c, wrong));
        async Task<HttpResponseMessage> With(object console) => await c.PostAsJsonAsync("/api/login", new { userName = "admin", password = SiteFixture.AdminPassword, console });
        await Refused(await With(new { name = "x", key = real.GetProperty("key"), challenge = forged.GetProperty("challenge"), signature = forged.GetProperty("signature") }), HttpStatusCode.BadRequest, "could not prove");
        await Refused(await With(await Proof(c, first, prefix: "")), HttpStatusCode.BadRequest, "could not prove");
        var invented = Convert.ToBase64String(new byte[56]);
        await Refused(await With(new { name = "x", key = real.GetProperty("key"), challenge = invented, signature = Convert.ToBase64String(first.SignData(Encoding.UTF8.GetBytes(ConsoleAccess.Prefix + invented), HashAlgorithmName.SHA256)) }), HttpStatusCode.BadRequest, "could not prove");
        await Refused(await With(new { name = "x", key = "AAAA", challenge = real.GetProperty("challenge"), signature = "!" }), HttpStatusCode.BadRequest, "could not prove");

        var row = Assert.Single(await Consoles(one));
        Assert.Equal(("Waiting", "PC1 (seth)", true), (row.GetProperty("status").GetString(), row.GetProperty("name").GetString(), row.GetProperty("current").GetBoolean()));
        var id = row.GetProperty("id").GetInt32();
        await Ok(await browser.PutAsJsonAsync($"/api/consoles/{id}", new { approved = true }));
        await Ok(await one.PutAsJsonAsync("/api/console-access", new { approvedOnly = true }));
        try
        {
            // The browser's open session ends, and it gets the same answer whether the password is right or not
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/me")).StatusCode);
            foreach (var p in new[] { SiteFixture.AdminPassword, "wrong" }) await Refused(await site.Client().PostAsJsonAsync("/api/login", new { userName = "admin", password = p }), HttpStatusCode.Forbidden, "web browsers");
            // An unknown console is only remembered after a correct password, and then waits
            await Refused((await Desktop(second, "wrong")).Answer, HttpStatusCode.Unauthorized, "not correct");
            Assert.Single(await Consoles(one));
            await Refused((await Desktop(second)).Answer, HttpStatusCode.Forbidden, "waiting for approval");
            var other = Assert.Single(await Consoles(one), x => !x.GetProperty("approved").GetBoolean()).GetProperty("id").GetInt32();
            await Ok(await one.PutAsJsonAsync($"/api/consoles/{other}", new { approved = true }));
            var (two, in2) = await Desktop(second);
            await Ok(in2);

            // Nobody can lock themselves out
            await Refused(await one.PutAsJsonAsync($"/api/consoles/{id}", new { approved = false }), HttpStatusCode.BadRequest, "you are using");
            await Refused(await one.DeleteAsync($"/api/consoles/{id}"), HttpStatusCode.BadRequest, "you are using");
            await Ok(await one.PutAsJsonAsync($"/api/consoles/{other}", new { approved = false }));
            Assert.Equal(HttpStatusCode.Unauthorized, (await two.GetAsync("/api/me")).StatusCode);
            await Ok(await one.DeleteAsync($"/api/consoles/{other}"));

            // Agents and computers that start from the network are not affected
            Assert.Equal(HttpStatusCode.BadRequest, (await site.Client().PostAsJsonAsync("/mp/osd/offers", new { })).StatusCode);
        }
        finally { await Ok(await one.PutAsJsonAsync("/api/console-access", new { approvedOnly = false })); }
        (await site.SignIn()).Dispose();
    }

    [Fact]
    public async Task Addresses_can_be_limited_but_not_to_others_only()
    {
        using var admin = await site.SignIn();
        await Refused(await admin.PutAsJsonAsync("/api/console-access", new { approvedOnly = false, networks = new[] { "lan" } }), HttpStatusCode.BadRequest, "is not an address");
        // The tests come from the server itself, which is always allowed
        await Ok(await admin.PutAsJsonAsync("/api/console-access", new { approvedOnly = false, networks = new[] { "10.9.8.7/24", "10.9.8.0/24" } }));
        Assert.Equal("[\"10.9.8.0/24\"]", (await admin.GetFromJsonAsync<JsonElement>("/api/console-access")).GetProperty("networks").ToString());
        await using var db = await site.Sql();
        Assert.False(await ConsoleAccess.AddressAllowed(db, IPAddress.Parse("::ffff:10.9.9.1")));
        Assert.True(await ConsoleAccess.AddressAllowed(db, IPAddress.Parse("::ffff:10.9.8.1")));
        await Ok(await admin.PutAsJsonAsync("/api/console-access", new { approvedOnly = false }));
        Assert.True(await db.ExecuteScalarAsync<bool>("select console_networks = '{}' from site"));
    }
}
