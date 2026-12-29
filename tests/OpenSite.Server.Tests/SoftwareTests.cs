using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using OpenSite.Agent;
using OpenSite.Protocol;
using Xunit;

namespace OpenSite.Server.Tests;

/// <summary>
/// A pretend computer with its own clock. Commands are "add X", "remove X", "exit N" or "hang", joined with ";".
/// Something is installed when its name is in Installed; detection rules look there.
/// </summary>
sealed class FakeMachine : IMachine
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset BootTime { get; set; } = DateTimeOffset.UtcNow.AddHours(-1);
    public TimeZoneInfo Zone => TimeZoneInfo.Utc;
    public HashSet<string> Installed { get; } = [];
    public List<string> Ran { get; } = [];
    public string[] Files { get; private set; } = [];
    public int Restarts { get; private set; }
    public MachineFacts Facts() => new(26100, "x64", false, 8192, 100_000);
    public string? User { get; set; }
    public Task<bool> Detect(DetectionRule rule, bool user, CancellationToken ct) => rule.Path == "broken" ? throw new InvalidOperationException("syntax error") : Task.FromResult(Installed.Contains((user ? User + ":" : "") + rule.Path));
    public Task<int> Run(string command, string folder, TimeSpan limit, bool user, CancellationToken ct)
    {
        Ran.Add(command);
        Files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/') + "=" + File.ReadAllBytes(f).Length).Order().ToArray();
        var code = 0;
        foreach (var part in command.Split(';'))
        {
            var word = part.Split(' ', 2);
            if (word[0] == "add") Installed.Add((user ? User + ":" : "") + word[1]);
            if (word[0] == "remove") Installed.Remove((user ? User + ":" : "") + word[1]);
            if (word[0] == "exit") code = int.Parse(word[1]);
            if (word[0] == "hang") throw new TimeoutException("too long");
        }
        return Task.FromResult(code);
    }
    public void Restart(int minutes, string reason) => Restarts++;
}

/// <summary>The agent's software engine with a real enrolment, a real site server and a pretend computer.</summary>
sealed class TestPc(SiteFixture site, FakeDevice device, int id, string dir) : IDisposable
{
    public int Id => id;
    public FakeDevice Device => device;
    public FakeMachine Machine { get; } = new();
    public List<string> Log { get; } = [];
    public string Dir => dir;
    SoftwareEngine? _engine;
    SiteClient Connect() => new("localhost", site.Port, device.Authority, device.Identity);
    public SoftwareEngine Engine => _engine ??= Start();
    SoftwareEngine Start()
    {
        var e = new SoftwareEngine(Machine, dir, Connect, (a, at) => SiteClient.ForContent(at, device.Authority, device.Identity, a.Ticket), m => { lock (Log) Log.Add(m); });
        e.Load();
        return e;
    }
    /// <summary>As if the agent service was restarted.</summary>
    public void RestartAgent() => _engine = null;

    public async Task<DateTimeOffset> Check(bool policy = true, bool retry = false) { if (policy) Engine.Update((await device.CheckIn()).Software!, retry); return await Engine.Pass(default); }
    public SoftwareItem Item(int deployment) => Engine.View().Single(v => v.Id == deployment);

    public static async Task<TestPc> Create(SiteFixture site, HttpClient admin, string name)
    {
        var token = Guid.NewGuid().ToString("N");
        await using var db = await site.Sql();
        await db.ExecuteAsync("insert into enrollment_token (name, token_hash, created_by, expires_at) values ('test', @h, 'test', now() + interval '1 day')", new { h = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)) });
        var d = await FakeDevice.Enroll(site, token, name);
        return new(site, d, await db.ExecuteScalarAsync<int>("select id from device where name = @name", new { name }), Path.Combine(site.Root, "pc-" + name));
    }
    public void Dispose() => device.Dispose();
}

public sealed class SoftwareTests(SiteFixture site) : IClassFixture<SiteFixture>
{
    static Task<JsonElement> Json(HttpResponseMessage r) => ContentTests.Json(r);
    static async Task<string> Refused(HttpResponseMessage r, HttpStatusCode code) { Assert.Equal(code, r.StatusCode); return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!; }
    static object Found(string name) => new { kind = "file", path = name, test = "exists" };
    static object Type(string name, string? install = null, string? uninstall = null, string? source = null, object? needs = null) => new { name = "Type " + name, install = install ?? "add " + name, uninstall = uninstall ?? "remove " + name, source, detection = new[] { Found(name) }, needs };
    static async Task<int> Id(Task<HttpResponseMessage> r) => (await Json(await r)).GetProperty("id").GetInt32();
    static Task<int> App(HttpClient admin, string name, object[]? types = null, int[]? needs = null, object[]? supersedes = null, string version = "1.0") =>
        Id(admin.PostAsJsonAsync("/api/applications", new { name, version, publisher = "Contoso", types = types ?? [Type(name)], needs, supersedes }));

    async Task<int> Collection(HttpClient admin, string name, params int[] devices)
    {
        await using var db = await site.Sql();
        return await Id(admin.PostAsJsonAsync("/api/collections", new { name, limitingId = await db.ExecuteScalarAsync<int>("select id from collection where built_in and not unknown and not users"), rules = devices.Select(d => new { kind = "direct", deviceId = d }) }));
    }
    static Task<int> Deploy(HttpClient admin, int collection, int? app = null, int? program = null, DateTimeOffset? deadline = null, bool uninstall = false, bool restart = false, bool anyTime = false) =>
        Id(admin.PostAsJsonAsync("/api/deployments", new { appId = app, programId = program, collectionId = collection, uninstall, required = deadline is not null, availableAt = DateTimeOffset.UtcNow.AddDays(-30), deadline, restart, anyTime }));
    static DateTimeOffset Past => DateTimeOffset.UtcNow.AddMinutes(-5);
    static async Task<JsonElement> Reported(HttpClient admin, int deployment, string device) => (await admin.GetFromJsonAsync<JsonElement>($"/api/deployments/{deployment}/devices")).EnumerateArray().Single(d => d.GetProperty("name").GetString() == device);
    static async Task State(HttpClient admin, int deployment, TestPc pc, string state, string? message = null)
    {
        var r = await Reported(admin, deployment, pc.Device.Name);
        Assert.True(state == r.GetProperty("state").GetString(), $"{state} expected: {r}. {string.Join(" | ", pc.Log)}");
        if (message is not null) Assert.Contains(message, r.GetProperty("message").GetString());
    }
    async Task Ready(string name)
    {
        await using var db = await site.Sql();
        for (var i = 0; i < 150; i++, await Task.Delay(200)) if (await db.ExecuteScalarAsync<bool>("select exists (select 1 from package where name = @name and state = 'Ready')", new { name })) return;
        throw new Exception("The content was not read.");
    }

    [Fact]
    public async Task An_application_for_the_signed_in_user_waits_for_one()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "SW-USER");
        object Mine(string name, string kind = "file", string path = "") => new { name = "Type", install = "add " + name, uninstall = "remove " + name, asUser = true, detection = new[] { new { kind, path = path.Length > 0 ? path : name, test = "exists" } } };
        var chat = await App(admin, "Chat", [Mine("chat")]);
        await App(admin, "Chat settings", [Mine("x", "registry", @"HKCU\Software\Chat")]);
        var stored = await admin.GetFromJsonAsync<JsonElement>($"/api/applications/{chat}");
        Assert.True(stored.GetProperty("types")[0].GetProperty("asUser").GetBoolean());

        var all = await Collection(admin, "For users", pc.Id);
        var d = await Deploy(admin, all, chat, deadline: Past);
        await pc.Check();
        await State(admin, d, pc, "Waiting", "sign in");
        Assert.Empty(pc.Machine.Ran);

        pc.Machine.User = "ann";
        await pc.Check();
        await State(admin, d, pc, "Succeeded");
        Assert.Equal(["ann:chat"], pc.Machine.Installed);

        // Nobody signed in: what is known stays
        pc.Machine.User = null;
        await pc.Check();
        await State(admin, d, pc, "Succeeded");
        Assert.Single(pc.Machine.Ran);

        // The next person gets their own copy
        pc.Machine.User = "bob";
        await pc.Check();
        Assert.Contains("bob:chat", pc.Machine.Installed);
        Assert.Equal(2, pc.Machine.Ran.Count);

    }

    [Fact]
    public async Task A_program_repeats_on_its_schedule_and_survives_a_new_agent()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "SW-REPEAT");
        var source = Path.Combine(site.Root, "content", "source", "cleanup");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "x.cmd"), "rem");
        var package = await Id(admin.PostAsJsonAsync("/api/packages", new { name = "Cleanup", source }));
        await Ready("Cleanup");
        await using var db = await site.Sql();
        (await admin.PutAsJsonAsync($"/api/packages/{package}/targets", new { dpIds = new[] { await db.ExecuteScalarAsync<int>("select id from distribution_point where built_in") } })).EnsureSuccessStatusCode();
        await db.ExecuteAsync("insert into boundary_group_dp select g.id, d.id from boundary_group g, distribution_point d where g.built_in and d.built_in on conflict do nothing");
        (await admin.PutAsJsonAsync($"/api/packages/{package}/programs", new { programs = new[] { new { name = "Run", command = "exit 0" } } })).EnsureSuccessStatusCode();
        var program = await db.ExecuteScalarAsync<int>("select id from package_program where package_id = @package", new { package });
        var all = await Collection(admin, "Repeat", pc.Id);
        object Body(bool required = true, string unit = "days", int every = 2, int? app = null) => new { programId = app is null ? program : (int?)null, appId = app, collectionId = all, required, availableAt = Past, deadline = Past, repeatUnit = unit, repeatEvery = every, early = true };
        await Refused(await admin.PostAsJsonAsync("/api/deployments", Body(required: false)), HttpStatusCode.BadRequest);
        await Refused(await admin.PostAsJsonAsync("/api/deployments", Body(unit: "minutes")), HttpStatusCode.BadRequest);
        await Refused(await admin.PostAsJsonAsync("/api/deployments", Body(every: 0)), HttpStatusCode.BadRequest);
        await Refused(await admin.PostAsJsonAsync("/api/deployments", Body(app: await App(admin, "No repeat"))), HttpStatusCode.BadRequest);
        var id = await Id(admin.PostAsJsonAsync("/api/deployments", Body()));
        await pc.Check();
        await pc.Check();
        Assert.Single(pc.Machine.Ran);
        await State(admin, id, pc, "Succeeded");

        // An agent that was installed again knows from the site that this turn is done
        pc.RestartAgent();
        Directory.Delete(pc.Dir, true);
        await pc.Check();
        Assert.Single(pc.Machine.Ran);

        pc.Machine.Now = DateTimeOffset.UtcNow.AddDays(1.9);
        await pc.Check(policy: false);
        Assert.Single(pc.Machine.Ran);
        pc.Machine.Now = DateTimeOffset.UtcNow.AddDays(9); // four turns later: runs once, not four times
        await pc.Check(policy: false);
        await pc.Check(policy: false);
        Assert.Equal(2, pc.Machine.Ran.Count);
        pc.Machine.Now = DateTimeOffset.UtcNow.AddDays(10);
        await pc.Check(policy: false);
        Assert.Equal(3, pc.Machine.Ran.Count);
    }

    [Fact]
    public void Turns_follow_the_calendar_and_the_clock_change()
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        static DateTimeOffset At(string s) => DateTimeOffset.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
        var (last, next) = RepeatCalendar.Look(new("days", 1), At("2026-03-27T03:00+01:00"), At("2026-03-29T12:00+02:00"), berlin);
        Assert.Equal((At("2026-03-29T03:00+02:00"), At("2026-03-30T03:00+02:00")), (last, next)); // still 3 o'clock after the change
        Assert.Equal(At("2026-02-28T08:00Z"), RepeatCalendar.Look(new("months", 1), At("2026-01-31T08:00Z"), At("2026-03-01T00:00Z"), TimeZoneInfo.Utc).Last);
        Assert.Equal(At("2026-03-31T08:00Z"), RepeatCalendar.Look(new("months", 1), At("2026-01-31T08:00Z"), At("2026-04-01T00:00Z"), TimeZoneInfo.Utc).Last);
        Assert.Equal(At("2026-01-15T08:00Z"), RepeatCalendar.Look(new("weeks", 2), At("2026-01-01T08:00Z"), At("2026-01-28T00:00Z"), TimeZoneInfo.Utc).Last);
        foreach (var unit in new[] { "days", "weeks", "months" })
            for (var h = 0; h < 24 * 400; h += 7)
            {
                var now = At("2026-01-31T02:30Z").AddHours(h);
                var turn = RepeatCalendar.Look(new(unit, 3), At("2026-01-31T02:30Z"), now, berlin);
                Assert.True(turn.Last <= now && now < turn.Next, $"{unit} {now}: {turn}");
            }
    }

    [Fact]
    public async Task Files_arrive_before_the_deadline_and_do_not_delay_other_work()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "SW-EARLY");
        var source = Path.Combine(site.Root, "content", "source", "early");
        Directory.CreateDirectory(source);
        File.WriteAllBytes(Path.Combine(source, "a.bin"), RandomNumberGenerator.GetBytes(100_000));
        var app = await App(admin, "Early", [Type("Early", source: source)]);
        await Ready("Early");
        await using var db = await site.Sql();
        (await admin.PutAsJsonAsync($"/api/applications/{app}/targets", new { dpIds = new[] { await db.ExecuteScalarAsync<int>("select id from distribution_point where built_in") } })).EnsureSuccessStatusCode();
        await db.ExecuteAsync("insert into boundary_group_dp select g.id, d.id from boundary_group g, distribution_point d where g.built_in and d.built_in on conflict do nothing");
        var id = await Id(admin.PostAsJsonAsync("/api/deployments", new { appId = app, collectionId = await Collection(admin, "Early", pc.Id), required = true, availableAt = Past, deadline = DateTimeOffset.UtcNow.AddHours(5), early = true }));
        pc.Machine.Now = DateTimeOffset.UtcNow;
        var next = await pc.Check();
        Assert.True(next <= DateTimeOffset.UtcNow.AddMinutes(31)); // each computer waits its own part of half an hour
        pc.Machine.Now = DateTimeOffset.UtcNow.AddMinutes(31);
        await pc.Check(policy: false);
        await State(admin, id, pc, "Waiting", "The files are already here.");
        Assert.Empty(pc.Machine.Ran);
        var done = pc.Log.Count(l => l.StartsWith("Downloaded"));
        Assert.Equal(1, done);
        pc.Machine.Now = DateTimeOffset.UtcNow.AddHours(5.1);
        await pc.Check(policy: false);
        await State(admin, id, pc, "Succeeded");
        Assert.Equal(["a.bin=100000"], pc.Machine.Files);
        Assert.Equal(1, pc.Log.Count(l => l.StartsWith("Downloaded")));
    }

    [Fact]
    public async Task A_required_application_installs_at_its_deadline_from_a_distribution_point_and_reports()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "SW-REQ");
        var source = Path.Combine(site.Root, "content", "source", "tool");
        Directory.CreateDirectory(Path.Combine(source, "data files"));
        File.WriteAllBytes(Path.Combine(source, "setup.exe"), RandomNumberGenerator.GetBytes(9_000_000));
        File.WriteAllBytes(Path.Combine(source, "data files", "empty.dat"), []);
        var app = await App(admin, "Tool", [Type("Tool", source: source)]);
        await Ready("Tool");
        var all = await Collection(admin, "Required tool", pc.Id);
        var id = await Deploy(admin, all, app, deadline: DateTimeOffset.UtcNow.AddHours(2));

        var next = await pc.Check();
        Assert.Empty(pc.Machine.Ran);
        await State(admin, id, pc, "Waiting", "deadline");
        Assert.InRange(next, DateTimeOffset.UtcNow.AddMinutes(118), DateTimeOffset.UtcNow.AddMinutes(121)); // wakes by itself when it is due

        // Due, but no distribution point has the files: wait and try again, without counting it as a failure
        pc.Machine.Now = DateTimeOffset.UtcNow.AddHours(3);
        await pc.Check(policy: false);
        await State(admin, id, pc, "Waiting", "No distribution point");
        await using (var dp = await TestDp.Create(site, admin, "dp-sw"))
        {
            await dp.Start();
            await using var db = await site.Sql();
            var package = await db.ExecuteScalarAsync<int>("select p.id from package p join app_type t on t.id = p.app_type_id where t.app_id = @app", new { app });
            (await admin.PutAsJsonAsync($"/api/applications/{app}/targets", new { dpIds = new[] { dp.Id } })).EnsureSuccessStatusCode();
            // The name "dp-sw" does not resolve, so the group also offers the site server; the computer must fall back to it
            var builtIn = await db.ExecuteScalarAsync<int>("select id from distribution_point where built_in");
            await db.ExecuteAsync("insert into boundary_group_dp select id, @Id from boundary_group where built_in on conflict do nothing", new { dp.Id });
            for (var i = 0; i < 150 && await db.ExecuteScalarAsync<string>("select state from package_status where package_id = @package", new { package }) != "Complete"; i++) await Task.Delay(200);
            pc.Machine.Now = pc.Machine.Now.AddMinutes(6);
            (await admin.PutAsJsonAsync($"/api/applications/{app}/targets", new { dpIds = new[] { dp.Id, builtIn } })).EnsureSuccessStatusCode();
            await pc.Check(policy: false);
        }
        await State(admin, id, pc, "Succeeded");
        Assert.Equal(["add Tool"], pc.Machine.Ran);
        Assert.Equal(["data files/empty.dat=0", "setup.exe=9000000"], pc.Machine.Files);
        Assert.False(Directory.EnumerateFiles(Path.Combine(pc.Dir, "cache"), "*", SearchOption.AllDirectories).Any(), "finished downloads must be deleted");
        var row = (await admin.GetFromJsonAsync<JsonElement>("/api/deployments")).EnumerateArray().Single(d => d.GetProperty("id").GetInt32() == id);
        Assert.Equal((1, 1, 0), (row.GetProperty("devices").GetInt32(), row.GetProperty("success").GetInt32(), row.GetProperty("failed").GetInt32()));

        var listed = (await admin.GetFromJsonAsync<JsonElement>("/api/applications")).EnumerateArray().Single(a => a.GetProperty("id").GetInt32() == app);
        Assert.Equal((2, 1, "Ready"), (listed.GetProperty("targets").GetInt32(), listed.GetProperty("deployments").GetInt32(), listed.GetProperty("status").GetString()));
        foreach (var path in new[] { $"/api/applications/{app}/status", $"/api/devices/{pc.Id}/deployments", $"/api/applications/{app}/targets", "/api/packages?all=true" }) await Json(await admin.GetAsync(path));
        // Somebody removes it: the next check puts it back
        pc.Machine.Installed.Clear();
        await pc.Check(policy: false);
        Assert.Contains("Tool", pc.Machine.Installed);
    }

    [Fact]
    public async Task Dependencies_come_first_and_replaced_applications_go()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "SW-DEP");
        var runtime = await App(admin, "Runtime");
        var library = await App(admin, "Library", needs: [runtime]);
        var old = await App(admin, "Suite", [Type("Suite1")]);
        var oldest = await App(admin, "Suite", [Type("Suite0")], version: "0.9");
        var middle = await App(admin, "Suite", [Type("Suite2")], supersedes: [new { app = old, uninstall = true }], version: "2.0");
        (await admin.PutAsJsonAsync($"/api/applications/{old}", new { name = "Suite", version = "1.0", types = new[] { Type("Suite1") }, supersedes = new[] { new { app = oldest, uninstall = false } } })).EnsureSuccessStatusCode();
        var all = await Collection(admin, "Suites", pc.Id);
        pc.Machine.Installed.Add("Suite1");
        var first = await Deploy(admin, all, old, deadline: Past);
        var veryFirst = await Deploy(admin, all, oldest, deadline: Past);
        var second = await Deploy(admin, all, await App(admin, "Suite", [Type("Suite3")], [library], [new { app = middle, uninstall = false }, new { app = old, uninstall = true }], "3.0"), deadline: Past);
        await pc.Check();
        Assert.Equal(["add Runtime", "add Library", "remove Suite1", "add Suite3"], pc.Machine.Ran);
        Assert.Equal(["Library", "Runtime", "Suite3"], pc.Machine.Installed.Order());
        await State(admin, second, pc, "Succeeded");
        await State(admin, first, pc, "Skipped", "Replaced by Suite 3.0");
        await State(admin, veryFirst, pc, "Skipped", "Replaced by Suite 1.0");
        await pc.Check(retry: true);
        Assert.Equal(4, pc.Machine.Ran.Count); // stable: nothing is installed back and forth

        Assert.Contains("circle", await Refused(await admin.PutAsJsonAsync($"/api/applications/{runtime}", new { name = "Runtime", version = "1.0", types = new[] { Type("Runtime") }, needs = new[] { library } }), HttpStatusCode.BadRequest));
        Assert.Contains("depends on it", await Refused(await admin.DeleteAsync($"/api/applications/{runtime}"), HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Failures_are_explained_and_retried_later()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "SW-FAIL");
        var all = await Collection(admin, "Failures", pc.Id);
        var bad = await Deploy(admin, all, await App(admin, "Bad", [Type("Bad", "exit 1603")]), deadline: Past);
        var liar = await Deploy(admin, all, await App(admin, "Liar", [Type("Liar", "exit 0")]), deadline: Past);
        var busy = await Deploy(admin, all, await App(admin, "Busy", [Type("Busy", "exit 1618")]), deadline: Past);
        var slow = await Deploy(admin, all, await App(admin, "Slow", [Type("Slow", "hang")]), deadline: Past);
        var broken = await Deploy(admin, all, await App(admin, "Broken", [Type("broken")]), deadline: Past);
        var arm = await Deploy(admin, all, await App(admin, "Arm", [Type("Arm", needs: new { architectures = new[] { "Arm64" } }), Type("New", needs: new { minBuild = 99999 })]), deadline: Past);
        var second = await Deploy(admin, all, await App(admin, "Second", [Type("SecondArm", needs: new { architectures = new[] { "Arm64" } }), Type("SecondX64")]), deadline: Past);
        await pc.Check();
        await State(admin, bad, pc, "Failed", "1603");
        Assert.Equal(1603, (await Reported(admin, bad, "SW-FAIL")).GetProperty("code").GetInt32());
        await State(admin, liar, pc, "Failed", "detection rules do not find");
        await State(admin, busy, pc, "Waiting", "Another installation");
        await State(admin, slow, pc, "Failed", "too long");
        await State(admin, broken, pc, "Failed", "syntax error");
        await State(admin, arm, pc, "Requirements not met", "Arm64");
        await State(admin, second, pc, "Succeeded");
        Assert.Contains("SecondX64", pc.Machine.Installed);

        int Runs(string c) => pc.Machine.Ran.Count(r => r == c);
        pc.Machine.Now = pc.Machine.Now.AddMinutes(30);
        await pc.Check();
        Assert.Equal((1, 2), (Runs("exit 1603"), Runs("exit 1618"))); // a busy installer is tried again soon, a failure after an hour
        pc.RestartAgent(); // what it knows survives
        pc.Machine.Now = pc.Machine.Now.AddMinutes(31);
        await pc.Check();
        await pc.Check();
        Assert.Equal(2, Runs("exit 1603"));
        pc.Machine.Now = pc.Machine.Now.AddHours(3.9);
        await pc.Check();
        Assert.Equal(2, Runs("exit 1603")); // now four hours
        await pc.Check(retry: true); // the administrator chose Check Policy
        Assert.Equal(3, Runs("exit 1603"));
    }

    [Fact]
    public async Task A_restart_is_announced_once_and_finishes_the_installation()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "SW-BOOT");
        var all = await Collection(admin, "Restarts", pc.Id);
        var one = await Deploy(admin, all, await App(admin, "Driver", [Type("Driver", "exit 3010")]), deadline: Past, restart: true);
        var two = await Deploy(admin, all, await App(admin, "Driver two", [Type("Driver2", "exit 3010")]), deadline: Past, restart: true);
        var ask = await Deploy(admin, all, await App(admin, "Driver three", [Type("Driver3", "exit 3010")]), deadline: Past);
        await pc.Check();
        await State(admin, one, pc, "Restart needed");
        await pc.Check();
        Assert.Equal(1, pc.Machine.Restarts);
        Assert.Equal(3, pc.Machine.Ran.Count);
        pc.RestartAgent();
        pc.Machine.BootTime = pc.Machine.Now = pc.Machine.Now.AddMinutes(61);
        pc.Machine.Installed.UnionWith(["Driver", "Driver2", "Driver3"]); // finished during the restart
        await pc.Check();
        foreach (var d in new[] { one, two, ask }) await State(admin, d, pc, "Succeeded");
        Assert.Equal((1, 3), (pc.Machine.Restarts, pc.Machine.Ran.Count));
    }

    [Fact]
    public async Task Programs_run_once_even_after_the_agent_was_reinstalled()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "SW-PROG");
        var source = Path.Combine(site.Root, "content", "source", "script");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "run.cmd"), "echo");
        await using var db = await site.Sql();
        var builtIn = await db.ExecuteScalarAsync<int>("select id from distribution_point where built_in");
        var package = await Id(admin.PostAsJsonAsync("/api/packages", new { name = "Script", source, dpIds = new[] { builtIn } }));
        (await admin.PutAsJsonAsync($"/api/packages/{package}/programs", new { programs = new[] { new { name = "Run it", command = "add mark;exit 0" } } })).EnsureSuccessStatusCode();
        var program = (await admin.GetFromJsonAsync<JsonElement>($"/api/packages/{package}/programs"))[0].GetProperty("id").GetInt32();
        await Ready("Script");
        var all = await Collection(admin, "Scripts", pc.Id);
        var id = await Deploy(admin, all, program: program, deadline: Past);
        await pc.Check();
        await State(admin, id, pc, "Succeeded");
        await pc.Check(retry: true);
        Directory.Delete(pc.Dir, true);
        pc.RestartAgent();
        await pc.Check();
        Assert.Single(pc.Machine.Ran);
        (await admin.PostAsync($"/api/deployments/{id}/run-again", null)).EnsureSuccessStatusCode();
        await State(admin, id, pc, "Unknown");
        await pc.Check();
        Assert.Equal(2, pc.Machine.Ran.Count);
        await State(admin, id, pc, "Succeeded");
        Assert.Contains("deployed", await Refused(await admin.PutAsJsonAsync($"/api/packages/{package}/programs", new { programs = Array.Empty<object>() }), HttpStatusCode.Conflict));
        Assert.Contains("deployed", await Refused(await admin.DeleteAsync($"/api/packages/{package}"), HttpStatusCode.Conflict));
        Assert.Contains("deployed", await Refused(await admin.DeleteAsync($"/api/collections/{all}"), HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task People_choose_available_software_and_can_remove_it_again()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "SW-USER");
        var all = await Collection(admin, "Offers", pc.Id);
        var id = await Deploy(admin, all, await App(admin, "Editor"));
        await pc.Check();
        Assert.Empty(pc.Machine.Ran);
        var item = pc.Item(id);
        Assert.Equal(("Editor", "Available", true, false), (item.Name, item.State, item.CanInstall, item.CanUninstall));
        Assert.NotNull(pc.Engine.Request(id, uninstall: true));
        Assert.NotNull(pc.Engine.Request(id + 1000, uninstall: false));
        Assert.Null(pc.Engine.Request(id, uninstall: false));
        Assert.NotNull(pc.Engine.Request(id, uninstall: false)); // already on its way
        await pc.Check(policy: false);
        item = pc.Item(id);
        Assert.Equal(("Succeeded", false, true), (item.State, item.CanInstall, item.CanUninstall));
        await State(admin, id, pc, "Succeeded");
        Assert.Null(pc.Engine.Request(id, uninstall: true));
        await pc.Check(policy: false);
        Assert.Equal("Available", pc.Item(id).State);
        Assert.Equal(["add Editor", "remove Editor"], pc.Machine.Ran);

        // Required removal; an install deployment for the same application would win
        pc.Machine.Installed.Add("Game");
        var gone = await Deploy(admin, all, await App(admin, "Game"), deadline: Past, uninstall: true);
        await pc.Check();
        await State(admin, gone, pc, "Succeeded");
        Assert.DoesNotContain("Game", pc.Machine.Installed);
        (await admin.DeleteAsync($"/api/deployments/{gone}")).EnsureSuccessStatusCode();
        await pc.Check();
        Assert.DoesNotContain(pc.Engine.View(), v => v.Id == gone);
    }

    [Fact]
    public async Task Maintenance_windows_hold_back_required_software()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "SW-WIN");
        var all = await Collection(admin, "Windows", pc.Id);
        pc.Machine.Now = new(2027, 3, 3, 12, 0, 0, TimeSpan.Zero); // a Wednesday
        (await admin.PutAsJsonAsync($"/api/collections/{all}/windows", new { windows = new[] { new { name = "Nights", days = 8, startMinute = 22 * 60, minutes = 180 } } })).EnsureSuccessStatusCode();
        var id = await Deploy(admin, all, await App(admin, "Night"), deadline: Past);
        var now = await Deploy(admin, all, await App(admin, "Urgent"), deadline: Past, anyTime: true);
        var next = await pc.Check();
        await State(admin, id, pc, "Waiting", "maintenance window");
        await State(admin, now, pc, "Succeeded");
        Assert.Equal(["add Urgent"], pc.Machine.Ran);
        Assert.True(next <= new DateTimeOffset(2027, 3, 3, 22, 0, 0, TimeSpan.Zero));
        pc.Machine.Now = new(2027, 3, 4, 0, 30, 0, TimeSpan.Zero); // still open after midnight, but only for 30 minutes
        await pc.Check();
        await State(admin, id, pc, "Waiting", "maintenance window");
        pc.Machine.Now = new(2027, 3, 10, 22, 1, 0, TimeSpan.Zero);
        await pc.Check();
        await State(admin, id, pc, "Succeeded");
    }

    [Theory]
    [InlineData("2027-03-03T21:59Z", 60, false, "2027-03-03T22:00Z")]
    [InlineData("2027-03-03T22:00Z", 180, true, null)]
    [InlineData("2027-03-03T22:01Z", 180, false, "2027-03-10T22:00Z")]
    [InlineData("2027-03-04T00:00Z", 60, true, null)]
    [InlineData("2027-03-04T00:01Z", 60, false, "2027-03-10T22:00Z")]
    [InlineData("2027-03-03T12:00Z", 181, false, null)]
    public void Window_times(string now, int minutes, bool open, string? next) =>
        Assert.Equal((open, next is null ? (DateTimeOffset?)null : DateTimeOffset.Parse(next)), WindowCalendar.Look([new(8, 22 * 60, 180)], DateTimeOffset.Parse(now), TimeZoneInfo.Utc, minutes));

    [Fact]
    public void Windows_follow_local_time_when_clocks_change()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        // On 14 March 2027 the clock jumps from 2:00 to 3:00, so a window at 2:30 opens at 3:00 local time
        Assert.Equal((false, DateTimeOffset.Parse("2027-03-14T07:00Z")), WindowCalendar.Look([new(1, 150, 60)], DateTimeOffset.Parse("2027-03-14T05:00Z"), zone, 30));
        Assert.Equal((false, DateTimeOffset.Parse("2027-03-15T02:00Z")), WindowCalendar.Look([new(127, 22 * 60, 60)], DateTimeOffset.Parse("2027-03-14T12:00Z"), zone, 30));
        Assert.Equal((false, DateTimeOffset.Parse("2027-03-14T03:00Z")), WindowCalendar.Look([new(127, 22 * 60, 60)], DateTimeOffset.Parse("2027-03-13T12:00Z"), zone, 30));
    }

    [Fact]
    public async Task Only_people_with_the_deploy_permission_change_what_computers_run()
    {
        using var admin = await site.SignIn();
        var role = await Id(admin.PostAsJsonAsync("/api/roles", new { name = "Packager", description = "", permissions = new[] { "app.read", "app.manage", "monitoring.read" } }));
        (await admin.PostAsJsonAsync("/api/admin-users", new { userName = "packer", displayName = "Packer", password = "a long enough password 1", roleIds = new[] { role }, enabled = true })).EnsureSuccessStatusCode();
        using (var db = await site.Sql()) await db.ExecuteAsync("update admin_user set must_change_password = false where user_name = 'packer'");
        using var packer = await site.SignIn("packer", "a long enough password 1");
        var part = await App(packer, "Part");
        var whole = await App(packer, "Whole", needs: [part]);
        Task<HttpResponseMessage> Change(int id, string name, string install) => packer.PutAsJsonAsync($"/api/applications/{id}", new { name, version = "1.0", types = new[] { Type(name, install) }, needs = id == whole ? new[] { part } : [] });
        (await Change(part, "Part", "add Part;exit 0")).EnsureSuccessStatusCode();
        var all = await Collection(admin, "Permission", []);
        Assert.Equal(HttpStatusCode.Forbidden, (await packer.PostAsJsonAsync("/api/deployments", new { appId = whole, collectionId = all })).StatusCode);
        await Deploy(admin, all, whole);
        Assert.Contains("permission to deploy", await Refused(await Change(whole, "Whole", "evil"), HttpStatusCode.Forbidden));
        Assert.Contains("permission to deploy", await Refused(await Change(part, "Part", "evil"), HttpStatusCode.Forbidden)); // reaches computers as a dependency
        Assert.Contains("already deployed", await Refused(await admin.PostAsJsonAsync("/api/deployments", new { appId = whole, collectionId = all }), HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Devices_only_get_content_that_is_deployed_to_them()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "SW-IN");
        using var other = await TestPc.Create(site, admin, "SW-OUT");
        var source = Path.Combine(site.Root, "content", "source", "secret");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "secret");
        await using var db = await site.Sql();
        var app = await Id(admin.PostAsJsonAsync("/api/applications", new { name = "Secret", types = new[] { Type("Secret", source: source) }, dpIds = new[] { await db.ExecuteScalarAsync<int>("select id from distribution_point where built_in") } }));
        await Ready("Secret");
        var manifest = await db.ExecuteScalarAsync<string>("select c.manifest from content c join package p on p.content_id = c.id where p.name = 'Secret'");
        await Deploy(admin, await Collection(admin, "Insiders", pc.Id), app);
        Assert.NotEmpty((await pc.Device.Client.Locate(manifest!)).Locations);
        Assert.Equal(HttpStatusCode.NotFound, (await Assert.ThrowsAsync<SiteException>(() => other.Device.Client.Locate(manifest!))).Status);
        Assert.Empty((await other.Device.CheckIn()).Software!.Apps);
        // Reports about somebody else's or unknown deployments change nothing
        await other.Device.Client.Report(new([new(999999, 1, "Succeeded", 0, null, DateTimeOffset.UtcNow)]));
    }

    [Theory]
    [InlineData("detection", "[]"), InlineData("detection", """[{"kind":"msi","path":"nonsense","test":"exists"}]"""), InlineData("detection", """[{"kind":"registry","path":"HKCU\\Software","test":"exists"}]"""),
     InlineData("detection", """[{"kind":"file","path":"x","test":"version","value":"new"}]"""), InlineData("install", "\"a\\nb\""), InlineData("timeoutMinutes", "0"), InlineData("source", "\"C:\\\\Windows\"")]
    public async Task Incomplete_applications_are_refused(string field, string value)
    {
        using var admin = await site.SignIn();
        var type = JsonSerializer.SerializeToNode(Type("X"))!.AsObject();
        type[field] = System.Text.Json.Nodes.JsonNode.Parse(value);
        await Refused(await admin.PostAsJsonAsync("/api/applications", new { name = "Refused " + field, types = new[] { type } }), HttpStatusCode.BadRequest);
        await using var db = await site.Sql();
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("select count(*)::int from application where name like 'Refused%'"));
    }

    [Fact]
    public async Task Installer_files_describe_themselves()
    {
        using var admin = await site.SignIn();
        var folder = Path.Combine(site.Root, "content", "source", "msi");
        Directory.CreateDirectory(folder);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "data", "sample.msi"), Path.Combine(folder, "sample.msi"));
        File.WriteAllText(Path.Combine(folder, "fake.msi"), "not an installer");
        var r = await admin.GetFromJsonAsync<JsonElement>("/api/sources/msi?path=" + Uri.EscapeDataString(Path.Combine(folder, "sample.msi")));
        Assert.Equal(("Lab Tool", "2.5.1", "Contoso GmbH", "{0F6A2B52-9C1D-4B7E-8E53-3B1D2C4F5A60}"), (r.GetProperty("name").GetString(), r.GetProperty("version").GetString(), r.GetProperty("publisher").GetString(), r.GetProperty("productCode").GetString()));
        await Refused(await admin.GetAsync("/api/sources/msi?path=" + Uri.EscapeDataString(Path.Combine(folder, "fake.msi"))), HttpStatusCode.BadRequest);
        await Refused(await admin.GetAsync("/api/sources/msi?path=" + Uri.EscapeDataString(site.Data.ConfigFile)), HttpStatusCode.BadRequest);
        // Damaged files must end in an error, not in a hang or crash
        var bytes = File.ReadAllBytes(Path.Combine(folder, "sample.msi"));
        for (var seed = 0; seed < 300; seed++)
        {
            var copy = bytes.ToArray();
            var random = new Random(seed);
            for (var i = 0; i < 20; i++) copy[random.Next(copy.Length)] = (byte)random.Next(256);
            try { Msi.Properties(new MemoryStream(copy)); } catch (InvalidDataException) { }
        }
    }
}

/// <summary>When the agent starts a task sequence by itself.</summary>
public sealed class SequenceStartTests
{
    [Fact]
    public async Task Starts_when_due_and_once()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var m = new FakeMachine();
            var (calls, staged) = (0, true);
            var e = new SoftwareEngine(m, dir, () => throw new IOException("no site"), (_, _) => throw new IOException(), _ => { }, (_, _) => { calls++; return Task.FromResult(staged); });
            SoftwarePolicy P(bool required, int done = 0) => new([], [new(1, null, null, false, required, m.Now.AddMinutes(-5), required ? m.Now.AddHours(1) : null, true, false, false, 1, done, new("Windows", "", true))], [], 60);
            e.Update(P(true), false);
            await e.Pass(default);
            Assert.Equal((0, SoftwareStates.Waiting), (calls, e.View().Single().State));
            Assert.Contains("erased", e.View().Single().Warning);
            m.Now = m.Now.AddHours(2);
            await e.Pass(default); await e.Pass(default);
            Assert.Equal((1, SoftwareStates.RestartNeeded, 1), (calls, e.View().Single().State, m.Restarts));
            m.BootTime = m.Now; // back in the old Windows: Windows PE did not work
            await e.Pass(default); await e.Pass(default);
            Assert.Equal((1, SoftwareStates.Failed), (calls, e.View().Single().State));
            e.Update(P(true, 1), false);
            await e.Pass(default);
            Assert.Equal((1, SoftwareStates.Succeeded), (calls, e.View().Single().State));

            e.Update(P(false), false);
            await e.Pass(default);
            Assert.Equal(1, calls);
            staged = false;
            Assert.Null(e.Request(1, false));
            await e.Pass(default);
            Assert.Equal((2, SoftwareStates.Running), (calls, e.View().Single().State));
            await e.Pass(default); // the sequence is over, so it is on offer again
            Assert.Equal((2, SoftwareStates.Available), (calls, e.View().Single().State));
        }
        finally { Directory.Delete(dir, true); }
    }
}
