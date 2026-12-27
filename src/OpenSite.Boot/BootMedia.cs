using System.Buffers.Binary;
using System.Text;
using OpenSite.Protocol;

namespace OpenSite.Boot;

/// <summary>
/// Makes one file that starts Windows PE without network boot: as a disc (ISO) in a virtual machine or on a DVD, and written as it is to a USB stick.
/// The partition table of a stick and the tables of a disc lead to the same files. The boot files come out of the image itself.
/// </summary>
public static class BootMedia
{
    const int Sector = 512, Block = 2048, Cluster = 4096, Start = 8 << 20, LoaderStart = 128 * Block, LoaderSize = Start - LoaderStart;
    const uint MaxFile = 0xFFFFF000;

    sealed class Folder(string name) { public string Name = name; public List<Folder> Folders = []; public List<FileAt> Files = []; public uint At, Lba; public Folder? Parent; }
    sealed class FileAt(string name) { public string Name = name; public uint At; public long Size; }

    /// <summary>A part of a longer stream that starts somewhere in it and can grow.</summary>
    sealed class Tail(Stream s, long from) : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => true;
        public override long Length => s.Length - from;
        public override long Position { get => s.Position - from; set => s.Position = value + from; }
        public override void Flush() => s.Flush();
        public override int Read(byte[] b, int o, int n) => s.Read(b, o, n);
        public override int Read(Span<byte> b) => s.Read(b);
        public override void Write(byte[] b, int o, int n) => s.Write(b, o, n);
        public override void Write(ReadOnlySpan<byte> b) => s.Write(b);
        public override long Seek(long o, SeekOrigin w) => (Position = w switch { SeekOrigin.Begin => o, SeekOrigin.Current => Position + o, _ => Length + o });
        public override void SetLength(long v) => s.SetLength(v + from);
    }

    /// <param name="to">An empty stream that can be read, written and moved in.</param>
    /// <param name="image">Copies the boot image to a stream.</param>
    /// <param name="files">Goes into the image's System32 folder.</param>
    public static async Task Create(Stream to, string label, int index, long imageSize, Func<Stream, Task> image, params (string Name, byte[] Data)[] files)
    {
        // The volume is laid out for the largest size that the image can have after files were added
        long most = imageSize + files.Sum(f => (long)f.Data.Length) + (128 << 20);
        if (most > MaxFile) throw new InvalidDataException("This boot image is too large for boot media. It must be smaller than 4 GB.");
        var clusters = (uint)Math.Max(66000, (most + (64 << 20)) / Cluster);
        var table = (clusters + 2) * 4 / Sector + 1;
        table += (4 - table % 4) % 4; // keeps the data on a border of disc blocks
        var data = Start + (32 + 2L * table) * Sector;

        FileAt loader = new("BOOTX64.EFI"), bcd = new("BCD"), sdi = new("BOOT.SDI"), wim = new("BOOT.WIM"), trust = new("BOOT.STL"), policy = new("WINSIPOLICY.P7B");
        Folder root = new(""), boot = new("BOOT"), efi = new("EFI"), efiBoot = new("BOOT"), ms = new("MICROSOFT"), msBoot = new("BOOT"), sources = new("SOURCES");
        void Under(Folder p, params Folder[] c) { p.Folders.AddRange(c); foreach (var x in c) x.Parent = p; }
        Under(root, boot, efi, sources); Under(efi, efiBoot, ms); Under(ms, msBoot);
        boot.Files.Add(sdi); efiBoot.Files.Add(loader); msBoot.Files.Add(bcd); sources.Files.Add(wim);
        Folder[] folders = [root, boot, efi, sources, efiBoot, ms, msBoot]; // in the order that a disc's path table needs
        uint free = 2;
        foreach (var f in folders) f.At = free++;
        long Place(uint cluster) => data + (cluster - 2L) * Cluster;

        // The image goes last because nobody knows its final size yet. A gap in front is left for the small files.
        const uint small = (24 << 20) / Cluster;
        wim.At = free + small;
        to.SetLength(Place(wim.At));
        to.Position = Place(wim.At);
        await image(to);
        if (to.Length - Place(wim.At) != imageSize) throw new InvalidDataException("The boot image could not be read completely.");
        var inside = new Tail(to, Place(wim.At));
        var w = new WimFile(inside);
        byte[] Need(string path) => w.ReadFile(index, path) ?? throw new InvalidDataException($"This image does not contain {path}, so it cannot be made into boot media. Use winpe.wim from the Windows ADK or boot.wim from a Windows ISO.");
        void Put(FileAt f, byte[] bytes)
        {
            f.At = free; f.Size = bytes.Length; free += (uint)((bytes.Length + Cluster - 1) / Cluster);
            if (free > wim.At) throw new InvalidDataException("The boot files in this image are too large.");
            to.Position = Place(f.At);
            to.Write(bytes);
        }
        Put(loader, Need(@"\Windows\Boot\EFI\bootmgfw.efi"));
        Put(bcd, Need(@"\Windows\Boot\DVD\EFI\BCD"));
        Put(sdi, Need(@"\Windows\Boot\DVD\EFI\boot.sdi"));
        // With Secure Boot, newer boot managers do not start without these. Older images do not have them.
        foreach (var (f, path) in new[] { (trust, @"\Windows\Boot\EFI\boot.stl"), (policy, @"\Windows\Boot\EFI\winsipolicy.p7b") }) if (w.ReadFile(index, path) is { Length: > 0 } bytes) { msBoot.Files.Add(f); Put(f, bytes); }
        var small12 = LoaderVolume(Need(@"\Windows\Boot\EFI\bootmgfw.efi"));
        w.Add(index, @"\Windows\System32", files);
        wim.Size = inside.Length;
        if (wim.Size > most) throw new InvalidDataException("The boot image grew more than expected.");

        // Everything below is small tables
        var fat = new byte[table * Sector];
        void Entry(uint c, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan((int)c * 4), v);
        Entry(0, 0x0FFFFFF8); Entry(1, 0x0FFFFFFF);
        foreach (var f in folders) Entry(f.At, 0x0FFFFFFF);
        uint used = (uint)folders.Length;
        foreach (var f in folders.SelectMany(f => f.Files))
        {
            var n = (uint)((f.Size + Cluster - 1) / Cluster);
            for (uint i = 0; i < n; i++) Entry(f.At + i, i == n - 1 ? 0x0FFFFFFF : f.At + i + 1);
            used += n;
        }
        var total = (uint)(32 + 2 * table + clusters * (Cluster / Sector));
        var first = new byte[32 * Sector];
        void Info(Span<byte> b)
        {
            new byte[] { 0xEB, 0x58, 0x90 }.CopyTo(b); "MSDOS5.0"u8.CopyTo(b[3..]);
            BinaryPrimitives.WriteUInt16LittleEndian(b[11..], Sector); b[13] = Cluster / Sector; BinaryPrimitives.WriteUInt16LittleEndian(b[14..], 32); b[16] = 2; b[21] = 0xF8;
            BinaryPrimitives.WriteUInt16LittleEndian(b[24..], 63); BinaryPrimitives.WriteUInt16LittleEndian(b[26..], 255); BinaryPrimitives.WriteUInt32LittleEndian(b[28..], Start / Sector); BinaryPrimitives.WriteUInt32LittleEndian(b[32..], total);
            BinaryPrimitives.WriteUInt32LittleEndian(b[36..], (uint)table); BinaryPrimitives.WriteUInt32LittleEndian(b[44..], root.At); BinaryPrimitives.WriteUInt16LittleEndian(b[48..], 1); BinaryPrimitives.WriteUInt16LittleEndian(b[50..], 6);
            b[64] = 0x80; b[66] = 0x29; BinaryPrimitives.WriteUInt32LittleEndian(b[67..], (uint)Random.Shared.Next()); Encoding.ASCII.GetBytes(label.PadRight(11)[..11]).CopyTo(b[71..]); "FAT32   "u8.CopyTo(b[82..]);
            b[510] = 0x55; b[511] = 0xAA;
            var i = b[512..];
            "RRaA"u8.CopyTo(i); "rrAa"u8.CopyTo(i[484..]); BinaryPrimitives.WriteUInt32LittleEndian(i[488..], clusters - used); BinaryPrimitives.WriteUInt32LittleEndian(i[492..], 0xFFFFFFFF); i[510] = 0x55; i[511] = 0xAA;
        }
        Info(first); first.AsSpan(0, 1024).CopyTo(first.AsSpan(6 * Sector));
        void At(long where, ReadOnlySpan<byte> bytes) { to.Position = where; to.Write(bytes); }
        At(Start, first); At(Start + 32 * Sector, fat); At(Start + (32 + table) * Sector, fat);
        foreach (var f in folders) At(Place(f.At), FatFolder(f, label));

        // The disc's own file system, with the same files in the same place
        uint Lba(uint cluster) => (uint)(Place(cluster) / Block);
        for (var i = 0; i < folders.Length; i++) folders[i].Lba = (uint)(22 + i);
        var size = Place(2 + clusters);
        var disc = new byte[(22 + folders.Length) * Block];
        // The partition table of a USB stick
        var p = disc.AsSpan(446); p[1] = 0xFE; p[2] = 0xFF; p[3] = 0xFF; p[4] = 0x0C; p[5] = 0xFE; p[6] = 0xFF; p[7] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(p[8..], Start / Sector); BinaryPrimitives.WriteUInt32LittleEndian(p[12..], total);
        BinaryPrimitives.WriteUInt32LittleEndian(disc.AsSpan(440), (uint)Random.Shared.Next()); disc[510] = 0x55; disc[511] = 0xAA;
        var paths = Paths(folders, true);
        var v = disc.AsSpan(16 * Block);
        v[0] = 1; "CD001\u0001"u8.CopyTo(v[1..]); v[8..72].Fill((byte)' '); Encoding.ASCII.GetBytes(label).CopyTo(v[40..]);
        Both(v[80..], (uint)(size / Block)); Both16(v[120..], 1); Both16(v[124..], 1); Both16(v[128..], Block); Both(v[132..], (uint)paths.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(v[140..], 20); BinaryPrimitives.WriteUInt32BigEndian(v[148..], 21);
        Record("\0", root.Lba, Block, true).CopyTo(v[156..]);
        v[190..813].Fill((byte)' ');
        foreach (var t in new[] { 813, 830, 847, 864 }) { v.Slice(t, 16).Fill((byte)'0'); v[t + 16] = 0; }
        v[881] = 1;
        v = disc.AsSpan(17 * Block); "\0CD001\u0001EL TORITO SPECIFICATION"u8.CopyTo(v); BinaryPrimitives.WriteUInt32LittleEndian(v[71..], 19);
        v = disc.AsSpan(18 * Block); v[0] = 255; "CD001\u0001"u8.CopyTo(v[1..]);
        v = disc.AsSpan(19 * Block); v[0] = 1; v[1] = 0xEF; v[30] = 0x55; v[31] = 0xAA;
        ushort sum = 0; for (var i = 0; i < 32; i += 2) sum += BinaryPrimitives.ReadUInt16LittleEndian(v[i..]);
        BinaryPrimitives.WriteUInt16LittleEndian(v[28..], (ushort)-sum);
        v[32] = 0x88; BinaryPrimitives.WriteUInt16LittleEndian(v[38..], LoaderSize / Sector); BinaryPrimitives.WriteUInt32LittleEndian(v[40..], LoaderStart / Block);
        paths.CopyTo(disc, 20 * Block); Paths(folders, false).CopyTo(disc, 21 * Block);
        foreach (var f in folders)
        {
            var o = (int)f.Lba * Block;
            void Add(byte[] r) { r.CopyTo(disc, o); o += r.Length; }
            Add(Record("\0", f.Lba, Block, true)); Add(Record("\u0001", (f.Parent ?? f).Lba, Block, true));
            // Without version numbers such as ";1", because Microsoft's boot manager takes names literally
            foreach (var x in f.Folders.Select(x => (x.Name, Data: Record(x.Name, x.Lba, Block, true))).Concat(f.Files.Select(x => (x.Name, Data: Record(x.Name, Lba(x.At), (uint)x.Size, false)))).OrderBy(x => x.Name, StringComparer.Ordinal)) Add(x.Data);
        }
        At(0, disc);
        At(LoaderStart, small12);
        to.SetLength(size);
        await to.FlushAsync();
    }

    /// <summary>A small FAT12 volume with only the boot manager. A disc must start from one of these; the boot manager then reads the rest from the disc itself.</summary>
    static byte[] LoaderVolume(byte[] loader)
    {
        const int fat = 6, root = 32; // sectors
        const int data = (1 + 2 * fat + root) * Sector;
        if (data + loader.Length + 3 * Cluster > LoaderSize) throw new InvalidDataException("The boot manager in this image is too large.");
        var v = new byte[LoaderSize];
        new byte[] { 0xEB, 0x3C, 0x90 }.CopyTo(v, 0); "MSDOS5.0"u8.CopyTo(v.AsSpan(3));
        BinaryPrimitives.WriteUInt16LittleEndian(v.AsSpan(11), Sector); v[13] = Cluster / Sector; v[14] = 1; v[16] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(v.AsSpan(17), root * Sector / 32); BinaryPrimitives.WriteUInt16LittleEndian(v.AsSpan(19), LoaderSize / Sector); v[21] = 0xF8; v[22] = fat; v[24] = 32; v[26] = 64;
        v[38] = 0x29; BinaryPrimitives.WriteUInt32LittleEndian(v.AsSpan(39), (uint)Random.Shared.Next()); "EFIBOOT    FAT12   "u8.CopyTo(v.AsSpan(43)); v[510] = 0x55; v[511] = 0xAA;
        Folder top = new(""), efi = new("EFI") { Parent = top, At = 2 }, boot = new("BOOT") { Parent = efi, At = 3 };
        top.Folders.Add(efi); efi.Folders.Add(boot); boot.Files.Add(new("BOOTX64.EFI") { At = 4, Size = loader.Length });
        void Entry(int c, int n)
        {
            for (var copy = 0; copy < 2; copy++)
            {
                var b = v.AsSpan((1 + copy * fat) * Sector + c * 3 / 2);
                if (c % 2 == 0) { b[0] = (byte)n; b[1] = (byte)(b[1] & 0xF0 | n >> 8); } else { b[0] = (byte)(b[0] & 0x0F | n << 4); b[1] = (byte)(n >> 4); }
            }
        }
        Entry(0, 0xFF8); Entry(1, 0xFFF); Entry(2, 0xFFF); Entry(3, 0xFFF);
        var last = 4 + (loader.Length - 1) / Cluster;
        for (var c = 4; c <= last; c++) Entry(c, c == last ? 0xFFF : c + 1);
        FatFolder(top, "EFIBOOT").AsSpan(0, 1024).CopyTo(v.AsSpan((1 + 2 * fat) * Sector));
        FatFolder(efi, "").CopyTo(v, data); FatFolder(boot, "").CopyTo(v, data + Cluster); loader.CopyTo(v, data + 2 * Cluster);
        return v;
    }

    static void Both(Span<byte> b, uint v) { BinaryPrimitives.WriteUInt32LittleEndian(b, v); BinaryPrimitives.WriteUInt32BigEndian(b[4..], v); }
    static void Both16(Span<byte> b, ushort v) { BinaryPrimitives.WriteUInt16LittleEndian(b, v); BinaryPrimitives.WriteUInt16BigEndian(b[2..], v); }

    static byte[] Record(string name, uint lba, uint size, bool folder)
    {
        var r = new byte[33 + name.Length + (name.Length + 1) % 2];
        r[0] = (byte)r.Length; Both(r.AsSpan(2), lba); Both(r.AsSpan(10), size);
        var n = DateTime.UtcNow;
        r[18] = (byte)(n.Year - 1900); r[19] = (byte)n.Month; r[20] = (byte)n.Day; r[21] = (byte)n.Hour; r[22] = (byte)n.Minute; r[23] = (byte)n.Second;
        r[25] = (byte)(folder ? 2 : 0); Both16(r.AsSpan(28), 1); r[32] = (byte)name.Length; Encoding.ASCII.GetBytes(name).CopyTo(r, 33);
        return r;
    }

    static byte[] Paths(Folder[] folders, bool little)
    {
        var m = new MemoryStream();
        foreach (var f in folders)
        {
            var name = f.Name.Length == 0 ? "\0" : f.Name;
            var r = new byte[8 + name.Length + name.Length % 2];
            r[0] = (byte)name.Length;
            var parent = (ushort)(Array.IndexOf(folders, f.Parent ?? f) + 1);
            if (little) { BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(2), f.Lba); BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(6), parent); }
            else { BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(2), f.Lba); BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(6), parent); }
            Encoding.ASCII.GetBytes(name).CopyTo(r, 8);
            m.Write(r);
        }
        return m.ToArray();
    }

    static byte[] FatFolder(Folder f, string label)
    {
        var b = new byte[Cluster];
        var o = 0;
        var now = DateTime.UtcNow;
        var date = (ushort)(now.Year - 1980 << 9 | now.Month << 5 | now.Day);
        void Short(string eleven, byte kind, uint at, long size)
        {
            var e = b.AsSpan(o, 32); o += 32;
            Encoding.ASCII.GetBytes(eleven).CopyTo(e); e[11] = kind;
            foreach (var d in new[] { 16, 18, 24 }) BinaryPrimitives.WriteUInt16LittleEndian(e[d..], date);
            BinaryPrimitives.WriteUInt16LittleEndian(e[20..], (ushort)(at >> 16)); BinaryPrimitives.WriteUInt16LittleEndian(e[26..], (ushort)at); BinaryPrimitives.WriteUInt32LittleEndian(e[28..], (uint)size);
        }
        void Named(string name, byte kind, uint at, long size)
        {
            var (stem, tail) = name.Split('.') is [var s, var t] ? (s, t) : (name, "");
            var eleven = (stem.Length > 8 ? stem[..6] + "~1" : stem).PadRight(8) + tail.PadRight(3);
            if (stem.Length > 8)
            {
                byte sum = 0; foreach (var c in eleven) sum = (byte)((sum >> 1 | sum << 7) + (byte)c);
                int[] places = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
                var parts = (name.Length + 12) / 13; // each extra entry holds 13 letters, the last part of the name comes first
                for (var n = parts; n > 0; n--)
                {
                    var e = b.AsSpan(o, 32); o += 32;
                    e[0] = (byte)(n == parts ? 0x40 | n : n); e[11] = 0x0F; e[13] = sum;
                    for (int i = 0, k = (n - 1) * 13; i < 13; i++, k++) BinaryPrimitives.WriteUInt16LittleEndian(e[places[i]..], k < name.Length ? name[k] : k == name.Length ? (ushort)0 : (ushort)0xFFFF);
                }
            }
            Short(eleven, kind, at, size);
        }
        if (f.Parent is null) Short(label.PadRight(11)[..11], 8, 0, 0);
        else { Short(".          ", 0x10, f.At, 0); Short("..         ", 0x10, f.Parent.Parent is null ? 0 : f.Parent.At, 0); }
        foreach (var x in f.Folders) Named(x.Name, 0x10, x.At, 0);
        foreach (var x in f.Files) Named(x.Name, 0x20, x.At, x.Size);
        return b;
    }
}
