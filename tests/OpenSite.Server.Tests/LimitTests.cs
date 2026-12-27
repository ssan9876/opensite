using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Xunit;

namespace OpenSite.Server.Tests;

/// <summary>Administrators who are limited to collections, and collections of users.</summary>
public sealed class LimitTests(SiteFixture site) : IClassFixture<SiteFixture>
{
    static async Task<int> Id(Task<HttpResponseMessage> r) => (await ContentTests.Json(await r)).GetProperty("id").GetInt32();
    static async Task<string[]> Names(HttpClient c, string path, string field = "name") => (await c.GetFromJsonAsync<JsonElement>(path)).EnumerateArray().Select(x => x.GetProperty(field).GetString()!).ToArray();
    static async Task Status(HttpStatusCode code, Task<HttpResponseMessage> call) { var r = await call; Assert.True(code == r.StatusCode, $"{code} expected, got {r.StatusCode}: {await r.Content.ReadAsStringAsync()}"); }

    async Task<(HttpClient Client, int Id)> Limited(HttpClient admin, string name, string role, params int[] collections)
    {
        const string temp = "temporary pass 12", final = "final passphrase 34";
        var roleId = (await admin.GetFromJsonAsync<JsonElement>("/api/roles")).EnumerateArray().Single(r => r.GetProperty("name").GetString() == role).GetProperty("id").GetInt32();
        var id = await Id(admin.PostAsJsonAsync("/api/admin-users", new { userName = name, enabled = true, roleIds = new[] { roleId }, password = temp, collectionIds = collections }));
        var c = await site.SignIn(name, temp);
        (await c.PostAsJsonAsync("/api/me/password", new { current = temp, @new = final })).EnsureSuccessStatusCode();
        return (c, id);
    }

    [Fact]
    public async Task A_limited_administrator_sees_and_changes_only_own_computers()
    {
        using var admin = await site.SignIn();
        await using var db = await site.Sql();
        using var mine = await TestPc.Create(site, admin, "LIM-MINE");
        using var other = await TestPc.Create(site, admin, "LIM-OTHER");
        var all = await db.ExecuteScalarAsync<int>("select id from collection where built_in and not unknown and not users");
        var people = await db.ExecuteScalarAsync<int>("select id from collection where users");
        Task<int> Collection(HttpClient c, string name, int limiting, params object[] rules) => Id(c.PostAsJsonAsync("/api/collections", new { name, limitingId = limiting, rules }));
        object Has(TestPc pc) => new { kind = "direct", deviceId = pc.Id };
        var root = await Collection(admin, "Branch", all, Has(mine));
        var outside = await Collection(admin, "Head office", all, Has(other));
        var app = await Id(admin.PostAsJsonAsync("/api/applications", new { name = "Tool", version = "1", types = new[] { new { name = "t", install = "x", detection = new[] { new { kind = "file", path = "x", test = "exists" } } } } }));
        object Deploy(int c) => new { appId = app, collectionId = c, required = false };
        var foreign = await Id(admin.PostAsJsonAsync("/api/deployments", Deploy(outside)));

        await Status(HttpStatusCode.BadRequest, admin.PostAsJsonAsync("/api/admin-users", new { userName = "bad", enabled = true, roleIds = new[] { 1 }, password = "temporary pass 12", collectionIds = new[] { people } }));
        var (user, userId) = await Limited(admin, "branch", "Full Administrator", root);
        using var _ = user;

        var me = await user.GetFromJsonAsync<JsonElement>("/api/me");
        Assert.Equal("Branch", Assert.Single(me.GetProperty("limits").EnumerateArray()).GetString());
        Assert.DoesNotContain("*", me.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(["LIM-MINE"], await Names(user, "/api/devices"));
        Assert.Equal(["Branch"], await Names(user, "/api/collections"));
        Assert.Empty(await Names(user, "/api/deployments"));

        // Reading
        foreach (var path in new[] { $"/api/devices/{other.Id}/inventory", $"/api/devices/{other.Id}/deployments", $"/api/devices/{other.Id}/variables", $"/api/collections/{outside}/members", $"/api/collections/{outside}/rules", $"/api/collections/{all}/members", $"/api/deployments/{foreign}/devices", $"/api/osd-impact/{outside}",
            "/api/users", "/api/status-messages", "/api/audit", "/api/admin-users", "/api/install-commands", "/api/directories", "/api/remote-installs", "/api/sources", "/api/content-settings", $"/api/collections/{people}/users" }) await Status(HttpStatusCode.Forbidden, user.GetAsync(path));
        foreach (var path in new[] { $"/api/devices/{mine.Id}/inventory", $"/api/devices/{mine.Id}/deployments", $"/api/collections/{root}/members", "/api/applications", "/api/task-sequences", "/api/distribution-points", "/api/osd-runs", "/api/client-settings" }) await Status(HttpStatusCode.OK, user.GetAsync(path));
        var query = await (await user.PostAsJsonAsync("/api/collections/test-query", new { match = "all", criteria = new[] { new { @class = "device", not = false, tests = new[] { new { field = "name", op = "startsWith", value = "LIM-" } } } } })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, query.GetProperty("count").GetInt32());

        // Changing
        await Status(HttpStatusCode.Forbidden, user.PostAsJsonAsync("/api/devices/actions", new { ids = new[] { mine.Id, other.Id }, type = "policy" }));
        await Status(HttpStatusCode.OK, user.PostAsJsonAsync("/api/devices/actions", new { ids = new[] { mine.Id }, type = "policy" }));
        await Status(HttpStatusCode.Forbidden, user.PostAsJsonAsync("/api/devices/block", new { ids = new[] { other.Id }, blocked = true }));
        await Status(HttpStatusCode.Forbidden, user.PostAsJsonAsync("/api/devices/delete", new { ids = new[] { other.Id } }));
        await Status(HttpStatusCode.Forbidden, user.PostAsJsonAsync("/api/devices/import", new { name = "NEW", mac = "525400000001" }));
        await Status(HttpStatusCode.Forbidden, user.PutAsJsonAsync($"/api/collections/{root}", new { name = "Branch", limitingId = all, rules = new[] { Has(mine), Has(other) } })); // would widen the own limit
        await Status(HttpStatusCode.Forbidden, user.DeleteAsync($"/api/collections/{root}"));
        await Status(HttpStatusCode.Forbidden, user.PostAsJsonAsync($"/api/collections/{root}/devices", new { ids = new[] { other.Id } }));
        await Status(HttpStatusCode.Forbidden, user.PostAsJsonAsync("/api/collections", new { name = "Escape", limitingId = all }));
        await Status(HttpStatusCode.Forbidden, user.PostAsJsonAsync("/api/collections", new { name = "Escape", limitingId = root, rules = new[] { new { kind = "include", otherId = outside } } }));
        await Status(HttpStatusCode.Forbidden, user.PostAsJsonAsync("/api/collections", new { name = "Escape", limitingId = root, rules = new[] { Has(other) } }));
        var below = await Collection(user, "Branch desks", root, Has(mine));
        await Status(HttpStatusCode.Forbidden, user.PutAsJsonAsync($"/api/collections/{below}", new { name = "Branch desks", limitingId = all }));
        await Status(HttpStatusCode.Forbidden, user.PostAsJsonAsync("/api/deployments", Deploy(outside)));
        await Status(HttpStatusCode.Forbidden, user.PostAsJsonAsync("/api/osd-deployments", new { sequenceId = 1, collectionId = outside, required = false }));
        await Status(HttpStatusCode.Forbidden, user.PutAsJsonAsync($"/api/deployments/{foreign}", Deploy(outside)));
        await Status(HttpStatusCode.Forbidden, user.PostAsync($"/api/deployments/{foreign}/run-again", null));
        await Status(HttpStatusCode.Forbidden, user.DeleteAsync($"/api/deployments/{foreign}"));
        var own = await Id(user.PostAsJsonAsync("/api/deployments", Deploy(below)));
        Assert.Single(await Names(user, "/api/deployments"));
        await Status(HttpStatusCode.NoContent, user.DeleteAsync($"/api/deployments/{own}"));
        await db.ExecuteAsync("update collection set protected = true where id = @below", new { below });
        await Status(HttpStatusCode.Forbidden, user.DeleteAsync($"/api/collections/{below}"));
        await Status(HttpStatusCode.Forbidden, user.PutAsJsonAsync($"/api/collections/{below}/protected", new { @protected = false }));

        // A collection that limits somebody stays, and the last administrator cannot become limited
        await Status(HttpStatusCode.Conflict, admin.DeleteAsync($"/api/collections/{await Alone()}"));
        var first = await db.QuerySingleAsync<(int Id, int Role)>("select u.id, r.role_id from admin_user u join admin_user_role r on r.user_id = u.id where u.user_name = 'admin'");
        await Status(HttpStatusCode.BadRequest, admin.PutAsJsonAsync($"/api/admin-users/{first.Id}", new { enabled = true, roleIds = new[] { first.Role }, collectionIds = new[] { root } }));
        // Without the list the limit stays; with an empty list it goes, at once
        await Status(HttpStatusCode.NoContent, admin.PutAsJsonAsync($"/api/admin-users/{userId}", new { enabled = true, roleIds = new[] { first.Role } }));
        await Status(HttpStatusCode.Forbidden, user.GetAsync("/api/audit"));
        await Status(HttpStatusCode.NoContent, admin.PutAsJsonAsync($"/api/admin-users/{userId}", new { enabled = true, roleIds = new[] { first.Role }, collectionIds = Array.Empty<int>() }));
        await Status(HttpStatusCode.OK, user.GetAsync("/api/audit"));

        async Task<int> Alone() { var x = await Collection(admin, "Alone", all); (await Limited(admin, "alone", "Asset Manager", x)).Client.Dispose(); return x; }
    }

    [Fact]
    public async Task Software_for_users_follows_them_to_the_computer()
    {
        using var admin = await site.SignIn();
        await using var db = await site.Sql();
        var directory = await db.ExecuteScalarAsync<int>("insert into directory (server, port, security, dns_name, netbios_name, base_dn, bind_user, bind_password) values ('dc', 636, 'ldaps', 'lab.example', 'LAB', 'DC=lab', 'x', '\\x00') returning id");
        Task<int> Person(string name, bool enabled, params string[] groups) => db.ExecuteScalarAsync<int>("insert into directory_user (directory_id, ad_guid, user_name, enabled, groups, department) values (@directory, gen_random_uuid(), @name, @enabled, @groups, 'Sales') returning id", new { directory, name, enabled, groups });
        await Person("Someone", true, "Editors"); // the test computers report LAB\someone
        var second = await Person("second", true);
        await Person("gone", false, "Editors");
        using var pc = await TestPc.Create(site, admin, "USR-1");
        var people = await db.ExecuteScalarAsync<int>("select id from collection where users");
        var all = await db.ExecuteScalarAsync<int>("select id from collection where built_in and not unknown and not users");
        object Query(string cls, string field, string value) => new { kind = "query", name = "q", query = new { match = "all", criteria = new[] { new { @class = cls, not = false, tests = new[] { new { field, op = "equals", value } } } } } };
        Task<HttpResponseMessage> Make(string name, int limiting, bool users, params object[] rules) => admin.PostAsJsonAsync("/api/collections", new { name, limitingId = limiting, users, rules });
        var editors = await Id(Make("Editors", people, true, Query("userGroup", "name", "editors")));
        Assert.Equal(["LAB\\gone", "LAB\\Someone"], (await Names(admin, $"/api/collections/{editors}/users", "userName")).Order());
        var some = await Id(Make("Sales but not editors", people, true, Query("user", "department", "sales"), new { kind = "exclude", otherId = editors }));
        Assert.Equal(["LAB\\second"], await Names(admin, $"/api/collections/{some}/users", "userName"));
        var direct = await Id(Make("Second", people, true, new { kind = "direct", userId = second }));
        Assert.Equal(["LAB\\second"], await Names(admin, $"/api/collections/{direct}/users", "userName"));

        await Status(HttpStatusCode.BadRequest, Make("Mixed", all, true));
        await Status(HttpStatusCode.BadRequest, Make("Mixed", all, false, new { kind = "include", otherId = editors }));
        await Status(HttpStatusCode.BadRequest, Make("Mixed", people, true, Query("os", "name", "x")));
        await Status(HttpStatusCode.BadRequest, admin.PostAsJsonAsync("/api/osd-deployments", new { sequenceId = 1, collectionId = editors, required = false }));
        await Status(HttpStatusCode.NotFound, admin.PutAsJsonAsync($"/api/collections/{editors}/windows", new { windows = Array.Empty<object>() }));
        await Status(HttpStatusCode.BadRequest, admin.PostAsJsonAsync($"/api/collections/{editors}/devices", new { ids = new[] { pc.Id } }));

        var app = await Id(admin.PostAsJsonAsync("/api/applications", new { name = "Editor", version = "1", types = new[] { new { name = "t", install = "add Editor", detection = new[] { new { kind = "file", path = "Editor", test = "exists" } } } } }));
        var id = await Id(admin.PostAsJsonAsync("/api/deployments", new { appId = app, collectionId = editors, required = true, availableAt = DateTimeOffset.UtcNow.AddDays(-1), deadline = DateTimeOffset.UtcNow.AddMinutes(-1) }));
        await db.ExecuteAsync("update device set user_name = '' where id = @Id", new { pc.Id });
        var nobody = await SoftwareCatalog.For(db, pc.Id);
        Assert.Empty(nobody.Deployments);
        await pc.Check(); // signs in as LAB\someone
        Assert.Equal(["add Editor"], pc.Machine.Ran);
        var row = (await admin.GetFromJsonAsync<JsonElement>("/api/deployments")).EnumerateArray().Single(d => d.GetProperty("id").GetInt32() == id);
        Assert.Equal((1, 1), (row.GetProperty("devices").GetInt32(), row.GetProperty("success").GetInt32()));
        // A disabled user, or one with the same name from another domain, brings nothing
        foreach (var name in new[] { "LAB\\gone", "OTHER\\someone", "someone" })
        {
            await db.ExecuteAsync("update device set user_name = @name where id = @Id", new { pc.Id, name });
            Assert.Empty((await SoftwareCatalog.For(db, pc.Id)).Deployments);
        }
    }
}
