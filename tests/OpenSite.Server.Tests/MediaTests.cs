using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using OpenSite.Boot;
using OpenSite.Protocol;
using Xunit;

namespace OpenSite.Server.Tests;

/// <summary>Writes small, uncompressed image files that follow the real format.</summary>
static class TestWim
{
    static int Align(int n) => (n + 7) & ~7;

    /// <param name="files">Full paths such as \Windows\System32\a.txt.</param>
    public static byte[] Build(string name, Dictionary<string, byte[]> files)
    {
        var folders = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal) { [""] = [] };
        foreach (var f in files.Keys)
            for (var p = f; p.Length > 0;) { var up = p[..p.LastIndexOf('\\')]; if (!folders.TryGetValue(up, out var set)) folders[up] = set = []; set.Add(p); p = up; }
        static int Size(string name) => Align(102 + name.Length * 2 + 2);
        static string Last(string path) => path[(path.LastIndexOf('\\') + 1)..];
        // Security data of 8 bytes, the root entry and its closing mark, then each folder's list
        var at = 8 + Size("") + 8;
        var places = new Dictionary<string, int>();
        foreach (var (f, items) in folders) { places[f] = at; at += items.Sum(i => Size(Last(i))) + 8; }
        var tree = new byte[at];
        BinaryPrimitives.WriteInt32LittleEndian(tree, 8);
        void Entry(int o, string path)
        {
            var e = tree.AsSpan(o); var text = path.Length == 0 ? "" : Last(path);
            BinaryPrimitives.WriteInt64LittleEndian(e, Size(text));
            BinaryPrimitives.WriteInt32LittleEndian(e[8..], places.ContainsKey(path) ? 0x10 : 0x20);
            BinaryPrimitives.WriteInt32LittleEndian(e[12..], -1);
            if (places.TryGetValue(path, out var c)) BinaryPrimitives.WriteInt64LittleEndian(e[16..], c); else SHA1.HashData(files[path]).CopyTo(e[64..]);
            BinaryPrimitives.WriteUInt16LittleEndian(e[100..], (ushort)(text.Length * 2)); Encoding.Unicode.GetBytes(text).CopyTo(e[102..]);
        }
        Entry(8, "");
        foreach (var (f, items) in folders) { var o = places[f]; foreach (var i in items) { Entry(o, i); o += Size(Last(i)); } }

        var m = new MemoryStream(); var table = new MemoryStream(); var header = new byte[208];
        m.Write(header);
        void Add(byte[] data, byte flags)
        {
            var r = new byte[50];
            BinaryPrimitives.WriteUInt64LittleEndian(r, (ulong)(uint)data.Length | (ulong)flags << 56); BinaryPrimitives.WriteInt64LittleEndian(r.AsSpan(8), m.Position); BinaryPrimitives.WriteInt64LittleEndian(r.AsSpan(16), data.Length);
            r[24] = 1; r[26] = 1; SHA1.HashData(data).CopyTo(r, 30);
            m.Write(data); table.Write(r);
        }
        foreach (var f in files.Values.DistinctBy(f => Convert.ToHexString(SHA1.HashData(f)))) Add(f, 0);
        Add(tree, 2);
        void Point(int o, byte[] data, byte flags) { BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(o), (ulong)(uint)data.Length | (ulong)flags << 56); BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(o + 8), m.Position); BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(o + 16), data.Length); m.Write(data); }
        Point(48, table.ToArray(), 2);
        Point(72, Encoding.Unicode.GetBytes($"\uFEFF<WIM><IMAGE INDEX=\"1\"><NAME>{name}</NAME><TOTALBYTES>1000</TOTALBYTES><WINDOWS><ARCH>9</ARCH><VERSION><MAJOR>10</MAJOR><MINOR>0</MINOR><BUILD>26100</BUILD><SPBUILD>1</SPBUILD></VERSION></WINDOWS></IMAGE></WIM>"), 0);
        "MSWIM\0\0\0"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), 208); BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), 0x10D00);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(40), 1); BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(42), 1); BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(44), 1);
        m.Position = 0; m.Write(header);
        return m.ToArray();
    }

    /// <summary>What Windows PE needs to start, with made-up contents.</summary>
    public static Dictionary<string, byte[]> Pe()
    {
        byte[] Data(int seed, int size) { var b = new byte[size]; new Random(seed).NextBytes(b); return b; }
        return new()
        {
            [@"\Windows\Boot\EFI\bootmgfw.efi"] = Data(1, 100_000), [@"\Windows\Boot\DVD\EFI\BCD"] = Data(2, 16384), [@"\Windows\Boot\DVD\EFI\boot.sdi"] = Data(3, 300_001),
            [@"\Windows\Boot\EFI\boot.stl"] = Data(4, 900), [@"\Windows\Boot\EFI\winsipolicy.p7b"] = Data(5, 901), [@"\Windows\System32\cmd.exe"] = Data(6, 5000), [@"\Windows\System32\winpeshl.ini"] = Data(7, 20)
        };
    }
}

public sealed class WimTests
{
    [Fact]
    public void Files_are_added_replaced_and_read_back()
    {
        var files = TestWim.Pe();
        var m = new MemoryStream(); m.Write(TestWim.Build("PE", files));
        new WimFile(m).Add(1, @"\windows\system32", ("new.txt", "hello"u8.ToArray()), ("WinPEshl.ini", "changed"u8.ToArray()), ("empty", []));
        var w = new WimFile(m);
        Assert.Equal(files.Count + 2, w.Verify());
        Assert.Equal("hello"u8.ToArray(), w.ReadFile(1, @"\Windows\System32\NEW.txt"));
        Assert.Equal("changed"u8.ToArray(), w.ReadFile(1, @"\Windows\System32\winpeshl.ini"));
        Assert.Empty(w.ReadFile(1, @"\Windows\System32\empty")!);
        Assert.Equal(files[@"\Windows\System32\cmd.exe"], w.ReadFile(1, @"\Windows\System32\cmd.exe"));
        Assert.Null(w.ReadFile(1, @"\Windows\System32\missing"));
        Assert.Null(w.ReadFile(1, @"\Windows\System32"));
        Assert.Single(Wim.Read(m)); // the description is still found
        Assert.Throws<InvalidDataException>(() => w.Add(1, @"\No\Folder", ("a", [1])));
        Assert.Throws<InvalidDataException>(() => w.ReadFile(2, @"\a"));
    }

    [Fact]
    public void Damaged_images_are_refused_and_never_hang()
    {
        var good = TestWim.Build("PE", TestWim.Pe());
        Assert.Throws<InvalidDataException>(() => new WimFile(new MemoryStream(new byte[500])));
        var random = new Random(1);
        for (var i = 0; i < 300; i++)
        {
            var bad = (byte[])good.Clone();
            for (var k = 0; k < 40; k++) bad[k < 4 ? random.Next(208) : random.Next(bad.Length - 3000, bad.Length)] = (byte)random.Next(256);
            try { var w = new WimFile(new MemoryStream(bad)); w.ReadFile(1, @"\Windows\System32\cmd.exe"); w.Verify(); } catch (InvalidDataException) { }
        }
    }

    [Fact]
    public async Task Media_has_the_same_files_for_a_disc_and_a_stick()
    {
        var files = TestWim.Pe();
        var image = TestWim.Build("PE", files);
        var path = Path.GetTempFileName();
        try
        {
            using var f = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
            await BootMedia.Create(f, "OPENSITE", 1, image.Length, s => s.WriteAsync(image).AsTask(), ("opensite.json", "{}"u8.ToArray()));
            byte[] Read(long at, int n) { var b = new byte[n]; f.Position = at; f.ReadExactly(b); return b; }
            // As a disc: follow the folders of ISO 9660
            byte[] Disc(string path)
            {
                var r = Read(16 * 2048 + 156, 34);
                foreach (var part in path.Split('/'))
                {
                    var list = Read(BitConverter.ToUInt32(r, 2) * 2048L, BitConverter.ToInt32(r, 10)); r = null;
                    for (var i = 0; list[i] != 0; i += list[i]) if (Encoding.ASCII.GetString(list, i + 33, list[i + 32]) == part) r = list[i..(i + list[i])];
                    Assert.NotNull(r);
                }
                return Read(BitConverter.ToUInt32(r!, 2) * 2048L, BitConverter.ToInt32(r!, 10));
            }
            // As a stick: partition, FAT32, chains of clusters
            var start = BitConverter.ToUInt32(Read(446 + 8, 4)) * 512L;
            var boot = Read(start, 512);
            var fat = start + BitConverter.ToUInt16(boot, 14) * 512L;
            var data = fat + 2L * BitConverter.ToUInt32(boot, 36) * 512;
            byte[] Chain(uint c) { var m = new MemoryStream(); for (; c < 0x0FFFFFF8; c = BitConverter.ToUInt32(Read(fat + c * 4L, 4))) m.Write(Read(data + (c - 2L) * 4096, 4096)); return m.ToArray(); }
            byte[] Stick(string path)
            {
                var (c, size) = (BitConverter.ToUInt32(boot, 44), 0);
                foreach (var part in path.Split('/'))
                {
                    var list = Chain(c); var found = false; var name = "";
                    for (var i = 0; list[i] != 0 && !found; i += 32)
                    {
                        if (list[i + 11] == 0x0F) { name = new string(new[] { 1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30 }.Select(o => (char)BitConverter.ToUInt16(list, i + o)).TakeWhile(x => x != 0 && x != 0xFFFF).ToArray()) + name; continue; }
                        var eight = Encoding.ASCII.GetString(list, i, 8).Trim(); var three = Encoding.ASCII.GetString(list, i + 8, 3).Trim();
                        if ((name.Length > 0 ? name : three.Length > 0 ? eight + "." + three : eight) == part) { found = true; (c, size) = ((uint)BitConverter.ToUInt16(list, i + 20) << 16 | BitConverter.ToUInt16(list, i + 26), BitConverter.ToInt32(list, i + 28)); }
                        name = "";
                    }
                    Assert.True(found, part);
                }
                return Chain(c)[..size];
            }
            foreach (var (on, inside) in new[] { ("EFI/BOOT/BOOTX64.EFI", @"\Windows\Boot\EFI\bootmgfw.efi"), ("EFI/MICROSOFT/BOOT/BCD", @"\Windows\Boot\DVD\EFI\BCD"), ("EFI/MICROSOFT/BOOT/WINSIPOLICY.P7B", @"\Windows\Boot\EFI\winsipolicy.p7b"), ("EFI/MICROSOFT/BOOT/BOOT.STL", @"\Windows\Boot\EFI\boot.stl"), ("BOOT/BOOT.SDI", @"\Windows\Boot\DVD\EFI\boot.sdi") })
            {
                Assert.Equal(files[inside], Disc(on));
                Assert.Equal(files[inside], Stick(on));
            }
            Assert.Equal(Disc("SOURCES/BOOT.WIM"), Stick("SOURCES/BOOT.WIM"));
            Assert.Equal("{}"u8.ToArray(), new WimFile(new MemoryStream(Stick("SOURCES/BOOT.WIM"))).ReadFile(1, @"\Windows\System32\opensite.json"));
            await Assert.ThrowsAsync<InvalidDataException>(() => BootMedia.Create(f, "OPENSITE", 1, 5L << 30, _ => Task.CompletedTask));
        }
        finally { File.Delete(path); }
    }
}

public sealed class MediaTests(SiteFixture site) : IClassFixture<SiteFixture>
{
    [Fact]
    public async Task Boot_media_is_made_and_fetched_by_the_same_user()
    {
        using var admin = await site.SignIn();
        var path = Path.Combine(site.Root, "content", "source", "pe.wim");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, TestWim.Build("PE", TestWim.Pe()));
        await using var db = await site.Sql();
        var id = (await ContentTests.Json(await admin.PostAsJsonAsync("/api/images/boot", new { name = "Lab PE", source = path }))).GetProperty("id").GetInt32();
        for (var i = 0; i < 150 && await db.ExecuteScalarAsync<string>("select state from package where image_id = @id", new { id }) != "Ready"; i++) await Task.Delay(200);
        var r = await admin.PostAsJsonAsync($"/api/images/boot/{id}/media", new { });
        if (AgentPackages.FileHash(BootService.Agent) is null) { Assert.Contains("does not include the agent", await r.Content.ReadAsStringAsync()); return; }
        var key = (await ContentTests.Json(r)).GetProperty("key").GetString();
        using var got = await admin.GetAsync($"/api/boot-media/{key}", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("OpenSite Lab PE.iso", got.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/boot-media/other")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/images/boot/99999/media", new { })).StatusCode);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("select count(*)::int from audit_log where action = 'Create boot media'"));
        var file = Directory.GetFiles(Path.Combine(site.Root, "content", "media")).Single();
        await using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bytes = new byte[8 << 20]; f.ReadExactly(bytes);
        Assert.Equal("CD001", Encoding.ASCII.GetString(bytes, 32769, 5));
    }
}
