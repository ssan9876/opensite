using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using OpenSite.DistributionPoint;
using OpenSite.Protocol;
using Xunit;

namespace OpenSite.Server.Tests;

public sealed class SwapTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("opensite-swap-").FullName;
    string Target => Path.Combine(_dir, "program");
    public void Dispose() => Directory.Delete(_dir, true);

    async Task<string?> Swap(Func<bool> running, Action? start = null)
    {
        File.WriteAllText(Target, "old");
        return await ProgramUpgrade.Swap(Target, "new"u8.ToArray(), () => { }, start ?? (() => { }), running, TimeSpan.FromSeconds(1.5));
    }

    [Fact]
    public async Task A_good_version_stays()
    {
        Assert.Null(await Swap(() => true));
        Assert.Equal("new", File.ReadAllText(Target));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task A_version_that_stops_or_does_not_start_is_taken_back()
    {
        Assert.Contains("put back", await Swap(() => false));
        Assert.Equal("old", File.ReadAllText(Target));
        var starts = 0;
        Assert.Contains("no such thing", await Swap(() => true, () => { if (starts++ == 0) throw new InvalidOperationException("no such thing"); }));
        Assert.Equal((2, "old"), (starts, File.ReadAllText(Target)));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void A_failed_version_rests_for_a_day_and_the_service_id_is_what_windows_uses()
    {
        var file = Path.Combine(_dir, "result");
        Assert.Equal((null, true), UpgradeResult.Read(file, "2.0.0"));
        UpgradeResult.Write(file, "2.0.0", "It broke.");
        Assert.Equal(("Version 2.0.0: It broke.", false), UpgradeResult.Read(file, "2.0.0"));
        Assert.True(UpgradeResult.Read(file, "2.0.1").Try);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
        Assert.True(UpgradeResult.Read(file, "2.0.0").Try);
        UpgradeResult.Write(file, "2.0.0", null);
        Assert.Null(UpgradeResult.Read(file, null).Problem);
        // Published by Microsoft for the service TrustedInstaller
        Assert.Equal("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", Installer.ServiceSid("TrustedInstaller"));
    }
}

public sealed class UpgradeTests(SiteFixture site) : IClassFixture<SiteFixture>
{
    [Fact]
    public void Only_a_newer_program_signed_for_this_purpose_is_accepted()
    {
        var pki = new Pki(site.Data);
        byte[] program = [1, 2, 3];
        var file = new ProgramFile("p", Convert.ToHexString(SHA256.HashData(program)));
        SignedPolicy Signed(string kind = "dp", string version = "9.0.0") => Trust.SignUpdate(new(kind, version, [file]), pki.SigningCertificate);
        Assert.Equal("9.0.0", ProgramUpgrade.Open(Signed(), pki.CaPublic, "dp", "1.0.0", "p").Update.Version);
        foreach (var bad in new Action[]
        {
            () => ProgramUpgrade.Open(Signed(version: "1.0.0"), pki.CaPublic, "dp", "1.0.0", "p"), () => ProgramUpgrade.Open(Signed(version: "0.9.9"), pki.CaPublic, "dp", "1.0.0", "p"),
            () => ProgramUpgrade.Open(Signed(version: "x"), pki.CaPublic, "dp", "1.0.0", "p"), () => ProgramUpgrade.Open(Signed("agent"), pki.CaPublic, "dp", "1.0.0", "p"),
            () => ProgramUpgrade.Open(Signed(), pki.CaPublic, "dp", "1.0.0", "other"),
            () => ProgramUpgrade.Open(Trust.SignTicket(new("", "", default), pki.SigningCertificate), pki.CaPublic, "dp", "1.0.0", "p"),
            () => ProgramUpgrade.Open(Signed() with { Payload = JsonSerializer.SerializeToUtf8Bytes(new ProgramUpdate("dp", "9.0.0", [file with { Hash = "00" }]), ProtocolJson.Default.ProgramUpdate) }, pki.CaPublic, "dp", "1.0.0", "p"),
        }) Assert.Throws<CryptographicException>(bad);

        // The helper reads files that somebody else may have written
        var dir = Path.Combine(site.Root, "upgrade");
        Directory.CreateDirectory(dir);
        void Files(byte[] data, SignedPolicy s) { File.WriteAllBytes(Path.Combine(dir, "program"), data); File.WriteAllBytes(Path.Combine(dir, "update.json"), JsonSerializer.SerializeToUtf8Bytes(s, ProtocolJson.Default.SignedPolicy)); }
        Files(program, Signed());
        Assert.Equal(program, ProgramUpgrade.Read(dir, pki.CaPublic, "dp", "1.0.0", "p").Program);
        Files([1, 2, 4], Signed());
        Assert.Throws<CryptographicException>(() => ProgramUpgrade.Read(dir, pki.CaPublic, "dp", "1.0.0", "p"));
        var other = Directory.CreateDirectory(Path.Combine(site.Root, "other-site")).FullName;
        Files(program, Trust.SignUpdate(new("dp", "9.0.0", [file]), new Pki(new DataDirectory(other)).SigningCertificate));
        Assert.Throws<CryptographicException>(() => ProgramUpgrade.Read(dir, pki.CaPublic, "dp", "1.0.0", "p"));
    }

    [Fact]
    public async Task Agents_get_the_offer_only_when_their_collection_is_chosen()
    {
        using var admin = await site.SignIn();
        using var pc = await TestPc.Create(site, admin, "UPG-1");
        async Task<Policy> Ask(string version, string? problem = null)
        {
            var nonce = Guid.NewGuid().ToString("N");
            return Trust.Open(await pc.Device.Client.CheckIn(new(nonce, version, pc.Device.Name, "", "", [], [], null, problem)), pc.Device.Authority, pc.Device.Enrolled.DeviceId, nonce);
        }
        await using var db = await site.Sql();
        Assert.Null((await Ask("0.1.0")).Upgrade);
        var all = await db.ExecuteScalarAsync<int>("select id from collection where built_in and not unknown and not users");
        var users = await db.ExecuteScalarAsync<int>("select id from collection where users");
        Assert.False((await admin.PutAsJsonAsync("/api/client-settings", new { checkInMinutes = 60, inventoryHours = 24, upgradeCollection = users })).IsSuccessStatusCode);
        (await admin.PutAsJsonAsync("/api/client-settings", new { checkInMinutes = 60, inventoryHours = 24, upgradeCollection = all })).EnsureSuccessStatusCode();
        for (var i = 0; i < 100 && !await db.ExecuteScalarAsync<bool>("select exists (select 1 from collection_member where device_id = @Id)", new { pc.Id }); i++) await Task.Delay(100);
        var offer = (await Ask("0.1.0", "It broke.")).Upgrade;
        if (AgentPackages.Hash("x64") is not null) Assert.Equal("agent", Trust.OpenUpdate(offer!, pc.Device.Authority).Kind); // development builds may not contain the agent
        Assert.Null((await Ask("99.0.0", "It broke.")).Upgrade);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("select count(*) from status_message where message like '%UPG-1 could not be upgraded. It broke.%'"));
        await Ask("99.0.0");
        Assert.Equal("", await db.ExecuteScalarAsync<string>("select upgrade_error from device where id = @Id", new { pc.Id }));
    }
}
