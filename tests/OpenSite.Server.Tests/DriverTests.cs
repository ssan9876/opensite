using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using OpenSite.Boot;
using OpenSite.Protocol;
using OpenSite.Server.Api;
using Xunit;

namespace OpenSite.Server.Tests;

public sealed class InfTests
{
    public static string Inf(string cls, string ids, string archs = "NTamd64.10.0") => $"""
        ; a comment
        [Version]
        Signature   = "$WINDOWS NT$"
        Class={cls}
        ClassGuid = 4d36e972-e325-11ce-bfc1-08002be10318
        Provider = %Maker%  ; who
        DriverVer = 03/14/2025,1.2.3.4
        [Manufacturer]
        %Maker% = Dev, {archs}
        [Dev.{archs.Split(',')[0]}]
        "A; B=C" = Install, {ids}
        [Strings]
        Maker = "Contoso; Ltd"
        """;

    [Fact]
    public void Reads_what_matters_in_every_encoding()
    {
        var text = Inf("Net", "PCI\\VEN_1&dev_2, \\\n  PCI\\VEN_1&DEV_3", "NTamd64.10.0,NTarm64").ReplaceLineEndings("\r\n");
        foreach (var data in new[] { Encoding.ASCII.GetBytes(text), [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)], [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)], Encoding.Unicode.GetBytes(text) })
        {
            var i = InfFile.Parse(data)!;
            Assert.Equal(("Net", "Contoso; Ltd", "1.2.3.4", "03/14/2025"), (i.Class, i.Provider, i.Version, i.Date));
            Assert.Equal(["PCI\\VEN_1&DEV_2", "PCI\\VEN_1&DEV_3"], i.HardwareIds);
            Assert.Equal(["x64"], i.Architectures); // the list for arm64 is announced but not there
        }
        Assert.Null(InfFile.Parse("[autorun]\nopen=setup.exe"u8.ToArray()));
        Assert.Null(InfFile.Parse([]));
        var r = new Random(1); var b = new byte[3000];
        for (var i = 0; i < 200; i++) { r.NextBytes(b); InfFile.Parse(b); InfFile.Parse(Encoding.ASCII.GetBytes(text[..r.Next(text.Length)])); }
    }

    /// <summary>The real drivers of this Windows.</summary>
    [Fact]
    public void Reads_the_drivers_that_come_with_windows()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
        if (!OperatingSystem.IsWindows()) return;
        var all = Directory.GetFiles(folder, "*.inf").Select(f => InfFile.Parse(File.ReadAllBytes(f))).OfType<InfFile>().ToList();
        Assert.True(all.Count > 20, $"{all.Count} were read");
        Assert.All(all, i => Assert.True(i.Architectures.Length > 0 && i.HardwareIds.Length > 0));
        Assert.Contains(all, i => i.Class.Equals("Net", StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class DriverTests(SiteFixture site) : IClassFixture<SiteFixture>
{
    async Task<int> Package(HttpClient admin, string name, string[] models, params (string Path, string Text)[] files)
    {
        var folder = Path.Combine(site.Root, "content", "source", name);
        foreach (var (p, t) in files) { var f = Path.Combine([folder, .. p.Split('/')]); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, t); }
        await using var db = await site.Sql();
        var id = (await ContentTests.Json(await admin.PostAsJsonAsync("/api/driver-packages", new { name, source = folder, models, dpIds = new[] { await db.ExecuteScalarAsync<int>("select id from distribution_point where built_in") } }))).GetProperty("id").GetInt32();
        for (var i = 0; i < 150; i++, await Task.Delay(200)) if (await db.ExecuteScalarAsync<string>("select state from package where id = @id", new { id }) is "Ready" or "Failed") return id;
        throw new Exception("The package was not read.");
    }

    [Fact]
    public async Task Packages_are_listed_chosen_and_added_to_a_boot_image()
    {
        using var admin = await site.SignIn();
        await using var db = await site.Sql();
        var lan = await Package(admin, "Lan", [], ("lan/x64/lan.inf", InfTests.Inf("Net", "PCI\\VEN_1&DEV_2")), ("lan/x64/lan.sys", "x"), ("disk/disk.inf", InfTests.Inf("SCSIAdapter", "PCI\\VEN_9&DEV_9")), ("sound/a.inf", InfTests.Inf("MEDIA", "PCI\\VEN_5&DEV_5")), ("sound/a.sys", "s"));
        var model = await Package(admin, "Latitude", ["Latitude 54*"], ("all.inf", InfTests.Inf("System", "ACPI\\X")));
        var none = await Package(admin, "Empty", [], ("setup.exe", "x"));
        Assert.Contains("no drivers", await db.ExecuteScalarAsync<string>("select error from package where id = @none", new { none }));
        Assert.Equal(4, (await admin.GetFromJsonAsync<JsonElement>("/api/drivers")).GetArrayLength());
        Assert.DoesNotContain("Latitude", await admin.GetStringAsync("/api/packages")); // not among the software packages
        Assert.Contains("Latitude", await admin.GetStringAsync("/api/packages?all=true"));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/driver-packages", new { name = "x", source = site.Root, models = new[] { "*" } })).StatusCode);

        async Task<OsdDriverSet[]> For(string computer, params string[] ids) => await DriverApi.Choose(db, new("Dell", computer, "x64", ids));
        var one = Assert.Single(await For("Other", "pci\\ven_1&dev_2", "ACPI\\X".Replace("X", "Y")));
        Assert.Equal((lan, "lan/x64"), (one.Package.Id, Assert.Single(one.Folders)));
        var whole = Assert.Single(await For("LATITUDE 5440", "PCI\\VEN_1&DEV_2")); // a package for the model wins
        Assert.Equal((model, ""), (whole.Package.Id, Assert.Single(whole.Folders)));
        Assert.Empty(await For("Latitude_54", "PCI\\VEN_0"));
        Assert.Empty(await DriverApi.Choose(db, new("", "", "arm64", ["PCI\\VEN_1&DEV_2"])));

        var path = Path.Combine(site.Root, "content", "source", "pe.wim");
        File.WriteAllBytes(path, TestWim.Build("PE", TestWim.Pe()));
        var boot = (await ContentTests.Json(await admin.PostAsJsonAsync("/api/images/boot", new { name = "Driver PE", source = path }))).GetProperty("id").GetInt32();
        Assert.Contains("of no use", await (await admin.PutAsJsonAsync($"/api/images/boot/{boot}/drivers", new { packageIds = new[] { model } })).Content.ReadAsStringAsync());
        await ContentTests.Json(await admin.PutAsJsonAsync($"/api/images/boot/{boot}/drivers", new { packageIds = new[] { lan } }));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/driver-packages/{lan}")).StatusCode);
        var drivers = await DriverApi.ForBootImage(db, boot, null);
        Assert.Equal(["disk", "lan/x64"], Assert.Single(drivers).Folders);
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(DriverZip.Build(new(Path.Combine(site.Root, "content", "store")), drivers)));
        Assert.Equal(["0/disk/disk.inf", "0/lan/x64/lan.inf", "0/lan/x64/lan.sys"], zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        await ContentTests.Json(await admin.DeleteAsync($"/api/driver-packages/{model}"));
    }
}
