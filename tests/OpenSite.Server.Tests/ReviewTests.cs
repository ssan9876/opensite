using System.Net;
using System.Net.Http.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Dapper;
using OpenSite.Protocol;
using Xunit;

namespace OpenSite.Server.Tests;

/// <summary>What the security review of phase 7 found.</summary>
public sealed class ReviewTests(SiteFixture site) : IClassFixture<SiteFixture>
{
    static async Task<int> Id(Task<HttpResponseMessage> r) => (await ContentTests.Json(await r)).GetProperty("id").GetInt32();
    static async Task Status(HttpStatusCode code, Task<HttpResponseMessage> call) { var r = await call; Assert.True(code == r.StatusCode, $"{code} expected, got {r.StatusCode}: {await r.Content.ReadAsStringAsync()}"); }

    async Task<HttpClient> User(HttpClient admin, string name, string[] permissions, int[]? collections = null)
    {
        const string temp = "temporary pass 12";
        var role = await Id(admin.PostAsJsonAsync("/api/roles", new { name = "Role of " + name, permissions }));
        await Status(HttpStatusCode.OK, admin.PostAsJsonAsync("/api/admin-users", new { userName = name, enabled = true, roleIds = new[] { role }, password = temp, collectionIds = collections }));
        var c = await site.SignIn(name, temp);
        (await c.PostAsJsonAsync("/api/me/password", new { current = temp, @new = "final passphrase 34" })).EnsureSuccessStatusCode();
        return c;
    }

    [Fact]
    public void A_folder_that_others_can_change_is_not_trusted()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(site.Root, "state");
        Directory.CreateDirectory(dir);
        void Everybody(string path) { var acl = new DirectoryInfo(path).GetAccessControl(); acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow)); new DirectoryInfo(path).SetAccessControl(acl); }
        Everybody(dir);
        File.WriteAllText(Path.Combine(dir, "state.json"), "planted");
        Assert.False(PrivateFiles.Trusted(dir));
        Assert.False(PrivateFiles.Trusted(Path.Combine(dir, "state.json")));
        PrivateFiles.SecureFolder(dir);
        Assert.True(PrivateFiles.Trusted(dir));
        Assert.Empty(Directory.GetFileSystemEntries(dir)); // the planted file was moved aside with its folder
        PrivateFiles.Write(Path.Combine(dir, "state.json"), [1]);
        Assert.True(PrivateFiles.Trusted(Path.Combine(dir, "state.json")));
        PrivateFiles.SecureFolder(dir);
        Assert.Single(Directory.GetFiles(dir)); // an own folder stays
        Assert.False(PrivateFiles.Trusted(Path.Combine(dir, "missing")));
    }

    [Fact]
    public async Task Changing_what_a_deployed_sequence_uses_or_reaches_needs_the_right_to_deploy_it()
    {
        using var admin = await site.SignIn();
        await using var db = await site.Sql();
        using var one = await TestPc.Create(site, admin, "REV-1");
        using var two = await TestPc.Create(site, admin, "REV-2");
        using var three = await TestPc.Create(site, admin, "REV-3");
        var all = await db.ExecuteScalarAsync<int>("select id from collection where built_in and not unknown and not users");
        Task<int> Collection(string name, params object[] rules) => Id(admin.PostAsJsonAsync("/api/collections", new { name, limitingId = all, rules }));
        static object Has(TestPc pc) => new { kind = "direct", deviceId = pc.Id };
        static object With(int other) => new { kind = "include", otherId = other };
        object App(string install) => new { name = "In a sequence", version = "1", types = new[] { new { name = "t", install, detection = new[] { new { kind = "file", path = "x", test = "exists" } } } } };
        var app = await Id(admin.PostAsJsonAsync("/api/applications", App("good.exe")));
        var wipe = await Collection("Wipe", Has(one));
        var sequence = await db.ExecuteScalarAsync<int>("""
            with i as (insert into os_image (kind, name, created_by) values ('boot', 'PE', 'x') returning id), s as (insert into task_sequence (name, boot_image_id, steps, created_by, erases) select 'Install', id, '[]', 'x', true from i returning id),
                u as (insert into task_sequence_use (sequence_id, app_id) select id, @app from s) select id from s
            """, new { app });
        await db.ExecuteAsync("insert into deployment (sequence_id, collection_id, required, available_at, deadline, created_by, start) values (@sequence, @wipe, true, now(), now(), 'x', 'network')", new { sequence, wipe });

        // The application runs on every computer that is installed
        using var author = await User(admin, "author", ["app.read", "app.manage", "app.deploy"]);
        await Status(HttpStatusCode.Forbidden, author.PutAsJsonAsync($"/api/applications/{app}", App("bad.exe")));
        await Status(HttpStatusCode.OK, admin.PutAsJsonAsync($"/api/applications/{app}", App("better.exe")));

        // Joining the collection means being erased, directly or through another collection
        using var helper = await User(admin, "helper", ["device.read", "device.manage"]);
        await Status(HttpStatusCode.Forbidden, helper.PostAsJsonAsync($"/api/collections/{wipe}/devices", new { ids = new[] { two.Id } }));
        await Status(HttpStatusCode.Forbidden, helper.PutAsJsonAsync($"/api/collections/{wipe}", new { name = "Wipe", limitingId = all, rules = new[] { Has(one), Has(two) } }));
        await Status(HttpStatusCode.OK, helper.PutAsJsonAsync($"/api/collections/{wipe}", new { name = "Wipe renamed", limitingId = all, rules = new[] { Has(one) } }));
        var group = await Collection("Group");
        await Status(HttpStatusCode.OK, admin.PutAsJsonAsync($"/api/collections/{wipe}", new { name = "Wipe", limitingId = all, rules = new[] { Has(one), With(group) } }));
        await Status(HttpStatusCode.Forbidden, helper.PostAsJsonAsync($"/api/collections/{group}/devices", new { ids = new[] { two.Id } }));
        await Status(HttpStatusCode.OK, admin.PostAsJsonAsync($"/api/collections/{group}/devices", new { ids = new[] { two.Id } }));
        await db.ExecuteAsync("update osd_settings set max_required = 2");
        await Status(HttpStatusCode.BadRequest, admin.PostAsJsonAsync($"/api/collections/{group}/devices", new { ids = new[] { three.Id } }));
        await db.ExecuteAsync("update osd_settings set max_required = 25");

        // The same for losing protection
        var servers = await Collection("Servers", Has(three));
        var safe = await Collection("Safe", With(servers));
        await Status(HttpStatusCode.NoContent, admin.PutAsJsonAsync($"/api/collections/{safe}/protected", new { @protected = true }));
        await Status(HttpStatusCode.Forbidden, helper.PutAsJsonAsync($"/api/collections/{servers}", new { name = "Servers", limitingId = all }));
        await Status(HttpStatusCode.Forbidden, helper.DeleteAsync($"/api/collections/{safe}"));
        await Status(HttpStatusCode.OK, helper.PostAsJsonAsync($"/api/collections/{servers}/devices", new { ids = new[] { one.Id } }));
        using var branch = await User(admin, "branch", ["device.read", "device.manage", "osd.read", "osd.deploy"], [servers, group]);
        await Status(HttpStatusCode.Forbidden, branch.PutAsJsonAsync($"/api/collections/{servers}", new { name = "Servers", limitingId = all }));

        // A limited administrator does not learn names from outside
        var mixed = await Collection("Mixed", Has(three), With(wipe));
        await db.ExecuteAsync("insert into admin_user_scope (user_id, collection_id) select id, @mixed from admin_user where user_name = 'branch'", new { mixed });
        var text = (await branch.GetFromJsonAsync<JsonElement>($"/api/collections/{mixed}/rules")).ToString();
        Assert.Contains("REV-3", text);
        Assert.DoesNotContain("Wipe", text);
        Assert.DoesNotContain("All Systems", (await branch.GetFromJsonAsync<JsonElement>("/api/collections")).ToString());
        Assert.Equal(0, (await branch.GetFromJsonAsync<JsonElement>("/api/task-sequences")).EnumerateArray().Single().GetProperty("deployments").GetInt32());
        Assert.Equal(1, (await admin.GetFromJsonAsync<JsonElement>("/api/task-sequences")).EnumerateArray().Single().GetProperty("deployments").GetInt32());
        Assert.Empty((await branch.GetFromJsonAsync<JsonElement>($"/api/devices/{one.Id}/deployments")).EnumerateArray());
        Assert.Single((await admin.GetFromJsonAsync<JsonElement>($"/api/devices/{one.Id}/deployments")).EnumerateArray());
    }

    [Fact]
    public async Task A_computer_reports_only_about_its_own_deployments()
    {
        using var admin = await site.SignIn();
        await using var db = await site.Sql();
        using var mine = await TestPc.Create(site, admin, "RPT-1");
        using var other = await TestPc.Create(site, admin, "RPT-2");
        var all = await db.ExecuteScalarAsync<int>("select id from collection where built_in and not unknown and not users");
        var c = await Id(admin.PostAsJsonAsync("/api/collections", new { name = "Report", limitingId = all, rules = new[] { new { kind = "direct", deviceId = mine.Id } } }));
        var app = await Id(admin.PostAsJsonAsync("/api/applications", new { name = "Reported", version = "1", types = new[] { new { name = "t", install = "x", detection = new[] { new { kind = "file", path = "x", test = "exists" } } } } }));
        var d = await Id(admin.PostAsJsonAsync("/api/deployments", new { appId = app, collectionId = c, required = false }));
        foreach (var pc in new[] { mine, other })
        {
            using var agent = new SiteClient("localhost", site.Port, pc.Device.Authority, pc.Device.Identity);
            await agent.Report(new([new(d, 1, "Succeeded", 0, "", DateTimeOffset.UtcNow)]));
        }
        Assert.Equal([mine.Id], (await db.QueryAsync<int>("select device_id from deployment_status where deployment_id = @d", new { d })).ToArray());
    }
}
