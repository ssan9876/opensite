using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenSite.Server.Api;
using Xunit;

namespace OpenSite.Server.Tests;

public sealed class UploadTests(SiteFixture site) : IClassFixture<SiteFixture>
{
    const long Then = 1_750_000_000_123;
    string Sources => Path.Combine(site.Root, "content", "source");
    static Task<HttpResponseMessage> Send(HttpClient c, string path, long offset, long size, byte[] part, long modified = Then) =>
        c.PutAsync($"/api/uploads?path={Uri.EscapeDataString(path)}&offset={offset}&size={size}&modified={modified}", new ByteArrayContent(part));
    static async Task<long> Offset(Task<HttpResponseMessage> r) => (await ContentTests.Json(await r)).GetProperty("offset").GetInt64();
    static async Task<(string Folder, long Offset)> Start(HttpClient c, string name, string? file, long size, long modified = Then)
    {
        var r = await ContentTests.Json(await c.PostAsJsonAsync("/api/uploads", new { name, file, size, modified }));
        return (r.GetProperty("folder").GetString()!, r.GetProperty("offset").GetInt64());
    }
    static async Task<string> Refused(Task<HttpResponseMessage> t, HttpStatusCode code = HttpStatusCode.BadRequest)
    {
        var r = await t;
        Assert.Equal(code, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
    }

    [Fact]
    public async Task A_file_continues_where_it_stopped_and_never_replaces_another()
    {
        using var admin = await site.SignIn();
        var data = new byte[3_000_000];
        new Random(4).NextBytes(data);
        Assert.Equal(("windows", 0), await Start(admin, "windows", "windows.iso", data.Length));
        Assert.Equal(1_000_000, await Offset(Send(admin, "windows/windows.iso", 0, data.Length, data[..1_000_000])));
        Assert.Equal(1_000_000, await Offset(Send(admin, "windows/windows.iso", 0, data.Length, data[..1_000_000]))); // sent twice after an interruption
        Assert.Equal(1_000_000, await Offset(Send(admin, "windows/windows.iso", 2_000_000, data.Length, data[2_000_000..]))); // a gap is not accepted
        Assert.DoesNotContain("opensite-upload", await admin.GetStringAsync("/api/sources?path=" + Uri.EscapeDataString(Path.Combine(Sources, "windows"))));

        Assert.Equal(("windows", 1_000_000), await Start(admin, "windows", "windows.iso", data.Length)); // chosen again after closing the console
        Assert.Equal(("windows (2)", 0), await Start(admin, "windows", "windows.iso", data.Length, Then + 5000)); // the same name, but another file
        Assert.Equal(data.Length, await Offset(Send(admin, "windows/windows.iso", 1_000_000, data.Length, data[1_000_000..])));
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(Sources, "windows", "windows.iso")));
        Assert.Single(Directory.GetFiles(Path.Combine(Sources, "windows")));
        Assert.Equal(("windows", data.Length), await Start(admin, "windows", "windows.iso", data.Length)); // here already
        Assert.Equal("windows (3)", (await Start(admin, "windows", null, 10)).Folder); // a folder is always a new one

        Assert.Equal(0, await Offset(Send(admin, "windows (3)/sub/empty.txt", 0, 0, [])));
        Assert.True(File.Exists(Path.Combine(Sources, "windows (3)", "sub", "empty.txt")));
    }

    [Fact]
    public async Task Uploads_cannot_leave_their_folder()
    {
        using var admin = await site.SignIn();
        foreach (var p in new[] { "../evil.txt", "a/../../evil.txt", "/x/evil.txt", "C:/evil.txt", "alone.txt", "a\\..\\evil.txt" })
        {
            await Refused(Send(admin, p, 0, 1, [1]));
            await Refused(admin.PostAsJsonAsync("/api/uploads/unpack", new { path = p + ".zip" }));
        }
        await Refused(Send(admin, "bad/x", 0, 1, [1, 2]));
        await Refused(Send(admin, "bad/x", 5, 1, []));
        await Refused(Send(admin, "bad/x", 0, long.MaxValue, [1], -1));
        Assert.Contains("free space", await Refused(admin.PostAsJsonAsync("/api/uploads", new { name = "huge", file = "x.iso", size = 1L << 60, modified = Then })));
        foreach (var (asked, got) in new[] { ("..", "Upload"), ("a/../b", "a_.._b"), ("CON", "Upload"), ("captured", "Upload"), ("  Dell: 5440. ", "Dell_ 5440") })
            Assert.StartsWith(got, (await Start(admin, asked, null, 1)).Folder);
        foreach (var p in new[] { Sources, site.Root, Path.Combine(Sources, ".."), Path.Combine(site.Root, "pki"), "relative" }) await Refused(admin.DeleteAsync("/api/uploads?path=" + Uri.EscapeDataString(p)));

        // Somebody who may only look cannot send, unpack or delete
        await using var db = await site.Sql();
        var role = await Dapper.SqlMapper.ExecuteScalarAsync<int>(db, "insert into security_role (name, permissions) values ('Looks at software', array['app.read']) returning id");
        await ContentTests.Json(await admin.PostAsJsonAsync("/api/admin-users", new { userName = "looker", enabled = true, roleIds = new[] { role }, password = "temporary pass 12" }));
        await Dapper.SqlMapper.ExecuteAsync(db, "update admin_user set must_change_password = false where user_name = 'looker'");
        using var looker = await site.SignIn("looker", "temporary pass 12");
        await Refused(looker.PostAsJsonAsync("/api/uploads", new { name = "x", size = 1, modified = Then }), HttpStatusCode.Forbidden);
        await Refused(Send(looker, "x/y", 0, 1, [1]), HttpStatusCode.Forbidden);
        await Refused(looker.PostAsJsonAsync("/api/uploads/unpack", new { path = "x/y.zip" }), HttpStatusCode.Forbidden);
        await Refused(looker.DeleteAsync("/api/uploads?path=" + Uri.EscapeDataString(Path.Combine(Sources, "x"))), HttpStatusCode.Forbidden);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(site.Client(), "x/y", 0, 1, [1])).StatusCode);
    }

    static byte[] Zip(params (string Name, string Text)[] files)
    {
        var m = new MemoryStream();
        using (var z = new ZipArchive(m, ZipArchiveMode.Create, true)) foreach (var (n, t) in files) { using var w = new StreamWriter(z.CreateEntry(n).Open()); w.Write(t); }
        return m.ToArray();
    }

    [Fact]
    public async Task A_zip_of_drivers_becomes_a_driver_package_and_unused_files_can_be_deleted()
    {
        using var admin = await site.SignIn();
        async Task<Task<HttpResponseMessage>> Unpack(string name, byte[] zip)
        {
            await Start(admin, name, name + ".zip", zip.Length);
            Assert.Equal(zip.Length, await Offset(Send(admin, $"{name}/{name}.zip", 0, zip.Length, zip)));
            return admin.PostAsJsonAsync("/api/uploads/unpack", new { path = $"{name}/{name}.zip" });
        }
        await ContentTests.Json(await await Unpack("Drivers", Zip(("net/", ""), ("net\\lan.inf", InfTests.Inf("Net", "PCI\\VEN_1&DEV_2")), ("net/lan.sys", "x"))));
        var folder = Path.Combine(Sources, "Drivers");
        Assert.False(File.Exists(Path.Combine(folder, "Drivers.zip")));
        Assert.True(File.Exists(Path.Combine(folder, "Drivers", "net", "lan.inf")));
        var id = (await ContentTests.Json(await admin.PostAsJsonAsync("/api/driver-packages", new { name = "Zipped", source = folder }))).GetProperty("id").GetInt32();
        for (var i = 0; i < 150 && (await admin.GetFromJsonAsync<JsonElement>("/api/drivers")).GetArrayLength() == 0; i++) await Task.Delay(200);
        Assert.Equal(1, (await admin.GetFromJsonAsync<JsonElement>("/api/drivers")).GetArrayLength());

        string Delete(string p) => "/api/uploads?path=" + Uri.EscapeDataString(p);
        Assert.Contains("Zipped uses", await Refused(admin.DeleteAsync(Delete(folder)), HttpStatusCode.Conflict));
        Assert.Contains("Zipped uses", await Refused(admin.DeleteAsync(Delete(Path.Combine(folder, "Drivers", "net", "lan.sys"))), HttpStatusCode.Conflict));
        await ContentTests.Json(await admin.DeleteAsync($"/api/driver-packages/{id}"));
        await ContentTests.Json(await admin.DeleteAsync(Delete(folder)));
        Assert.False(Directory.Exists(folder));

        Assert.Contains("not a valid path", await Refused(await Unpack("slip", Zip(("../../evil.txt", "x")))));
        Assert.Contains("twice", await Refused(await Unpack("twice", Zip(("a.txt", "x"), ("A.txt", "y")))));
        Assert.Contains("empty", await Refused(await Unpack("none", Zip())));
        await Refused(await Unpack("broken", [1, 2, 3, 4]));
        var lie = Zip(("a.txt", new string('x', 100_000))); // says it is smaller than it is
        for (var i = 0; i < lie.Length - 4; i++) if (BitConverter.ToInt32(lie, i) == 100_000) BitConverter.GetBytes(10).CopyTo(lie, i);
        await ContentTests.Json(await await Unpack("lie", lie));
        Assert.Equal(10, new FileInfo(Path.Combine(Sources, "lie", "lie", "a.txt")).Length); // it cannot take more space than was checked
        Assert.False(File.Exists(Path.Combine(site.Root, "content", "evil.txt")));
        Assert.All(new[] { "slip", "twice", "none", "broken" }, n => Assert.Empty(Directory.GetDirectories(Path.Combine(Sources, n))));
    }

    [Fact]
    public void Abandoned_uploads_are_cleaned_up()
    {
        var root = Directory.CreateTempSubdirectory("opensite-clean-").FullName;
        try
        {
            string Make(string path, int days)
            {
                var f = Path.Combine([root, .. path.Split('/')]);
                Directory.CreateDirectory(Path.GetDirectoryName(f)!);
                File.WriteAllText(f, "x");
                File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-days));
                return f;
            }
            string old = Make("a/deep/x.iso.12.opensite-upload", 8), young = Make("a/y.iso.12.opensite-upload", 6), done = Make("a/z.iso", 900), capture = Make("captured/1.opensite-upload", 8);
            UploadApi.Clean(root);
            Assert.Equal([false, true, true, true], new[] { old, young, done, capture }.Select(File.Exists));
        }
        finally { Directory.Delete(root, true); }
    }
}
