using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using OpenSite.Agent;
using OpenSite.Protocol;
using Xunit;

namespace OpenSite.Server.Tests;

/// <summary>Windows Update as the agent sees it, without installing anything.</summary>
sealed class FakeUpdates : IUpdateSource
{
    public List<UpdateFound> Offered { get; } = [];
    public List<string> Did { get; } = [];
    public HashSet<string> Broken { get; } = [];
    public bool Restart, Controlled;
    public string? Problem;
    public Task<UpdateFound[]> Scan(CancellationToken ct) => Problem is { } p ? throw new InvalidOperationException(p) : Task.FromResult(Offered.ToArray());
    public Task<(UpdateResult[] Results, bool Restart)> Install(string[] ids, bool install, CancellationToken ct)
    {
        Did.Add((install ? "install " : "download ") + string.Join(" ", Offered.Where(u => ids.Contains(u.Id)).Select(u => u.Title).Order()));
        var results = ids.Select(i => new UpdateResult(i, Broken.Contains(i) ? UpdateStates.Failed : install ? UpdateStates.Installed : UpdateStates.Downloaded, null, Broken.Contains(i) ? "It broke." : null, DateTimeOffset.UtcNow)).ToArray();
        if (install && !Restart) Offered.RemoveAll(u => ids.Contains(u.Id) && !Broken.Contains(u.Id));
        return Task.FromResult((results, install && Restart));
    }
    public void Control(bool on) => Controlled = on;
}

public sealed class UpdateTests(SiteFixture site) : IClassFixture<SiteFixture>
{
    static UpdateFound Offer(string title, string kind = UpdateKinds.Security, int age = 10, bool optional = false) => new(Guid.NewGuid().ToString(), title, "5000001", kind, "Critical", 1000, DateTimeOffset.UtcNow.AddDays(-age), optional);

    static UpdateEngine Engine(TestPc pc, FakeUpdates source, SiteFixture site) => new(pc.Machine, source, Path.Combine(pc.Dir, "updates"), new Turn(), async (r, ct) => { using var c = new SiteClient("localhost", site.Port, pc.Device.Authority, pc.Device.Identity); await c.ReportUpdates(r, ct); }, pc.Log.Add);

    static async Task<DateTimeOffset> Check(TestPc pc, UpdateEngine e, bool scan = false) { e.Update((await pc.Device.CheckIn()).Updates!, scan); if (pc.Machine.Now < DateTimeOffset.UtcNow) pc.Machine.Now = DateTimeOffset.UtcNow; return await e.Pass(default); }
    static async Task<JsonElement> Updates(HttpClient admin, TestPc pc) => await admin.GetFromJsonAsync<JsonElement>($"/api/devices/{pc.Id}/updates");
    static async Task<string?> State(HttpClient admin, TestPc pc, string title) => (await Updates(admin, pc)).GetProperty("items").EnumerateArray().Where(u => u.GetProperty("title").GetString() == title).Select(u => u.GetProperty("state").GetString()).SingleOrDefault();

    async Task<int> Collection(HttpClient admin, string name, TestPc pc)
    {
        await using var db = await site.Sql();
        var r = await admin.PostAsJsonAsync("/api/collections", new { name, limitingId = await db.ExecuteScalarAsync<int>("select id from collection where built_in and not unknown and not users"), rules = new[] { new { kind = "direct", deviceId = pc.Id } } });
        return (await r.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
    }
    static async Task<int> Ring(HttpClient admin, string name, int collection, int delay = 0, int deadline = 0, string[]? kinds = null, bool approvedOnly = false, int? position = null, bool anyTime = false)
    {
        var r = await admin.PostAsJsonAsync("/api/update-rings", Body(name, collection, delay, deadline, kinds, approvedOnly, position, anyTime));
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
    }
    static object Body(string name, int collectionId, int delayDays = 0, int deadlineDays = 0, string[]? kinds = null, bool approvedOnly = false, int? position = null, bool anyTime = false) =>
        new { name, collectionId, enabled = true, kinds = kinds ?? UpdateKinds.Usual, approvedOnly, delayDays, deadlineDays, anyTime, restart = true, quiet = false, minutes = 60, control = true, position };
    async Task Decide(HttpClient admin, string title, string? decision)
    {
        await using var db = await site.Sql();
        (await admin.PostAsJsonAsync("/api/updates/decide", new { ids = new[] { await db.ExecuteScalarAsync<int>("select id from update_item where title = @title", new { title }) }, decision })).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Without_a_ring_updates_are_only_reported()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "WU-NONE");
        var wu = new FakeUpdates { Offered = { Offer("Alone") } };
        var e = Engine(pc, wu, site);
        await Check(pc, e);
        await Check(pc, e);
        Assert.Equal("Needed", await State(admin, pc, "Alone"));
        await Decide(admin, "Alone", "Urgent");
        await Check(pc, e);
        Assert.Empty(wu.Did);
        Assert.False(wu.Controlled);
        Assert.Contains((await admin.GetFromJsonAsync<JsonElement>("/api/updates")).EnumerateArray(), u => u.GetProperty("title").GetString() == "Alone" && u.GetProperty("needed").GetInt32() == 1);
    }

    [Fact]
    public async Task A_ring_installs_what_is_old_enough_at_the_deadline_with_one_restart()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "WU-RING");
        await Ring(admin, "Pilot", await Collection(admin, "WU ring", pc), delay: 5, deadline: 2);
        var wu = new FakeUpdates { Restart = true, Offered = { Offer("Old"), Offer("Old too", UpdateKinds.Definition), Offer("Young", age: 1), Offer("Preview", UpdateKinds.Update, optional: true), Offer("Driver", UpdateKinds.Driver), Offer("Refused") } };
        var e = Engine(pc, wu, site);
        await Check(pc, e);
        await Decide(admin, "Refused", "Declined");

        // Available, not due: downloaded, and on offer in Software Center
        await Check(pc, e);
        Assert.Equal(["download Old Old too"], wu.Did);
        Assert.True(wu.Controlled);
        var item = Assert.Single(e.View());
        Assert.Equal("Windows updates (2)", item.Name);
        Assert.True(item.CanInstall);
        Assert.Equal("Downloaded", await State(admin, pc, "Old"));

        // Two days later it happens by itself, and the computer restarts once
        pc.Machine.Now = pc.Machine.Now.AddDays(2).AddMinutes(5);
        await e.Pass(default);
        Assert.Equal("install Old Old too", wu.Did[^1]);
        Assert.Equal("Restart needed", await State(admin, pc, "Old"));
        await e.Pass(default);
        await e.Pass(default);
        Assert.Equal(1, pc.Machine.Restarts);
        Assert.Equal(2, wu.Did.Count);

        // After the restart Windows no longer offers them
        pc.Machine.BootTime = pc.Machine.Now;
        wu.Offered.RemoveAll(u => u.Title.StartsWith("Old"));
        await e.Pass(default);
        Assert.Equal("Installed", await State(admin, pc, "Old"));
        Assert.Equal("Needed", await State(admin, pc, "Young"));
        Assert.Empty(e.View());
        var ring = (await admin.GetFromJsonAsync<JsonElement>("/api/update-rings")).EnumerateArray().Single(r => r.GetProperty("name").GetString() == "Pilot");
        Assert.Equal(1, ring.GetProperty("devices").GetInt32());
        Assert.Equal(1, ring.GetProperty("waiting").GetInt32()); // Young
    }

    [Fact]
    public async Task Decisions_go_before_the_rings_and_the_first_ring_wins()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "WU-DECIDE");
        var all = await Collection(admin, "WU decide", pc);
        await Ring(admin, "Everything now", all);
        await Ring(admin, "By hand", all, kinds: [], approvedOnly: true, position: 1);
        var wu = new FakeUpdates { Offered = { Offer("Wanted"), Offer("Other"), Offer("Newer driver", UpdateKinds.Driver) } };
        var e = Engine(pc, wu, site);
        await Check(pc, e);
        await Check(pc, e);
        Assert.Empty(wu.Did); // the ring that wants everything is not the first
        Assert.Equal("By hand", (await Updates(admin, pc)).GetProperty("ring").GetString());

        await Decide(admin, "Wanted", "Approved");
        await Decide(admin, "Newer driver", "Urgent");
        await Check(pc, e);
        Assert.Equal(["install Newer driver Wanted"], wu.Did);
        await e.Pass(default);
        Assert.Equal("Installed", await State(admin, pc, "Wanted"));
        Assert.Equal("Needed", await State(admin, pc, "Other"));
    }

    [Fact]
    public async Task Maintenance_windows_hold_updates_back_but_not_people()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "WU-WINDOW");
        var all = await Collection(admin, "WU window", pc);
        await Ring(admin, "Nights", all, position: 1);
        var now = DateTime.UtcNow;
        (await admin.PutAsJsonAsync($"/api/collections/{all}/windows", new { windows = new[] { new { name = "Later", days = 127, startMinute = (now.Hour * 60 + now.Minute + 300) % 1440, minutes = 120 } } })).EnsureSuccessStatusCode();
        var wu = new FakeUpdates { Offered = { Offer("Night update") } };
        var e = Engine(pc, wu, site);
        await Check(pc, e);
        var next = await Check(pc, e);
        Assert.Equal(["download Night update"], wu.Did);
        Assert.InRange((next - pc.Machine.Now).TotalMinutes, 290, 301);

        pc.Machine.Now = pc.Machine.Now.AddMinutes(310);
        await e.Pass(default);
        Assert.Equal("install Night update", wu.Did[^1]);

        pc.Machine.Now = pc.Machine.Now.AddHours(8);
        wu.Offered.Add(Offer("Day update"));
        await Check(pc, e, scan: true);
        await Check(pc, e);
        Assert.Equal("download Day update", wu.Did[^1]);
        Assert.Null(e.Request());
        await e.Pass(default);
        Assert.Equal("install Day update", wu.Did[^1]);
    }

    [Fact]
    public async Task Failures_are_reported_and_tried_again_later()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "WU-FAIL");
        await Ring(admin, "Failing", await Collection(admin, "WU fail", pc), position: 1);
        var bad = Offer("Broken one");
        var wu = new FakeUpdates { Offered = { bad }, Broken = { bad.Id } };
        var e = Engine(pc, wu, site);
        await Check(pc, e);
        await Check(pc, e);
        await e.Pass(default);
        await e.Pass(default);
        Assert.Equal(["install Broken one"], wu.Did);
        Assert.Equal("Failed", await State(admin, pc, "Broken one"));
        Assert.Contains("It broke", (await Updates(admin, pc)).GetProperty("items")[0].GetProperty("message").GetString());
        pc.Machine.Now = pc.Machine.Now.AddMinutes(70);
        await e.Pass(default);
        Assert.Equal(2, wu.Did.Count);

        wu.Problem = "No network";
        await Check(pc, e, scan: true);
        Assert.Equal("No network", (await Updates(admin, pc)).GetProperty("error").GetString());
        var again = Engine(pc, wu, site); // the state survives a restart of the agent
        again.Load();
        Assert.Single(again.View());

        // Without the site for two weeks, Windows looks after itself again
        Assert.True(wu.Controlled);
        pc.Machine.Now = pc.Machine.Now.AddDays(15);
        await e.Pass(default);
        Assert.False(wu.Controlled);
    }

    [Fact]
    public async Task Rings_that_make_no_sense_are_refused()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "WU-BAD");
        var all = await Collection(admin, "WU bad", pc);
        async Task No(object body, HttpStatusCode code = HttpStatusCode.BadRequest) => Assert.Equal(code, (await admin.PostAsJsonAsync("/api/update-rings", body)).StatusCode);
        await No(Body("", all));
        await No(Body("x", 99999));
        await No(Body("x", all, delayDays: 400));
        await No(Body("x", all, deadlineDays: -1));
        await No(Body("x", all, kinds: []));
        await No(Body("x", all, kinds: ["other"]));
        await Ring(admin, "Taken", all);
        await No(Body("taken", all), HttpStatusCode.Conflict);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/collections/{all}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/updates/decide", new { ids = new[] { 1 }, decision = "Maybe" })).StatusCode);
    }
}
