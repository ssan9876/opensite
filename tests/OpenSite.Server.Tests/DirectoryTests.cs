using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Xunit;

namespace OpenSite.Server.Tests;

/// <summary>Needs the Samba domain from tests/lab/samba-ad.sh. Set OPENSITE_TEST_AD to the command that runs samba-tool against it.</summary>
public sealed class DirectoryFactAttribute : FactAttribute
{
    public static readonly string? Tool = Environment.GetEnvironmentVariable("OPENSITE_TEST_AD");
    public DirectoryFactAttribute() { if (string.IsNullOrEmpty(Tool)) Skip = "OPENSITE_TEST_AD is not set."; }
}

public sealed class DirectoryTests(SiteFixture site) : IClassFixture<SiteFixture>
{
    const string Password = "Lab-only-Passw0rd";
    static async Task<JsonElement> Json(HttpResponseMessage r) { var t = await r.Content.ReadAsStringAsync(); Assert.True(r.IsSuccessStatusCode, t); return JsonDocument.Parse(t.Length > 0 ? t : "{}").RootElement; }
    static object Input(string fingerprint = "", string? password = Password, string security = "ldaps", int port = 636, string server = "localhost") =>
        new { server, port, security, fingerprint, bindUser = "svc-opensite@lab.test", bindPassword = password, findComputers = true, findUsers = true, signIn = true, syncMinutes = 60 };
    static void Samba(params string[] args)
    {
        var tool = DirectoryFactAttribute.Tool!.Split(' ');
        using var p = Process.Start(new ProcessStartInfo(tool[0], tool[1..].Concat(args)) { UseShellExecute = false })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [DirectoryFact]
    public async Task Discovery_and_sign_in_follow_the_directory()
    {
        DirectoryLink.PageSize = 2; // makes even this small domain need several pages
        using var admin = await site.SignIn();
        async Task<List<JsonElement>> Get(string path) => (await admin.GetFromJsonAsync<JsonElement>("/api/" + path)).EnumerateArray().ToList();
        string S(JsonElement e, string p) => e.GetProperty(p).ToString();

        // An unknown certificate is reported, never silently accepted
        var refused = await admin.PostAsJsonAsync("/api/directories/test", Input());
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var print = (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("untrusted").GetProperty("fingerprint").GetString()!;
        Assert.Contains("untrusted", await (await admin.PostAsJsonAsync("/api/directories/test", Input(new string('0', 64)))).Content.ReadAsStringAsync());
        Assert.Contains("refused the user name", await (await admin.PostAsJsonAsync("/api/directories/test", Input(print, "wrong"))).Content.ReadAsStringAsync());
        Assert.Equal("LABTEST", S(await Json(await admin.PostAsJsonAsync("/api/directories/test", Input(print, security: "starttls", port: 389))), "netbiosName"));

        // This agent enrolled first, so discovery must attach to it instead of adding a second LABPC01
        var token = Guid.NewGuid().ToString("N");
        await using (var db = await site.Sql()) await db.ExecuteAsync("insert into enrollment_token (name, token_hash, created_by, expires_at) values ('t', @h, 't', now() + interval '1 day')", new { h = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)) });
        using var agent = await FakeDevice.Enroll(site, token, "LABPC01", domain: "lab.test");
        var id = (await Json(await admin.PostAsJsonAsync("/api/directories", Input(print)))).GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/directories", Input(print))).StatusCode);
        var dir = Assert.Single(await Get("directories"));
        Assert.Equal(("OK", ""), (S(dir, "status"), S(dir, "lastError")));
        Assert.DoesNotContain(Password, dir.ToString());
        var devices = await Get("devices");
        Assert.Equal("True", S(Assert.Single(devices, d => S(d, "name") == "LABPC01"), "inDirectory"));
        Assert.Equal("No agent", S(Assert.Single(devices, d => S(d, "name") == "LABPC02"), "status"));
        // And the other order: LABPC02 was discovered first and is adopted when its agent enrols
        using (await FakeDevice.Enroll(site, token, "labpc02", domain: "LAB.TEST")) Assert.Single(await Get("devices"), d => S(d, "name").Equals("labpc02", StringComparison.OrdinalIgnoreCase));
        var test = await Json(await admin.PostAsJsonAsync("/api/collections/test-query", new { match = "all", criteria = new object[] {
            new { @class = "directory", not = false, tests = new[] { new { field = "ou", op = "equals", value = "Lab/PCs" }, new { field = "description", op = "contains", value = "front" } } },
            new { @class = "directoryGroup", not = false, tests = new[] { new { field = "name", op = "equals", value = "Kiosk PCs" } } } } }));
        Assert.Equal("[\"LABPC01\"]", test.GetProperty("names").ToString());

        // Saved password must not be sent to a different server
        Assert.Contains("password again", await (await admin.PutAsJsonAsync($"/api/directories/{id}", Input(print, null, server: "127.0.0.1"))).Content.ReadAsStringAsync());
        await Json(await admin.PutAsJsonAsync($"/api/directories/{id}", Input(print, null)));

        // Console access for a directory user
        var alice = Assert.Single(await Get("users"), u => S(u, "userName") == @"LABTEST\alice");
        Assert.Equal(("Alice Example", "IT", "Lab/Staff"), (S(alice, "displayName"), S(alice, "department"), S(alice, "ou")));
        Assert.Equal(HttpStatusCode.Unauthorized, (await site.Client().PostAsJsonAsync("/api/login", new { userName = @"LABTEST\alice", password = Password })).StatusCode); // no access given yet
        var role = (await Get("roles")).Single(r => S(r, "name") == "Full Administrator").GetProperty("id").GetInt32();
        var user = (await Json(await admin.PostAsJsonAsync("/api/admin-users", new { directoryUserId = alice.GetProperty("id").GetInt32(), enabled = true, roleIds = new[] { role } }))).GetProperty("id").GetInt32();
        using var a = await site.SignIn("alice@lab.test", Password);
        (await site.SignIn(@"labtest\ALICE", Password)).Dispose();
        foreach (var bad in new[] { "wrong", " " }) Assert.Equal(HttpStatusCode.Unauthorized, (await site.Client().PostAsJsonAsync("/api/login", new { userName = @"LABTEST\alice", password = bad })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/admin-users/{user}/password", new { password = "something long 12" })).StatusCode);
        // A directory administrator does not count as the last administrator, because the domain may be unreachable
        var me = (await Get("admin-users")).Single(u => S(u, "userName") == "admin").GetProperty("id").GetInt32();
        Assert.Contains("local account", await (await a.DeleteAsync($"/api/admin-users/{me}")).Content.ReadAsStringAsync());

        try
        {
            Samba("user", "disable", "alice");
            Assert.Equal(HttpStatusCode.Unauthorized, (await site.Client().PostAsJsonAsync("/api/login", new { userName = @"LABTEST\alice", password = Password })).StatusCode);
            await Json(await admin.PostAsync($"/api/directories/{id}/sync", null));
            Assert.Equal(HttpStatusCode.Unauthorized, (await a.GetAsync("/api/me")).StatusCode); // the open session ended too
        }
        finally { Samba("user", "enable", "alice"); }

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.DeleteAsync($"/api/directories/{id}")).StatusCode);
        await Json(await admin.DeleteAsync($"/api/admin-users/{user}"));
        await Groups(admin, id, role);
        await Json(await admin.DeleteAsync($"/api/directories/{id}"));
        Assert.Empty(await Get("users"));
        Assert.Equal(2, (await Get("devices")).Count); // devices with an agent stay
    }

    /// <summary>bob is in "Console Night", which is in "Console Admins". Only the outer group gets access.</summary>
    async Task Groups(HttpClient admin, int domain, int fullRole)
    {
        async Task<List<JsonElement>> Get(string path) => (await admin.GetFromJsonAsync<JsonElement>("/api/" + path)).EnumerateArray().ToList();
        Task<HttpResponseMessage> Login(string name, string password = Password) => site.Client().PostAsJsonAsync("/api/login", new { userName = name, password });
        string S(JsonElement e, string p) => e.GetProperty(p).ToString();
        Samba("group", "add", "Console Admins"); Samba("group", "add", "Console Night");
        try
        {
            Samba("group", "addmembers", "Console Admins", "Console Night"); Samba("group", "addmembers", "Console Night", "bob");
            Assert.Equal(HttpStatusCode.Unauthorized, (await Login(@"LABTEST\bob")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync($"/api/directories/{domain}/groups?find=c")).StatusCode);
            Assert.Empty(await Get($"directories/{domain}/groups?find=*)(cn"));
            var groups = await Get($"directories/{domain}/groups?find=console");
            Assert.Equal([@"LABTEST\Console Admins", @"LABTEST\Console Night"], groups.Select(g => S(g, "name")));
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin-groups", new { directoryId = domain, guid = Guid.NewGuid(), roleIds = new[] { fullRole } })).StatusCode);
            var body = new { directoryId = domain, guid = groups[0].GetProperty("guid").GetGuid(), roleIds = new[] { fullRole } };
            var group = (await Json(await admin.PostAsJsonAsync("/api/admin-groups", body))).GetProperty("id").GetInt32();
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/admin-groups", body)).StatusCode);

            foreach (var no in new[] { @"LABTEST\alice", @"LABTEST\*", @"LABTEST\", @"OTHER\bob" }) Assert.Equal(HttpStatusCode.Unauthorized, (await Login(no)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Login(@"LABTEST\bob", "wrong")).StatusCode);
            using var bob = await site.SignIn("bob@lab.test", Password);
            var me = await bob.GetFromJsonAsync<JsonElement>("/api/me");
            Assert.Equal((@"[""*""]", @"[""LABTEST\\Console Admins""]"), (S(me, "permissions"), S(me, "roles")));
            var row = (await Get("admin-users")).Single(u => S(u, "userName") == @"LABTEST\bob");
            Assert.Equal("Active Directory group", S(row, "source"));
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/admin-users/{S(row, "id")}", new { enabled = true, roleIds = new[] { fullRole } })).StatusCode);

            // Changing the group's access counts at once, for people who are signed in as well
            var reader = (await Get("roles")).Single(r => S(r, "name") == "Read-only Analyst").GetProperty("id").GetInt32();
            await Json(await admin.PutAsJsonAsync($"/api/admin-groups/{group}", new { roleIds = new[] { reader } }));
            Assert.Equal(HttpStatusCode.Forbidden, (await bob.PostAsJsonAsync("/api/roles", new { name = "x", permissions = new[] { "site.read" } })).StatusCode);

            // Leaving the group ends the session at the next check
            await using var db = await site.Sql();
            var pki = new Pki(site.Data);
            await GroupAccess.Recheck(db, pki, 0);
            Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync("/api/me")).StatusCode);
            Samba("group", "removemembers", "Console Night", "bob");
            Assert.Equal(HttpStatusCode.Unauthorized, (await Login(@"LABTEST\bob")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await bob.GetAsync("/api/me")).StatusCode);
            Samba("group", "addmembers", "Console Night", "bob");
            using var again = await site.SignIn(@"LABTEST\bob", Password);
            Samba("group", "removemembers", "Console Night", "bob");
            await GroupAccess.Recheck(db, pki, 0);
            Assert.Equal(HttpStatusCode.Unauthorized, (await again.GetAsync("/api/me")).StatusCode);

            // An entry of one's own replaces the group's access, also to keep someone out
            Samba("group", "addmembers", "Console Night", "bob");
            (await site.SignIn(@"LABTEST\bob", Password)).Dispose();
            var person = (await Get("users")).Single(u => S(u, "userName") == @"LABTEST\bob").GetProperty("id").GetInt32();
            var own = (await Json(await admin.PostAsJsonAsync("/api/admin-users", new { directoryUserId = person, enabled = true, roleIds = new[] { reader } }))).GetProperty("id").GetInt32();
            await Json(await admin.PutAsJsonAsync($"/api/admin-users/{own}", new { enabled = false, roleIds = new[] { reader } }));
            Assert.Equal(HttpStatusCode.Unauthorized, (await Login(@"LABTEST\bob")).StatusCode);
            await Json(await admin.DeleteAsync($"/api/admin-users/{own}"));

            using var last = await site.SignIn(@"LABTEST\bob", Password);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.DeleteAsync($"/api/directories/{domain}")).StatusCode);
            await Json(await admin.DeleteAsync($"/api/admin-groups/{group}"));
            Assert.Equal(HttpStatusCode.Unauthorized, (await last.GetAsync("/api/me")).StatusCode);
            Assert.DoesNotContain(await Get("admin-users"), u => S(u, "userName") == @"LABTEST\bob");
        }
        finally { Samba("group", "delete", "Console Night"); Samba("group", "delete", "Console Admins"); }
    }
}
