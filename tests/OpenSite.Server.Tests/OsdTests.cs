using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using OpenSite.Agent;
using OpenSite.Boot;
using OpenSite.Protocol;
using OpenSite.Server.Api;
using Xunit;

namespace OpenSite.Server.Tests;

/// <summary>The rules by which a computer goes through a sequence, with steps that only pretend.</summary>
public sealed class RunnerTests
{
    readonly List<string> _ran = [];
    readonly Dictionary<string, Func<StepEnd>> _acts = [];
    string _disk = "";

    static OsdStep S(string id, string type = StepTypes.Command, bool go = false, OsdCondition? when = null, bool off = false, Dictionary<string, string>? settings = null, params OsdStep[] children) => new(id, type, id, off, go, when, settings, children);
    static OsdStep G(string id, bool go, OsdCondition? when, params OsdStep[] children) => S(id, StepTypes.Group, go, when, children: children);
    static OsdState State(params OsdStep[] steps) => new(new("site", 1, [], []), null, new(Guid.Empty, "n", "Test", null, steps, [], [new(7, "Seven", "", "", "", [], [], []), new(8, "Eight", "", "", "", [], [], [])], []), "secret", []);

    /// <summary>A new runner reads what the last one wrote, as after a restart.</summary>
    OsdRunner Runner(OsdState? s = null) => new(s ?? JsonSerializer.Deserialize(_disk, OsdJson.Default.OsdState)!, (step, _) =>
    {
        _ran.Add(step.Get("apps") is { Length: > 0 } a ? step.Id + a : step.Id);
        return Task.FromResult(_acts.TryGetValue(step.Id, out var f) ? f() : StepEnd.Done);
    }, (r, _) => Task.FromResult(r.Path == "there"), x => _disk = JsonSerializer.Serialize(x, OsdJson.Default.OsdState), (_, _) => { }, _ => { });
    static StepEnd Fail() => throw new StepException("no");
    string Ran => string.Join(" ", _ran);

    [Fact]
    public async Task Failure_stops_unless_the_step_or_a_group_continues()
    {
        _acts["b"] = _acts["d"] = _acts["f"] = Fail;
        var r = Runner(State(S("a"), S("b", go: true), G("g", true, null, S("c"), G("inner", false, null, S("d"), S("x")), S("y")), S("e"), S("f"), S("z")));
        Assert.Equal(RunEnd.Failed, await r.Run(default));
        Assert.Equal("a b c d e f", Ran);
        Assert.Equal("f: no", r.Error);
    }

    [Fact]
    public async Task Conditions_and_switched_off_steps()
    {
        static OsdCondition V(string test, string? value) => new("variable", Variable: "Model", Test: test, Value: value);
        var state = State(S("a", when: V("equals", "%Other%")), S("b", when: new("none", [V("equals", "x1")])), G("g", false, V("missing", null), S("c")), S("d", off: true), G("h", false, null, S("e", when: new("all", [V("exists", null), new("rule", Rule: new("file", "there", null, "exists", null, false))]))),
            S("f", when: new("any", [new("variable", Variable: "Ver", Test: "version", Value: "10.2"), V("not-equals", "X1")])), S("i", when: new("variable", Variable: "Ver", Test: "version", Value: "9.9.9")));
        var r = Runner(state with { Variables = new() { ["model"] = "X1", ["other"] = "x1", ["Ver"] = "10.1" } });
        Assert.Equal(RunEnd.Succeeded, await r.Run(default));
        Assert.Equal("a e i", Ran);
        Assert.Equal("X1-%Unknown%", r.Expand("%MODEL%-%Unknown%"));
    }

    [Fact]
    public async Task Restarts_go_on_with_the_right_step()
    {
        var setups = 0;
        _acts["setup"] = () => ++setups == 1 ? StepEnd.Repeat : StepEnd.Done;
        _acts["apps"] = () => StepEnd.Restart;
        Assert.Equal(RunEnd.Restart, await Runner(State(S("setup"), S("apps", StepTypes.App, settings: new() { ["apps"] = "7,8" }), S("last"))).Run(default));
        Assert.Equal(RunEnd.Restart, await Runner().Run(default));
        Assert.Equal(RunEnd.Restart, await Runner().Run(default));
        Assert.Equal(RunEnd.Succeeded, await Runner().Run(default));
        Assert.Equal("setup setup apps7 apps8 last", Ran);
    }

    [Fact]
    public async Task An_unexpected_restart_counts_as_a_failure_and_never_repeats_the_step()
    {
        using var power = new CancellationTokenSource();
        _acts["wipe"] = () => { power.Cancel(); throw new OperationCanceledException(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner(State(S("wipe"), S("next"))).Run(power.Token));
        var again = Runner();
        Assert.Equal(RunEnd.Failed, await again.Run(default));
        Assert.Contains("unexpectedly", again.Error);
        Assert.Equal("wipe", Ran);
    }

    [Theory, InlineData("10.0.0.5", "24", "10.0.0.1", "10.0.0.2, 10.0.0.3", "corp.example.com", true), InlineData("10.0.0.5", "24", "", "10.0.0.2", "", true), InlineData("10.0.0.5; calc", "24", "", "10.0.0.2", "", false), InlineData("10.5", "24", "", "10.0.0.2", "", false),
        InlineData("10.0.0.5", "33", "", "10.0.0.2", "", false), InlineData("10.0.0.5", "24", "", "", "", false), InlineData("10.0.0.5", "24", "", "10.0.0.2", "a'; calc", false), InlineData("%FixedAddress%", "24", "", "10.0.0.2", "", false)]
    public void Network_settings_are_checked_on_the_computer(string address, string prefix, string gateway, string dns, string suffix, bool good)
    {
        if (good) Assert.Equal(address, NetworkValues.Check(address, prefix, gateway, dns, suffix).Address);
        else Assert.Throws<StepException>(() => NetworkValues.Check(address, prefix, gateway, dns, suffix));
    }

    [Fact]
    public void An_image_keeps_its_own_setup_script()
    {
        if (!OperatingSystem.IsWindows()) return; // the agent only runs on Windows and uses its paths
        var drive = Path.Combine(Path.GetTempPath(), "opensite-" + Guid.NewGuid().ToString("N"));
        var scripts = Path.Combine(drive, "Windows", "Setup", "Scripts");
        var file = Path.Combine(scripts, "SetupComplete.cmd");
        try
        {
            SetupScript.Add(drive);
            Assert.Equal(2, Directory.GetFiles(scripts).Length);
            SetupScript.Remove(drive);
            Assert.Empty(Directory.GetFiles(scripts));
            File.WriteAllBytes(file, [.. "echo "u8, 0xE9, 13, 10]); // not UTF-8
            SetupScript.Add(drive);
            SetupScript.Add(drive);
            Assert.StartsWith("call \"%~dp0OpenSiteStart.cmd\"\r\necho ", File.ReadAllText(file, Encoding.Latin1));
            SetupScript.Remove(drive);
            Assert.Equal([.. "echo "u8, 0xE9, 13, 10], File.ReadAllBytes(file));
            Assert.Single(Directory.GetFiles(scripts));
        }
        finally { Directory.Delete(drive, true); }
    }

    [Theory, InlineData("PC-5CD1234XYZ-LONGER", "PC-5CD1234XYZ-L"), InlineData("12345", "PC-12345"), InlineData("  ü ", "PC"), InlineData("ab_c d-", "ABCD")]
    public void Computer_names_become_valid(string wanted, string name) => Assert.Equal(name, Unattend.Name(wanted));

    [Fact]
    public void Setup_answers_are_escaped_and_carry_the_agent_command()
    {
        XNamespace u = "urn:schemas-microsoft-com:unattend";
        var x = XDocument.Load(new MemoryStream(Unattend.Build(new("PC1", "pw", null, "A & B <x>", null, "UTC", "de-DE", null, "x64"))));
        Assert.Equal("A & B <x>", x.Descendants(u + "RegisteredOwner").Single().Value);
        Assert.Equal("cmd.exe /d /c \"\"%SystemDrive%\\Program Files\\OpenSite Agent\\opensite-agent.exe\" osd-register\"", x.Descendants(u + "Path").Single().Value);
        Assert.Empty(x.Descendants(u + "ProductKey"));
        Assert.Equal("pwAdministratorPassword", Encoding.Unicode.GetString(Convert.FromBase64String(x.Descendants(u + "AdministratorPassword").Single().Element(u + "Value")!.Value)));
        Assert.Empty(x.Descendants(u + "LocalAccount"));
        Assert.All(x.Descendants(u + "component"), c => Assert.Equal("amd64", c.Attribute("processorArchitecture")!.Value));
    }

    [Theory]
    [InlineData(null, null, "en-GB", "en-GB", "en-GB", "en-GB")]
    [InlineData("de-DE", null, "en-US", "de-DE", "de-DE", "en-US")]
    [InlineData("de-DE", "0409:00000409", "en-US", "0409:00000409", "de-DE", "en-US")]
    [InlineData("", "", null, "en-US", "en-US", null)]
    public void Windows_never_has_to_ask_for_region_or_keyboard(string? region, string? keyboard, string? image, string input, string locale, string? shown)
    {
        XNamespace u = "urn:schemas-microsoft-com:unattend";
        var x = XDocument.Load(new MemoryStream(Unattend.Build(new("PC1", "pw", null, null, null, null, region, keyboard, "x64", image))));
        Assert.Equal(input, x.Descendants(u + "InputLocale").Single().Value);
        Assert.Equal(locale, x.Descendants(u + "SystemLocale").Single().Value);
        Assert.Equal(locale, x.Descendants(u + "UserLocale").Single().Value);
        Assert.Equal(shown, x.Descendants(u + "UILanguage").SingleOrDefault()?.Value);
    }

    [Theory, InlineData("Default system UI language : en-US", "en-US"), InlineData("  Default system UI language : zh-Hans-CN ", "zh-Hans-CN"), InlineData("System locale : de-DE", null), InlineData("", null)]
    public void The_language_of_an_image_is_read_from_dism(string line, string? language) => Assert.Equal(language, Unattend.LanguageIn(line));
}

/// <summary>Network boot over real sockets on the loopback address.</summary>
public sealed class BootTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "opensite-boot-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    sealed class Site(ChunkStore store) : IBootSite
    {
        public ConcurrentQueue<PxeQuestion> Asked { get; } = [];
        public Task<PxeAnswer?> Ask(PxeQuestion q, CancellationToken ct) { Asked.Enqueue(q); return Task.FromResult(q.Mac == "52:54:00:12:34:56" ? new PxeAnswer(5, true, "Win\n${evil}") : null); }
        public byte[]? ReadFile(string name) => name == BootService.Agent ? [1, 2, 3] : Enumerable.Range(0, 3000).Select(i => (byte)i).ToArray();
        public ChunkStore Store => store;
        public Task<string[]> SiteAddresses(IPAddress local, CancellationToken ct) => Task.FromResult(new[] { "192.0.2.1" });
    }

    static byte[] Discover(byte lastMac, byte arch, Guid id)
    {
        var b = new byte[240];
        (b[0], b[1], b[2], b[4]) = (1, 1, 6, 0x77);
        new byte[] { 0x52, 0x54, 0, 0x12, 0x34, lastMac }.CopyTo(b, 28);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(236), 0x63825363);
        return [.. b, 53, 1, 1, 60, 9, .. "PXEClient"u8, 93, 2, 0, arch, 97, 17, 0, .. id.ToByteArray(), 255];
    }
    static int FreeUdp() { using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); return ((IPEndPoint)u.Client.LocalEndPoint!).Port; }
    static async Task<byte[]?> Answer(UdpClient u, int ms = 3000) { using var t = new CancellationTokenSource(ms); try { return (await u.ReceiveAsync(t.Token)).Buffer; } catch (OperationCanceledException) { return null; } }

    [Fact]
    public async Task A_computer_gets_from_dhcp_to_the_image()
    {
        var store = new ChunkStore(Path.Combine(_dir, "store"));
        var data = RandomNumberGenerator.GetBytes(100_000);
        var parts = new List<ChunkRef>();
        foreach (var p in data.Chunk(40_000)) { var hash = ChunkStore.Hash(p); await store.Write(hash, p); parts.Add(new(hash, p.Length)); }
        var list = new Manifest([new("image.wim", data.Length, [.. parts])]).ToBytes();
        var manifest = ChunkStore.Hash(list);
        await store.Write(manifest, list);
        var ports = new BootPorts(FreeUdp(), FreeUdp(), FreeUdp(), FreeUdp(), true);
        var site = new Site(store);
        var boot = new BootService(site, NullLogger.Instance, ports);
        using var stop = new CancellationTokenSource();
        var run = boot.Run(stop.Token);
        boot.Apply(new(0, [new(5, manifest, 1)], [], new("site", 8643, [9], [])));
        for (var i = 0; i < 100 && boot.Status?.StartsWith("Ready") != true; i++) await Task.Delay(50);
        Assert.StartsWith("Ready", boot.Status);

        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var dhcp = new IPEndPoint(IPAddress.Loopback, ports.Dhcp);
        var id = Guid.NewGuid();
        await u.SendAsync(Discover(0x56, 7, id), dhcp);
        var offer = await Answer(u);
        Assert.NotNull(offer);
        Assert.Equal(0x77, offer[4]);
        Assert.Equal([0, 0, 0, 0, 127, 0, 0, 1], offer[16..24]); // gives no address, only the server to boot from
        Assert.StartsWith(BootService.Shim + "\0", Encoding.ASCII.GetString(offer, 108, 128));
        Assert.Contains(id.ToString().ToUpperInvariant(), site.Asked.First().Ids);
        await u.SendAsync(Discover(0x57, 7, id), dhcp); // another computer
        Assert.Null(await Answer(u, 700));
        await u.SendAsync(Discover(0x56, 0, id), dhcp); // legacy BIOS
        await u.SendAsync(new byte[] { 1, 1, 6 }, dhcp);
        Assert.Null(await Answer(u, 700));

        async Task<byte[]> Tftp(string file)
        {
            using var t = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            await t.SendAsync((byte[])[0, 1, .. Encoding.ASCII.GetBytes($"{file}\0octet\0blksize\01000\0tsize\00\0")], new IPEndPoint(IPAddress.Loopback, ports.Tftp));
            var all = new List<byte>();
            while (true)
            {
                using var limit = new CancellationTokenSource(5000);
                var r = await t.ReceiveAsync(limit.Token);
                if (r.Buffer[1] == 5) return [];
                await t.SendAsync((byte[])[0, 4, r.Buffer[1] == 6 ? (byte)0 : r.Buffer[2], r.Buffer[1] == 6 ? (byte)0 : r.Buffer[3]], r.RemoteEndPoint);
                if (r.Buffer[1] == 6) continue;
                all.AddRange(r.Buffer[4..]);
                if (r.Buffer.Length < 1004) return [.. all];
            }
        }
        Assert.Equal(site.ReadFile("x"), await Tftp(BootService.Shim)); // three full blocks and an empty one
        Assert.Empty(await Tftp("../../etc/passwd"));
        Assert.Contains($"http://127.0.0.1:{ports.Http}/boot/script", Encoding.ASCII.GetString(await Tftp("autoexec.ipxe")));

        using var http = new HttpClient { BaseAddress = new($"http://127.0.0.1:{ports.Http}") };
        var script = await http.GetStringAsync($"/boot/script?mac=52-54-00-12-34-56&id={id}");
        Assert.Contains("/boot/image/5/boot.wim", script);
        Assert.DoesNotContain("${evil}", script);
        Assert.DoesNotContain("wimboot", await http.GetStringAsync("/boot/script?mac=52-54-00-12-34-57"));
        Assert.Equal(data, await http.GetByteArrayAsync("/boot/image/5/boot.wim"));
        Assert.Equal(["192.0.2.1"], (await http.GetFromJsonAsync("/boot/opensite.json", ProtocolJson.Default.BootConfig))!.Addresses);
        foreach (var bad in new[] { "/boot/image/6/boot.wim", "/boot/../x", "/", "/boot/image/boot.wim" }) Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(bad)).StatusCode);
        boot.Apply(null);
        for (var i = 0; i < 100 && boot.Status is not null; i++) await Task.Delay(50);
        Assert.Null(boot.Status);
        stop.Cancel();
        await run;
    }
}

public sealed class OsdTests(SiteFixture site) : IClassFixture<SiteFixture>
{
    static Task<JsonElement> Json(HttpResponseMessage r) => ContentTests.Json(r);
    static async Task<string> Refused(HttpResponseMessage r, HttpStatusCode code = HttpStatusCode.BadRequest) { var t = await r.Content.ReadAsStringAsync(); Assert.True(code == r.StatusCode, $"{r.StatusCode}: {t}"); return JsonDocument.Parse(t).RootElement.GetProperty("error").GetString()!; }
    static async Task<int> Id(Task<HttpResponseMessage> r) => (await Json(await r)).GetProperty("id").GetInt32();

    /// <summary>A file with a real header and description, but no Windows in it.</summary>
    static byte[] FakeWim(int filler, params string[] names)
    {
        var xml = Encoding.Unicode.GetBytes("\uFEFF<WIM>" + string.Concat(names.Select((n, i) => $"<IMAGE INDEX=\"{i + 1}\"><NAME>{n}</NAME><TOTALBYTES>1000</TOTALBYTES><WINDOWS><ARCH>9</ARCH><EDITIONID>Enterprise</EDITIONID><VERSION><MAJOR>10</MAJOR><MINOR>0</MINOR><BUILD>26100</BUILD><SPBUILD>1</SPBUILD></VERSION><LANGUAGES><LANGUAGE>en-US</LANGUAGE></LANGUAGES></WINDOWS></IMAGE>")) + "</WIM>");
        var b = new byte[208 + filler + xml.Length];
        "MSWIM\0\0\0"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(40), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(42), 1);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(72), xml.Length);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(80), 208 + filler);
        new Random(filler).NextBytes(b.AsSpan(208, filler));
        xml.CopyTo(b, 208 + filler);
        return b;
    }

    async Task<int> Image(HttpClient admin, string kind, string name, params string[] editions)
    {
        var path = Path.Combine(site.Root, "content", "source", name + ".wim");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, FakeWim(300_000 + name.Length, editions));
        await using var db = await site.Sql();
        var id = await Id(admin.PostAsJsonAsync("/api/images/" + kind, new { name, source = path, dpIds = new[] { await db.ExecuteScalarAsync<int>("select id from distribution_point where built_in") } }));
        for (var i = 0; i < 150; i++, await Task.Delay(200)) if (await db.ExecuteScalarAsync<bool>("select exists (select 1 from package_status s join package p on p.id = s.package_id where p.image_id = @id and s.state = 'Complete')", new { id })) return id;
        throw new Exception("The image was not read.");
    }

    static object Step(string id, string type, Dictionary<string, string>? settings = null, object[]? children = null, bool disabled = false) => new { id, type, name = id, settings, children, disabled };
    static object[] Steps(int image) => [Step("disk", "partition-disk"), Step("os", "apply-image", new() { ["image"] = image.ToString(), ["index"] = "1" }), Step("win", "windows-settings", new() { ["computerName"] = "PC-%SerialNumber%" }), Step("agent", "setup-agent")];
    static readonly Dictionary<string, string> Password = new() { ["win/adminPassword"] = "lab password 1" };

    async Task<int> Collection(HttpClient admin, string name, params int[] devices)
    {
        await using var db = await site.Sql();
        return await Id(admin.PostAsJsonAsync("/api/collections", new { name, limitingId = await db.ExecuteScalarAsync<int>("select id from collection where built_in and not unknown and not users"), rules = devices.Select(d => new { kind = "direct", deviceId = d }) }));
    }

    SiteClient Pe(string? secret = null) => secret is null ? new("localhost", site.Port, new Pki(site.Data).CaPublic) : SiteClient.ForRun("localhost", site.Port, new Pki(site.Data).CaPublic, secret, null);
    static OsdIdentity Pc(string mac, string? hardware = null) => new(hardware ?? Guid.NewGuid().ToString().ToUpperInvariant(), [mac], "MINWINPC", "SN1", "Contoso", "M1", "x64", ["10.0.0.9"]);
    static async Task<string> Says(HttpStatusCode code, Func<Task> work) { var e = await Assert.ThrowsAsync<SiteException>(work); Assert.Equal(code, e.Status); return e.Message; }

    [Fact]
    public async Task From_import_to_an_enrolled_device()
    {
        using var admin = await site.SignIn();
        var boot = await Image(admin, "boot", "PE", "Windows PE");
        var os = await Image(admin, "os", "Win11", "Pro", "Enterprise");
        var row = (await admin.GetFromJsonAsync<JsonElement>("/api/images/os")).EnumerateArray().Single(i => i.GetProperty("id").GetInt32() == os);
        Assert.Equal("Enterprise", row.GetProperty("editions")[1].GetProperty("name").GetString());
        Assert.DoesNotContain("Win11", (await admin.GetStringAsync("/api/packages")));

        var sequence = await Id(admin.PostAsJsonAsync("/api/task-sequences", new { name = "Lab Windows", bootImageId = boot, steps = Steps(os), secrets = Password }));
        var text = await admin.GetStringAsync($"/api/task-sequences/{sequence}");
        Assert.Contains("win/adminPassword", text);
        Assert.DoesNotContain("lab password", text);
        // Saved again without the password: it is kept
        await Json(await admin.PutAsJsonAsync($"/api/task-sequences/{sequence}", new { name = "Lab Windows", bootImageId = boot, steps = Steps(os) }));
        Assert.Contains("task sequence uses", await Refused(await admin.DeleteAsync($"/api/images/os/{os}"), HttpStatusCode.Conflict));

        var device = await Id(admin.PostAsJsonAsync("/api/devices/import", new { name = "lab-pc1", mac = "02-00-00-00-00-01" }));
        Assert.Contains("already knows", await Refused(await admin.PostAsJsonAsync("/api/devices/import", new { name = "other", mac = "020000000001" }), HttpStatusCode.Conflict));
        var collection = await Collection(admin, "Rebuild", device);
        var body = new { sequenceId = sequence, collectionId = collection, required = true };
        Assert.Contains("erase 1 computers", await Refused(await admin.PostAsJsonAsync("/api/osd-deployments", body), HttpStatusCode.Conflict));
        await Refused(await admin.PostAsJsonAsync("/api/osd-deployments", new { body.sequenceId, body.collectionId, body.required, confirmDevices = 2 }), HttpStatusCode.Conflict);
        var deployment = await Id(admin.PostAsJsonAsync("/api/osd-deployments", new { body.sequenceId, body.collectionId, body.required, confirmDevices = 1 }));

        var me = Pc("02:00:00:00:00:01");
        using var pe = Pe();
        var offers = await pe.Offers(new(me, null));
        Assert.Equal("LAB-PC1", offers.Computer);
        Assert.True(Assert.Single(offers.Items).Required);
        Assert.Empty((await pe.Offers(new(Pc("02:00:00:00:00:02"), null))).Items);

        // A protected collection wins over every deployment
        var safe = await Collection(admin, "Servers", device);
        await Json(await admin.PutAsJsonAsync($"/api/collections/{safe}/protected", new { @protected = true }));
        Assert.Empty((await pe.Offers(new(me, null))).Items);
        Assert.Contains("no longer offered", await Says(HttpStatusCode.BadRequest, () => pe.StartRun(new(me, null, deployment, new string('n', 32)))));
        await Json(await admin.PutAsJsonAsync($"/api/collections/{safe}/protected", new { @protected = false }));

        // The image is out of this computer's reach: refused while the disk is still intact, and offered again afterwards
        await using (var db = await site.Sql())
        {
            await db.ExecuteAsync("create temp table keep as select * from boundary_group_dp; delete from boundary_group_dp");
            Assert.Contains("Win11. Check the distribution", await Says(HttpStatusCode.BadRequest, () => pe.StartRun(new(me, null, deployment, new string('n', 32)))));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("select count(*)::int from osd_run where device_id = @device", new { device }));
            await db.ExecuteAsync("insert into boundary_group_dp select * from keep");
        }

        var nonce = Guid.NewGuid().ToString("N");
        var start = await pe.StartRun(new(me, null, deployment, nonce));
        using var ca = new Pki(site.Data).CaPublic;
        Assert.ThrowsAny<Exception>(() => Trust.OpenJob(start.Job, ca, "another nonce"));
        var job = Trust.OpenJob(start.Job, ca, nonce);
        Assert.Equal("LAB-PC1", job.ComputerName);
        Assert.DoesNotContain("lab password", JsonSerializer.Serialize(job));
        Assert.Empty((await pe.Offers(new(me, null))).Items); // it is running

        using var run = Pe(start.Secret);
        Assert.Equal("lab password 1", await run.Secret("win", "adminPassword"));
        await Says(HttpStatusCode.NotFound, () => run.Secret("win", "productKey"));
        await Says(HttpStatusCode.Unauthorized, () => pe.Secret("win", "adminPassword"));

        // BitLocker: the recovery password goes to the site, and every look at it is on record
        var recovery = string.Join('-', Enumerable.Repeat("123456", 8));
        var bitlocker = Guid.NewGuid().ToString("B").ToUpperInvariant();
        await run.SaveRecoveryKey(new("C:", bitlocker, recovery));
        await run.SaveRecoveryKey(new("C:", bitlocker, recovery)); // a repeated step
        await Says(HttpStatusCode.BadRequest, () => run.SaveRecoveryKey(new("C:", bitlocker, "123456")));
        await Says(HttpStatusCode.Unauthorized, () => pe.SaveRecoveryKey(new("C:", bitlocker, recovery)));
        var keys = await admin.GetStringAsync("/api/recovery-keys");
        Assert.Contains(bitlocker.Trim('{', '}'), keys);
        Assert.DoesNotContain(recovery, keys);
        var saved = Assert.Single(JsonDocument.Parse(keys).RootElement.EnumerateArray());
        Assert.Equal("LAB-PC1", saved.GetProperty("device").GetString());
        Assert.Contains(recovery, await (await admin.PostAsync($"/api/recovery-keys/{saved.GetProperty("id").GetInt32()}/read", null)).Content.ReadAsStringAsync());
        await using (var db = await site.Sql()) Assert.Equal(1, await db.ExecuteScalarAsync<int>("select count(*)::int from audit_log where action = 'Read recovery password' and object_name = 'LAB-PC1'"));

        // Downloads the image with nothing but the ticket
        var image = Assert.Single(job.Images);
        var access = await run.Locate(image.Manifest);
        using (var from = SiteClient.ForContent(access.Locations[0], ca, null, access.Ticket))
            await ContentDownload.ToFolder(from, image.Manifest, Path.Combine(site.Root, "applied"), [], (_, _) => { }, default);
        Assert.Equal(File.ReadAllBytes(Path.Combine(site.Root, "content", "source", "Win11.wim")), File.ReadAllBytes(Path.Combine(site.Root, "applied", image.File)));
        var other = (await admin.GetFromJsonAsync<JsonElement>("/api/images/boot")).EnumerateArray().First(); // the ticket is for one manifest
        using (var wrong = SiteClient.ForContent(access.Locations[0], ca, null, access.Ticket with { Signature = new byte[64] })) await Assert.ThrowsAsync<SiteException>(() => wrong.OpenManifest(image.Manifest, default));
        await Says(HttpStatusCode.NotFound, () => run.Locate(new string('a', 64)));

        await run.Progress(new("Running", 2, 4, "os: Applying", 40, "line one\n"));
        await run.Progress(new("Running", 4, 4, "agent", null, "line two\n"));
        var runs = (await admin.GetFromJsonAsync<JsonElement>("/api/osd-runs")).EnumerateArray().Single(r => r.GetProperty("deviceId").GetInt32() == device);
        Assert.Contains("line one\\nline two", await admin.GetStringAsync($"/api/osd-runs/{runs.GetProperty("id").GetString()}/log"));

        // Enrols as the same device, whatever name and hardware the new Windows reports
        using (var agent = await FakeDevice.Enroll(site, await run.EnrollToken(), "PC-SN1", me.HardwareId))
        {
            await using var db = await site.Sql();
            Assert.Equal(device, await db.ExecuteScalarAsync<int>("select id from device where uid = @DeviceId", new { agent.Enrolled.DeviceId }));
        }
        await run.Progress(new("Succeeded", 4, 4, "Finished", null, ""));
        await Says(HttpStatusCode.Unauthorized, () => run.Secret("win", "adminPassword")); // the secret died with the run
        Assert.Empty((await pe.Offers(new(me, null))).Items);                                // and is not erased twice
        var seen = (await admin.GetFromJsonAsync<JsonElement>($"/api/deployments/{deployment}/devices")).EnumerateArray().Single();
        Assert.Equal("Succeeded", seen.GetProperty("state").GetString());
        await Json(await admin.PostAsync($"/api/devices/{device}/allow-osd", null));
        Assert.Single((await pe.Offers(new(me, null))).Items);
    }

    [Fact]
    public async Task Unknown_computers_only_when_allowed_and_never_required()
    {
        using var admin = await site.SignIn();
        var boot = await Image(admin, "boot", "PE unknown", "Windows PE");
        var os = await Image(admin, "os", "Win unknown", "Pro");
        var sequence = await Id(admin.PostAsJsonAsync("/api/task-sequences", new { name = "For unknown", bootImageId = boot, steps = Steps(os), secrets = Password }));
        await using var db = await site.Sql();
        var unknown = await db.ExecuteScalarAsync<int>("select id from collection where unknown");
        Assert.Contains("any computer", await Refused(await admin.PostAsJsonAsync("/api/osd-deployments", new { sequenceId = sequence, collectionId = unknown, required = true, confirmDevices = 0 })));
        var deployment = await Id(admin.PostAsJsonAsync("/api/osd-deployments", new { sequenceId = sequence, collectionId = unknown, required = false }));
        using var pe = Pe();
        var me = Pc("02:00:00:00:00:11");
        Assert.Empty((await pe.Offers(new(me, null))).Items);
        await Refused(await admin.PutAsJsonAsync("/api/osd-settings", new { unknownComputers = true, password = "short", maxRequired = 25, runHours = 12 }));
        await Json(await admin.PutAsJsonAsync("/api/osd-settings", new { unknownComputers = true, password = "boot password", maxRequired = 25, runHours = 12 }));
        try
        {
            Assert.True((await pe.Offers(new(me, null))).PasswordNeeded);
            await Says(HttpStatusCode.BadRequest, () => pe.Offers(new(me, "wrong password")));
            await Says(HttpStatusCode.BadRequest, () => pe.StartRun(new(me, null, deployment, new string('n', 32))));
            Assert.Equal(deployment, Assert.Single((await pe.Offers(new(me, "boot password"))).Items).Deployment);
            await pe.StartRun(new(me, "boot password", deployment, new string('n', 32)));
            var device = await db.QuerySingleAsync<(int Id, string Name)>("select id, name from device where hardware_id = @HardwareId", new { me.HardwareId });
            Assert.Equal("MINWINPC", device.Name);
            Assert.Contains("MINWINPC", await admin.GetStringAsync($"/api/deployments/{deployment}/devices"));
            Assert.Empty((await pe.Offers(new(me, "boot password"))).Items); // known from now on
            // A run that nobody hears from again ends by itself
            await db.ExecuteAsync("update osd_run set expires_at = now() - interval '1 minute' where device_id = @Id", new { device.Id });
            await OsdService.Expire(db);
            Assert.Equal("Failed", await db.ExecuteScalarAsync<string>("select state from osd_run where device_id = @Id", new { device.Id }));
        }
        finally { await admin.PutAsJsonAsync("/api/osd-settings", new { unknownComputers = false, password = "", maxRequired = 25, runHours = 12 }); }
    }

    [Fact]
    public async Task Earlier_versions_of_an_image_can_be_used_again()
    {
        using var admin = await site.SignIn();
        var boot = await Image(admin, "boot", "PE versions", "Windows PE");
        var os = await Image(admin, "os", "Win versions", "Pro", "Enterprise");
        await using var db = await site.Sql();
        var path = Path.Combine(site.Root, "content", "source", "Win versions.wim");
        async Task<JsonElement[]> Versions() => (await admin.GetFromJsonAsync<JsonElement>($"/api/images/os/{os}/versions")).EnumerateArray().ToArray();
        int Current(JsonElement[] l) => l.Single(v => v.GetProperty("current").GetBoolean()).GetProperty("number").GetInt32();
        async Task Update(int size, int expect, params string[] editions)
        {
            File.WriteAllBytes(path, FakeWim(size, editions));
            (await admin.PostAsync($"/api/images/os/{os}/update", null)).EnsureSuccessStatusCode();
            for (var i = 0; ; i++, await Task.Delay(100))
            {
                if (await db.ExecuteScalarAsync<string>("select state from package where image_id = @os", new { os }) == "Ready" && Current(await Versions()) == expect) return;
                Assert.True(i < 200, "The new version was not read.");
            }
        }
        await Update(310_000, 2, "Pro");
        await Update(320_000, 3, "Pro", "Enterprise");
        (await admin.PutAsJsonAsync($"/api/images/os/{os}/versions/1", new { note = "The good one", pinned = true })).EnsureSuccessStatusCode();
        for (var n = 4; n <= 6; n++) await Update(330_000 + n * 1000, n, "Pro", "Enterprise");
        for (var i = 0; i < 100 && (await Versions()).Length != 4; i++) await Task.Delay(100);
        Assert.Equal([6, 5, 4, 1], (await Versions()).Select(v => v.GetProperty("number").GetInt32())); // three, and the one that is always kept

        (await admin.PostAsync($"/api/images/os/{os}/versions/1/use", null)).EnsureSuccessStatusCode();
        Assert.Equal(1, Current(await Versions()));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/images/os/{os}/versions/1")).StatusCode);
        (await admin.DeleteAsync($"/api/images/os/{os}/versions/5")).EnsureSuccessStatusCode();

        // A version without the edition that a sequence installs is refused, and an earlier file is recognised
        await Update(345_000, 7, "Pro");
        await Update(334_000, 4, "Pro", "Enterprise");
        var steps = Steps(os);
        steps[1] = Step("os", "apply-image", new() { ["image"] = os.ToString(), ["index"] = "2" });
        await Id(admin.PostAsJsonAsync("/api/task-sequences", new { name = "Second edition", bootImageId = boot, steps, secrets = Password }));
        Assert.Contains("edition number 2", await Refused(await admin.PostAsync($"/api/images/os/{os}/versions/7/use", null), HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Sequences_that_cannot_work_are_refused()
    {
        using var admin = await site.SignIn();
        var boot = await Image(admin, "boot", "PE rules", "Windows PE");
        var os = await Image(admin, "os", "Win rules", "Pro");
        async Task<string> No(object[] steps, Dictionary<string, string>? secrets = null) => await Refused(await admin.PostAsJsonAsync("/api/task-sequences", new { name = "Bad", bootImageId = boot, steps, secrets = secrets ?? Password }));
        var good = Steps(os);
        Assert.Contains("no active step", await No([]));
        Assert.Contains("exactly one", await No([good[0], good[2], good[3]]));
        Assert.Contains("sign in", await No(good, []));
        Assert.Contains("must come before Apply", await No([good[1], good[0], good[2], good[3]]));
        Assert.Contains("before Setup", await No([good[0], good[1], good[3], good[2]]));
        Assert.Contains("after Setup", await No([good[0], good[1], good[2], Step("r", "restart"), good[3]]));
        Assert.Contains("no active step", await No([Step("g", "group", children: good, disabled: true)]));
        Assert.Contains("same ID", await No([.. good, Step("disk", "restart")]));
        Assert.Contains("sent separately", await No([.. good, Step("j", "join-domain", new() { ["domain"] = "a.b", ["user"] = "u", ["password"] = "secret" })]));
        Assert.Contains("no longer exists", await No([.. good, Step("app", "install-application", new() { ["apps"] = "99999" })]));
        var personal = await Id(admin.PostAsJsonAsync("/api/applications", new { name = "Personal", version = "1", types = new[] { new { name = "Type", install = "setup.exe", asUser = true, detection = new[] { new { kind = "registry", path = @"HKCU\Software\Personal", test = "exists" } } } } }));
        Assert.Contains("signed-in user", await No([.. good, Step("app", "install-application", new() { ["apps"] = personal.ToString() })]));
        Assert.Contains("edition", await No([good[0], Step("os", "apply-image", new() { ["image"] = os.ToString(), ["index"] = "4" }), good[2], good[3]]));
        Assert.Contains("product key", await No(good, new(Password) { ["win/productKey"] = "nope" }));
        Assert.Contains("set by the task sequence", await No([.. good, Step("v", "set-variable", new() { ["variable"] = "OSDrive", ["value"] = "C:" })]));
        Assert.Contains("x64", await Refused(await admin.PostAsJsonAsync("/api/images/boot", new { name = "bad index", source = Path.Combine(site.Root, "content", "source", "PE rules.wim"), bootIndex = 3 })));
        File.WriteAllText(Path.Combine(site.Root, "content", "source", "text.wim"), "hello");
        Assert.Contains("not a Windows image", await Refused(await admin.PostAsJsonAsync("/api/images/os", new { name = "text", source = Path.Combine(site.Root, "content", "source", "text.wim") })));
    }

    [Fact]
    public async Task A_large_required_deployment_is_refused()
    {
        using var admin = await site.SignIn();
        var boot = await Image(admin, "boot", "PE limit", "Windows PE");
        var os = await Image(admin, "os", "Win limit", "Pro");
        var sequence = await Id(admin.PostAsJsonAsync("/api/task-sequences", new { name = "Limit", bootImageId = boot, steps = Steps(os), secrets = Password }));
        var ids = new List<int>();
        for (var i = 0; i < 26; i++) ids.Add(await Id(admin.PostAsJsonAsync("/api/devices/import", new { name = "bulk-" + i, mac = $"0200000001{i:X2}" })));
        var collection = await Collection(admin, "Too many", [.. ids]);
        Assert.Contains("at most 25", await Refused(await admin.PostAsJsonAsync("/api/osd-deployments", new { sequenceId = sequence, collectionId = collection, required = true, confirmDevices = 26 })));
        await Json(await admin.PostAsJsonAsync("/api/osd-deployments", new { sequenceId = sequence, collectionId = collection, required = false }));
    }

    static OsdStep One(string type, params (string, string)[] settings) => new(type + Guid.NewGuid().ToString("N")[..6], type, type, Settings: settings.ToDictionary(s => s.Item1, s => s.Item2));

    [Fact]
    public void The_shape_of_a_sequence_follows_from_its_steps()
    {
        OsdStep disk = One("partition-disk"), image = One("apply-image", ("image", "1"), ("index", "1")), setup = One("setup-agent"), app = One("install-application", ("apps", "1")), join = One("join-domain", ("domain", "a.b"), ("user", "u")),
            prepare = One("prepare-capture"), capture = One("capture-image", ("name", "Gold")), command = One("run-command", ("command", "x")), pe = One("restart", ("target", "winpe")), drivers = One("auto-apply-drivers");
        SequenceRules.Shape Of(params OsdStep[] s) => SequenceRules.Check(s, [join.Id + "/password"]);
        string No(params OsdStep[] s) => Assert.Throws<InputException>(() => Of(s)).Message;
        Assert.Equal(new(true, false, false), Of(command, disk, image, drivers, setup, join));
        Assert.Equal(new(true, false, true), Of(disk, image, setup, join, app, prepare, command, capture));
        Assert.Equal(new(false, true, true), Of(command, app, prepare, capture)); // a computer that is already set up
        Assert.Equal(new(false, true, true), Of(pe, capture));
        Assert.Equal(new(false, false, true), Of(command, capture));
        Assert.Equal(new(false, true, false), Of(command, app));
        Assert.Contains("Prepare for Capture", No(disk, image, setup, join, capture));
        Assert.Contains("must not be running", No(app, capture));
        Assert.Contains("must follow", No(app, prepare));
        Assert.Contains("needs Windows", No(prepare, capture, app));
        Assert.Contains("only works in Windows PE", No(disk, image, setup, join, prepare, drivers, capture));
        Assert.Contains("after Apply", No(disk, drivers, image, setup, join));
        Assert.Contains("must come after Setup", No(disk, image, prepare, setup, join, capture));
        Assert.Contains("exactly one", No(image, setup, join));
    }

    async Task<(FakeDevice Device, int Id)> Enrolled(string name)
    {
        var token = Guid.NewGuid().ToString("N");
        await using var db = await site.Sql();
        await db.ExecuteAsync("insert into enrollment_token (name, token_hash, created_by, expires_at) values ('test', @h, 'test', now() + interval '1 day')", new { h = SHA256.HashData(Encoding.UTF8.GetBytes(token)) });
        var d = await FakeDevice.Enroll(site, token, name);
        return (d, await db.ExecuteScalarAsync<int>("select id from device where uid = @DeviceId", new { d.Enrolled.DeviceId }));
    }

    [Fact]
    public async Task An_enrolled_computer_starts_from_windows_and_sends_an_image()
    {
        using var admin = await site.SignIn();
        var boot = await Image(admin, "boot", "PE capture", "Windows PE");
        var (device, id) = await Enrolled("REFERENCE");
        using var _ = device;
        var (other, _) = await Enrolled("OTHER");
        using var __ = other;
        var collection = await Collection(admin, "Reference computers", id);
        var sequence = await Id(admin.PostAsJsonAsync("/api/task-sequences", new { name = "Capture it", bootImageId = boot, steps = new[] { Step("say", "run-command", new() { ["command"] = "echo %Secret%" }), Step("prep", "prepare-capture"), Step("cap", "capture-image", new() { ["name"] = "Gold / image" }) } }));

        // Variables: the device wins over the collection; hidden ones stay hidden
        await Json(await admin.PutAsJsonAsync($"/api/collections/{collection}/variables", new { items = new object[] { new { name = "Office", value = "Paris", hidden = false }, new { name = "Secret", value = "hush hush", hidden = true } } }));
        await Json(await admin.PutAsJsonAsync($"/api/devices/{id}/variables", new { items = new[] { new { name = "office", value = "Rome", hidden = false } } }));
        Assert.DoesNotContain("hush", await admin.GetStringAsync($"/api/collections/{collection}/variables"));
        await Json(await admin.PutAsJsonAsync($"/api/collections/{collection}/variables", new { items = new object[] { new { name = "Office", value = "Paris", hidden = false }, new { name = "Secret", value = (string?)null, hidden = true } } })); // kept
        await Refused(await admin.PutAsJsonAsync($"/api/collections/{collection}/variables", new { items = new[] { new { name = "Secret", value = (string?)null, hidden = false } } }));
        Assert.Contains("set by the task", await Refused(await admin.PutAsJsonAsync($"/api/devices/{id}/variables", new { items = new[] { new { name = "osdrive", value = "C:", hidden = false } } })));

        // It resets the computer, so that has to be confirmed as well
        Assert.Contains("reset and capture 1", await Refused(await admin.PostAsJsonAsync("/api/osd-deployments", new { sequenceId = sequence, collectionId = collection, required = true }), HttpStatusCode.Conflict));
        var deployment = await Id(admin.PostAsJsonAsync("/api/osd-deployments", new { sequenceId = sequence, collectionId = collection, required = true, anyTime = true, confirmDevices = 1 }));
        var offered = Assert.Single((await device.CheckIn()).Software!.Deployments);
        Assert.Equal((deployment, "Capture it", false), (offered.Id, offered.Sequence!.Name, offered.Sequence.Erases));
        Assert.Empty((await other.CheckIn()).Software!.Deployments);
        var me = Pc("02:00:00:00:00:51");
        using var pe = Pe();
        Assert.Empty((await pe.Offers(new(me with { HardwareId = (await admin.GetFromJsonAsync<JsonElement>("/api/devices")).EnumerateArray().Single(d => d.GetProperty("id").GetInt32() == id).TryGetProperty("hardwareId", out var h) ? h.GetString() : null }, null, deployment))).Items); // not in Windows PE

        await Says(HttpStatusCode.BadRequest, () => other.Client.BeginRun(new(me, null, deployment, new string('n', 32))));
        var nonce = Guid.NewGuid().ToString("N");
        var begin = await device.Client.BeginRun(new(me, null, deployment, nonce));
        var job = Trust.OpenJob(begin.Start!.Job, device.Authority, nonce);
        Assert.Equal("Rome", job.Variables!.Single(v => v.Name.Equals("office", StringComparison.OrdinalIgnoreCase)).Value);
        Assert.Equal(new("Secret", "hush hush", true), job.Variables!.Single(v => v.Name == "Secret"));
        Assert.Equal(boot, job.Boot!.Image.Id);
        await Says(HttpStatusCode.BadRequest, () => device.Client.BeginRun(new(me, null, deployment, nonce))); // it is running

        using var run = Pe(begin.Start.Secret);
        Assert.NotEmpty((await run.Locate(job.Boot.Image.Manifest)).Locations);
        var image = FakeWim(700_000, "Windows 11");
        Assert.Equal(0, await run.Upload(0, ReadOnlyMemory<byte>.Empty));
        Assert.Equal(300_000, await run.Upload(0, image.AsMemory(0, 300_000)));
        Assert.Equal(300_000, await run.Upload(0, image.AsMemory(0, 300_000))); // sent twice after an interruption
        Assert.Equal(image.Length, await run.Upload(300_000, image.AsMemory(300_000)));
        using (var again = Pe(begin.Start.Secret)) await again.Captured(new("Gold / image", Convert.ToHexStringLower(SHA256.HashData(image)), image.Length));
        await run.Progress(new("Succeeded", 3, 3, "Finished", null, ""));
        await Says(HttpStatusCode.Unauthorized, () => run.Upload(0, ReadOnlyMemory<byte>.Empty));
        await using var db = await site.Sql();
        for (var i = 0; i < 100 && await db.ExecuteScalarAsync<string>("select p.state from package p join os_image o on o.id = p.image_id where o.name = 'Gold  image'") != "Ready"; i++) await Task.Delay(200);
        var made = (await admin.GetFromJsonAsync<JsonElement>("/api/images/os")).EnumerateArray().Single(i => i.GetProperty("name").GetString() == "Gold  image");
        Assert.Equal(("Ready", image.Length), (made.GetProperty("status").GetString(), made.GetProperty("size").GetInt64()));
        Assert.Equal(1, (await device.CheckIn()).Software!.Deployments.Single().DoneRun); // and does not run twice
        await Says(HttpStatusCode.BadRequest, () => device.Client.BeginRun(new(me, null, deployment, nonce)));

        // A deployed sequence cannot start to erase computers without a new confirmation
        var os = await Image(admin, "os", "Win sneaky", "Pro");
        Assert.Contains("Delete its deployments", await Refused(await admin.PutAsJsonAsync($"/api/task-sequences/{sequence}", new { name = "Capture it", bootImageId = boot, steps = Steps(os), secrets = Password }), HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Installing_again_from_windows_hands_out_windows_pe()
    {
        using var admin = await site.SignIn();
        var boot = await Image(admin, "boot", "PE again", "Windows PE");
        var os = await Image(admin, "os", "Win again", "Pro");
        var sequence = await Id(admin.PostAsJsonAsync("/api/task-sequences", new { name = "Again", bootImageId = boot, steps = Steps(os), secrets = Password }));
        var (device, id) = await Enrolled("AGAIN");
        using var _ = device;
        var collection = await Collection(admin, "Again", id);
        await Refused(await admin.PostAsJsonAsync("/api/osd-deployments", new { sequenceId = sequence, collectionId = collection, required = true, start = "windows" }), HttpStatusCode.Conflict);
        var deployment = await Id(admin.PostAsJsonAsync("/api/osd-deployments", new { sequenceId = sequence, collectionId = collection, required = true, start = "windows", confirmDevices = 1 }));
        Assert.True((await device.CheckIn()).Software!.Deployments.Single().Sequence!.Erases);
        await using var db = await site.Sql();
        var me = Pc("02:00:00:00:00:61", await db.ExecuteScalarAsync<string>("select hardware_id from device where id = @id", new { id }));
        var begin = await device.Client.BeginRun(new(me, null, deployment, new string('n', 32)));
        Assert.Null(begin.Start);
        Assert.NotEmpty((await device.Client.Locate(begin.Boot!.Image.Manifest)).Locations);
        await Says(HttpStatusCode.BadRequest, () => device.Client.BeginRun(new(me with { Architecture = "arm64" }, null, deployment, new string('n', 32))));
        // Without having been chosen in Windows it is not offered to network boot
        using var pe = Pe();
        Assert.Empty((await pe.Offers(new(me, null))).Items);
        Assert.Empty((await pe.Offers(new(me, null, deployment))).Items);
        // The key replaces the password, for this deployment and once
        await db.ExecuteAsync("update osd_settings set password = '\\x00'");
        try
        {
            Assert.True((await pe.Offers(new(me, null))).PasswordNeeded);
            Assert.Equal(deployment, Assert.Single((await pe.Offers(new(me, null, deployment, null, begin.Key))).Items).Deployment);
            Assert.True((await pe.Offers(new(me, null, deployment + 1, null, begin.Key))).PasswordNeeded);
            Assert.NotNull((await pe.StartRun(new(me, null, deployment, new string('n', 32), begin.Key))).Job);
            Assert.True((await pe.Offers(new(me, null, deployment, null, begin.Key))).PasswordNeeded);
        }
        finally { await db.ExecuteAsync("update osd_settings set password = null"); }
        var safe = await Collection(admin, "Again safe", id);
        await Json(await admin.PutAsJsonAsync($"/api/collections/{safe}/protected", new { @protected = true }));
        Assert.Empty((await device.CheckIn()).Software!.Deployments);
    }

    [Fact]
    public void The_firmware_entry_of_the_newest_windows_is_found()
    {
        static byte[] Entry(string name, byte on = 1) => [on, 0, 0, 0, 4, 0, .. Encoding.Unicode.GetBytes(name + "\0"), 0x7f, 0xff, 4, 0];
        var all = new Dictionary<string, byte[]> { ["BootOrder"] = [1, 0, 0x2a, 0, 9, 0, 3, 0], ["Boot0001"] = Entry("USB stick"), ["Boot002A"] = Entry("Windows Boot Manager", 0), ["Boot0009"] = Entry("Windows Boot Manager"), ["Boot0003"] = Entry("Windows Boot Manager") };
        Assert.Equal((ushort)9, OpenSite.Agent.Firmware.WindowsEntry(all.GetValueOrDefault));
        all["BootCurrent"] = [3, 0];
        Assert.Equal((ushort)3, OpenSite.Agent.Firmware.WindowsEntry(all.GetValueOrDefault));
        all["BootCurrent"] = [1, 0];
        Assert.Equal((ushort)9, OpenSite.Agent.Firmware.WindowsEntry(all.GetValueOrDefault));
        all["BootOrder"] = [1, 0, 7, 0];
        Assert.Null(OpenSite.Agent.Firmware.WindowsEntry(all.GetValueOrDefault));
        Assert.Null(OpenSite.Agent.Firmware.WindowsEntry(_ => null));
        all["Boot4F53"] = Entry("Windows Boot Manager");
        Assert.Equal((ushort)0x4F53, OpenSite.Agent.Firmware.WindowsEntry(all.GetValueOrDefault));
        // The one that the engine makes has the same form
        var own = OpenSite.Agent.Firmware.Entry(1, 2048, 532480, new("71BD8055-DD17-4011-A00B-08069193622F"));
        Assert.Equal((ushort)1, OpenSite.Agent.Firmware.WindowsEntry(n => n == "BootOrder" ? [1, 0] : own));
        var path = own.AsSpan(6 + 42);
        Assert.Equal(own.Length - 48, own[4] | own[5] << 8);
        Assert.Equal("04012A0001000000000800000000000000200800000000005580BD7117DD1140A00B08069193622F0202", Convert.ToHexString(path[..42]));
        Assert.Equal((4 + 66, "7FFF0400"), (path[44] | path[45] << 8, Convert.ToHexString(path[^4..])));
    }
}
