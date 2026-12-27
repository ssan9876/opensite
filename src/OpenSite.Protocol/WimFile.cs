using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace OpenSite.Protocol;

/// <summary>
/// Reads files out of a boot image (.wim) and adds files to it, without DISM or wimlib, so it works the same on Windows and Linux.
/// Adding only appends: new files, a new copy of the changed folder and a new table go to the end, and the header is pointed at them last.
/// Handles what boot images use: LZX, XPRESS or no compression, in parts of 32 KB.
/// </summary>
public sealed class WimFile
{
    const int HeaderSize = 208, Part = 32768, Compressed = 4, Metadata = 2;
    readonly record struct Resource(long Size, byte Flags, long Offset, long Original)
    {
        public static Resource Read(ReadOnlySpan<byte> b) => new((long)(BinaryPrimitives.ReadUInt64LittleEndian(b) & 0xFFFFFFFFFFFFFF), b[7], BinaryPrimitives.ReadInt64LittleEndian(b[8..]), BinaryPrimitives.ReadInt64LittleEndian(b[16..]));
        public void Write(Span<byte> b) { BinaryPrimitives.WriteUInt64LittleEndian(b, (ulong)Size | (ulong)Flags << 56); BinaryPrimitives.WriteInt64LittleEndian(b[8..], Offset); BinaryPrimitives.WriteInt64LittleEndian(b[16..], Original); }
    }

    readonly Stream _s;
    readonly byte[] _header = new byte[HeaderSize];
    readonly bool _lzx, _xpress;
    byte[] _table;
    readonly Dictionary<string, Resource> _blobs = [];
    readonly List<int> _images = []; // where each image's metadata is in the table

    public int Images => _images.Count;

    public WimFile(Stream s)
    {
        _s = s;
        s.Position = 0;
        if (s.ReadAtLeast(_header, HeaderSize, false) < HeaderSize || !_header.AsSpan(0, 8).SequenceEqual("MSWIM\0\0\0"u8)) throw new InvalidDataException("This is not a Windows image (.wim) file.");
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(_header.AsSpan(16));
        (_xpress, _lzx) = ((flags & 0x20000) != 0, (flags & 0x40000) != 0);
        var part = BinaryPrimitives.ReadUInt32LittleEndian(_header.AsSpan(20));
        if (BinaryPrimitives.ReadUInt32LittleEndian(_header.AsSpan(12)) != 0x10D00 || (flags & 2) != 0 && (!_lzx && !_xpress || part != Part)) throw new InvalidDataException("This image uses a kind of compression that boot images cannot have.");
        if (BinaryPrimitives.ReadUInt16LittleEndian(_header.AsSpan(42)) != 1) throw new InvalidDataException("This image is split into several files.");
        var table = Resource.Read(_header.AsSpan(48));
        if (table.Original > 256 << 20 || table.Original % 50 != 0) throw new InvalidDataException("The table inside this image is damaged.");
        _table = Read(table);
        for (var i = 0; i < _table.Length; i += 50)
        {
            var r = Resource.Read(_table.AsSpan(i));
            if ((r.Flags & Metadata) != 0) _images.Add(i); else _blobs[Convert.ToHexString(_table.AsSpan(i + 30, 20))] = r;
        }
    }

    // ---- Reading ----

    byte[] Read(Resource r)
    {
        if (r.Original is < 0 or > int.MaxValue - 64 || r.Size is < 0 or > int.MaxValue - 64 || r.Offset < 0 || r.Offset > _s.Length - r.Size || (r.Flags & 0x18) != 0) throw new InvalidDataException("A part of this image is damaged, or stored in a way that boot images do not use.");
        var raw = new byte[r.Size];
        _s.Position = r.Offset;
        _s.ReadExactly(raw);
        if ((r.Flags & Compressed) == 0) return raw.Length == r.Original ? raw : throw new InvalidDataException("A part of this image is damaged.");
        var result = new byte[r.Original];
        var parts = (int)((r.Original + Part - 1) / Part);
        var data = (parts - 1) * 4; // offsets of all parts but the first come before them
        for (var i = 0; i < parts; i++)
        {
            int At(int n) => n == 0 ? 0 : n == parts ? raw.Length - data : BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan((n - 1) * 4));
            var (from, to) = (At(i), At(i + 1));
            var size = Math.Min(Part, result.Length - i * Part);
            if (from < 0 || to < from || data + to > raw.Length) throw new InvalidDataException("A part of this image is damaged.");
            var input = raw.AsSpan(data + from, to - from);
            var output = result.AsSpan(i * Part, size);
            try { if (input.Length == size) input.CopyTo(output); else if (_lzx) WimDecoder.Lzx(input, output); else WimDecoder.Xpress(input, output); }
            catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException) { throw new InvalidDataException("A part of this image is damaged."); }
        }
        return result;
    }

    byte[] Tree(int image)
    {
        if (image < 1 || image > _images.Count) throw new InvalidDataException($"This file has no image number {image}.");
        var data = Read(Resource.Read(_table.AsSpan(_images[image - 1])));
        return SHA1.HashData(data).AsSpan().SequenceEqual(_table.AsSpan(_images[image - 1] + 30, 20)) ? data : throw new InvalidDataException("The folder list of this image is damaged.");
    }

    /// <param name="Entry">Where the entry starts. Size includes its named streams.</param>
    readonly record struct Node(int Entry, int Size, string Name, bool Folder, long Children, string Hash);

    static int Align(int n) => (n + 7) & ~7;

    /// <summary>The entries of a folder. End is where the closing mark is.</summary>
    static (List<Node> Items, int End) List(byte[] tree, long at)
    {
        var list = new List<Node>();
        if (at <= 0 || at > tree.Length - 8) return at == 0 ? (list, 0) : throw new InvalidDataException("The folder list of this image is damaged.");
        var i = (int)at;
        while (true)
        {
            var length = BinaryPrimitives.ReadInt64LittleEndian(tree.AsSpan(i));
            if (length == 0) return (list, i);
            if (length is < 102 or > 100_000 || i + length > tree.Length) throw new InvalidDataException("The folder list of this image is damaged.");
            var size = Align((int)length);
            for (int n = BinaryPrimitives.ReadUInt16LittleEndian(tree.AsSpan(i + 96)), k = 0; k < n; k++) size += Align((int)BinaryPrimitives.ReadInt64LittleEndian(tree.AsSpan(i + size)));
            var hash = tree.AsSpan(i + 64, 20);
            // A file with named streams keeps the hash of its contents with the unnamed one
            if (hash.IndexOfAnyExcept((byte)0) < 0)
                for (int k = Align((int)length); k < size; k += Align((int)BinaryPrimitives.ReadInt64LittleEndian(tree.AsSpan(i + k))))
                    if (BinaryPrimitives.ReadUInt16LittleEndian(tree.AsSpan(i + k + 36)) == 0) hash = tree.AsSpan(i + k + 16, 20);
            list.Add(new(i, size, Encoding.Unicode.GetString(tree, i + 102, BinaryPrimitives.ReadUInt16LittleEndian(tree.AsSpan(i + 100))), (BinaryPrimitives.ReadUInt32LittleEndian(tree.AsSpan(i + 8)) & 0x10) != 0, BinaryPrimitives.ReadInt64LittleEndian(tree.AsSpan(i + 16)), Convert.ToHexString(hash)));
            i += size;
        }
    }

    static Node Root(byte[] tree) => List(tree, Align(Math.Max(8, BinaryPrimitives.ReadInt32LittleEndian(tree)))).Items is [var root, ..] ? root : throw new InvalidDataException("The folder list of this image is damaged.");

    static Node? Find(byte[] tree, string path)
    {
        var at = Root(tree);
        foreach (var name in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var items = List(tree, at.Children).Items;
            var i = items.FindIndex(n => n.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (i < 0) return null;
            at = items[i];
        }
        return at;
    }

    /// <summary>The contents of a file, or null if it is not in the image.</summary>
    public byte[]? ReadFile(int image, string path)
    {
        if (Find(Tree(image), path) is not { Folder: false } f) return null;
        if (f.Hash.All(c => c == '0')) return [];
        if (!_blobs.TryGetValue(f.Hash, out var r)) throw new InvalidDataException($"{path} is missing from this image.");
        var data = Read(r);
        return Convert.ToHexString(SHA1.HashData(data)) == f.Hash ? data : throw new InvalidDataException($"{path} is damaged in this image.");
    }

    /// <summary>Reads everything and compares the hashes. Returns the number of files that were checked.</summary>
    public int Verify()
    {
        for (var i = 1; i <= _images.Count; i++) Tree(i);
        foreach (var (hash, r) in _blobs) if (Convert.ToHexString(SHA1.HashData(Read(r))) != hash) throw new InvalidDataException("A file in this image is damaged.");
        return _blobs.Count;
    }

    // ---- Adding ----

    /// <summary>Adds files to a folder that exists, replacing those with the same name, and makes this the image that the file starts.</summary>
    public void Add(int image, string folder, params (string Name, byte[] Data)[] files)
    {
        var tree = Tree(image);
        if (Find(tree, folder) is not { Folder: true } to) throw new InvalidDataException($"This image has no folder {folder}, so it is not a Windows PE image.");
        var items = List(tree, to.Children).Items;
        var added = new MemoryStream();
        var blobs = new List<(byte[] Hash, Resource At)>();
        _s.Position = _s.Length;
        foreach (var n in items) if (!files.Any(f => f.Name.Equals(n.Name, StringComparison.OrdinalIgnoreCase))) added.Write(tree, n.Entry, n.Size);
        var security = items.Count > 0 ? items.Select(n => BinaryPrimitives.ReadInt32LittleEndian(tree.AsSpan(n.Entry + 12))).First() : -1;
        foreach (var (name, data) in files)
        {
            var hash = data.Length == 0 ? new byte[20] : SHA1.HashData(data);
            if (data.Length > 0 && !_blobs.ContainsKey(Convert.ToHexString(hash)))
            {
                var r = new Resource(data.Length, 0, _s.Position, data.Length);
                _s.Write(data);
                blobs.Add((hash, r));
                _blobs[Convert.ToHexString(hash)] = r;
            }
            var text = Encoding.Unicode.GetBytes(name);
            var e = new byte[Align(102 + text.Length + 2)];
            BinaryPrimitives.WriteInt64LittleEndian(e, e.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(8), 0x20); // an ordinary file
            BinaryPrimitives.WriteInt32LittleEndian(e.AsSpan(12), security);
            var now = DateTime.UtcNow.ToFileTimeUtc();
            foreach (var t in new[] { 40, 48, 56 }) BinaryPrimitives.WriteInt64LittleEndian(e.AsSpan(t), now);
            hash.CopyTo(e, 64);
            BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(100), (ushort)text.Length);
            text.CopyTo(e, 102);
            added.Write(e);
        }
        added.Write(new byte[8]);

        // The folder gets a new list at the end; everything else stays where it is
        var start = Align(tree.Length);
        var grown = new byte[start + added.Length];
        tree.CopyTo(grown, 0);
        added.ToArray().CopyTo(grown, start);
        BinaryPrimitives.WriteInt64LittleEndian(grown.AsSpan(to.Entry + 16), start);
        var place = new Resource(grown.Length, Metadata, _s.Position, grown.Length);
        _s.Write(grown);
        place.Write(_table.AsSpan(_images[image - 1]));
        SHA1.HashData(grown).CopyTo(_table, _images[image - 1] + 30);

        var table = new byte[_table.Length + blobs.Count * 50];
        _table.CopyTo(table, 0);
        for (var i = 0; i < blobs.Count; i++)
        {
            var b = table.AsSpan(_table.Length + i * 50, 50);
            blobs[i].At.Write(b);
            BinaryPrimitives.WriteUInt16LittleEndian(b[24..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(b[26..], 1);
            blobs[i].Hash.CopyTo(b[30..]);
        }
        _table = table;
        new Resource(table.Length, Metadata, _s.Position, table.Length).Write(_header.AsSpan(48));
        _s.Write(table);
        place.Write(_header.AsSpan(96));
        BinaryPrimitives.WriteInt32LittleEndian(_header.AsSpan(120), image);
        _header.AsSpan(124, 24).Clear(); // the old checksums no longer fit
        _s.Position = 0;
        _s.Write(_header);
        _s.Flush();
    }
}

/// <summary>The two kinds of compression in boot images.</summary>
static class WimDecoder
{
    /// <summary>Turns the lengths of codes into a table that is looked up with the next bits.</summary>
    sealed class Codes
    {
        readonly ushort[] _symbols;
        readonly int[] _first = new int[18], _index = new int[18], _count = new int[18];
        public Codes(ReadOnlySpan<byte> lengths)
        {
            foreach (var l in lengths) _count[l]++;
            _count[0] = 0;
            int code = 0, index = 0;
            for (var l = 1; l <= 16; l++) { code <<= 1; _first[l] = code; _index[l] = index; code += _count[l]; index += _count[l]; }
            _symbols = new ushort[Math.Max(1, index)];
            var next = (int[])_index.Clone();
            for (var i = 0; i < lengths.Length; i++) if (lengths[i] > 0) _symbols[next[lengths[i]]++] = (ushort)i;
        }
        /// <param name="bits">The next 16 bits.</param>
        public int Look(int bits, out int length)
        {
            for (length = 1; length <= 16; length++)
            {
                var code = (bits >> (16 - length)) - _first[length];
                if (code >= 0 && code < _count[length]) return _symbols[_index[length] + code];
            }
            throw new IndexOutOfRangeException();
        }
    }

    ref struct Bits(ReadOnlySpan<byte> data)
    {
        readonly ReadOnlySpan<byte> _data = data;
        public int At; // in bits
        readonly int Word(int n) => n * 2 + 1 < _data.Length ? _data[n * 2] | _data[n * 2 + 1] << 8 : 0;
        public readonly int Peek()
        {
            var n = At >> 4;
            var two = (uint)Word(n) << 16 | (uint)Word(n + 1);
            return (int)(two << (At & 15) >> 16);
        }
        public int Take(int n) { if (n == 0) return 0; var v = Peek() >> (16 - n); At += n; if (At > _data.Length * 8 + 32) throw new IndexOutOfRangeException(); return v; }
        public int Symbol(Codes c) { var s = c.Look(Peek(), out var l); At += l; if (At > _data.Length * 8 + 32) throw new IndexOutOfRangeException(); return s; }
    }

    static void Lengths(ref Bits b, scoped Span<byte> lengths)
    {
        Span<byte> pre = stackalloc byte[20];
        for (var i = 0; i < 20; i++) pre[i] = (byte)b.Take(4);
        var codes = new Codes(pre);
        for (var i = 0; i < lengths.Length;)
        {
            var s = b.Symbol(codes);
            if (s is 17 or 18) { for (var run = s == 17 ? 4 + b.Take(4) : 20 + b.Take(5); run > 0 && i < lengths.Length; run--) lengths[i++] = 0; continue; }
            var repeat = 1;
            if (s == 19) { repeat = 4 + b.Take(1); s = b.Symbol(codes); }
            var v = (byte)((lengths[i] - s + 17) % 17);
            for (; repeat > 0 && i < lengths.Length; repeat--) lengths[i++] = v;
        }
    }

    public static void Lzx(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var b = new Bits(input);
        Span<byte> main = stackalloc byte[496], lengths = stackalloc byte[249], aligned = stackalloc byte[8];
        main.Clear(); lengths.Clear();
        int r0 = 1, r1 = 1, r2 = 1, at = 0;
        while (at < output.Length)
        {
            var kind = b.Take(3);
            var end = at + (b.Take(1) == 1 ? 32768 : b.Take(16));
            if (end > output.Length || end == at) throw new IndexOutOfRangeException();
            if (kind == 3)
            {
                b.At = (b.At | 15) + 1; // a whole word is skipped if it was aligned already
                var p = b.At / 8;
                r0 = BinaryPrimitives.ReadInt32LittleEndian(input[p..]); r1 = BinaryPrimitives.ReadInt32LittleEndian(input[(p + 4)..]); r2 = BinaryPrimitives.ReadInt32LittleEndian(input[(p + 8)..]);
                var size = end - at;
                input.Slice(p + 12, size).CopyTo(output[at..]);
                at = end;
                b.At = (p + 12 + size + (size & 1)) * 8;
                continue;
            }
            if (kind is not (1 or 2)) throw new IndexOutOfRangeException();
            if (kind == 2) for (var i = 0; i < 8; i++) aligned[i] = (byte)b.Take(3);
            Lengths(ref b, main[..256]);
            Lengths(ref b, main[256..]);
            Lengths(ref b, lengths);
            Codes mains = new(main), longer = new(lengths), low = new(kind == 2 ? aligned : []);
            while (at < end)
            {
                var s = b.Symbol(mains);
                if (s < 256) { output[at++] = (byte)s; continue; }
                s -= 256;
                var length = (s & 7) + 2;
                if (length == 9) length += b.Symbol(longer);
                var slot = s >> 3;
                int offset;
                if (slot == 0) offset = r0;
                else if (slot == 1) (offset, r1, r0) = (r1, r0, r1);
                else if (slot == 2) (offset, r2, r0) = (r2, r0, r2);
                else
                {
                    var extra = slot < 4 ? 0 : slot / 2 - 1;
                    offset = (slot < 4 ? slot : 2 + (slot & 1) << extra) - 2;
                    if (kind == 2 && extra >= 3) { offset += b.Take(extra - 3) << 3; offset += b.Symbol(low); }
                    else offset += b.Take(extra);
                    (r2, r1, r0) = (r1, r0, offset);
                }
                if (offset < 1 || offset > at || at + length > end) throw new IndexOutOfRangeException();
                for (; length > 0; length--, at++) output[at] = output[at - offset];
            }
        }
        // Targets of x86 calls were made absolute, because that compresses better
        for (var i = 0; i < output.Length - 10; i++)
        {
            if (output[i] != 0xE8) continue;
            var v = BinaryPrimitives.ReadInt32LittleEndian(output[(i + 1)..]);
            if (v >= 0) { if (v < 12000000) BinaryPrimitives.WriteInt32LittleEndian(output[(i + 1)..], v - i); }
            else if (v >= -i) BinaryPrimitives.WriteInt32LittleEndian(output[(i + 1)..], v + 12000000);
            i += 4;
        }
    }

    public static void Xpress(ReadOnlySpan<byte> input, Span<byte> output)
    {
        Span<byte> lengths = stackalloc byte[512];
        for (var i = 0; i < 256; i++) { lengths[i * 2] = (byte)(input[i] & 15); lengths[i * 2 + 1] = (byte)(input[i] >> 4); }
        var codes = new Codes(lengths);
        // Single bytes lie between the 16-bit words, right after the words that have been looked at so far
        int next = 256, have = 32, at = 0;
        var bits = 0u;
        int Word(ReadOnlySpan<byte> d) { var v = next + 1 < d.Length ? d[next] | d[next + 1] << 8 : 0; next += 2; return v; }
        bits = (uint)Word(input) << 16; bits |= (uint)Word(input);
        void Use(ReadOnlySpan<byte> d, int n) { bits <<= n; have -= n; if (have < 16) { bits |= (uint)Word(d) << (16 - have); have += 16; } }
        while (at < output.Length)
        {
            if (next > input.Length + 8) throw new IndexOutOfRangeException();
            var s = codes.Look((int)(bits >> 16), out var l);
            Use(input, l);
            if (s < 256) { output[at++] = (byte)s; continue; }
            int length = s & 15, log = s >> 4 & 15;
            var offset = 1 << log;
            if (log > 0) offset |= (int)(bits >> (32 - log));
            if (length == 15)
            {
                length = 15 + input[next++];
                if (length == 270) { length = input[next] | input[next + 1] << 8; next += 2; }
            }
            Use(input, log);
            length += 3;
            if (offset > at || at + length > output.Length) throw new IndexOutOfRangeException();
            for (; length > 0; length--, at++) output[at] = output[at - offset];
        }
    }
}
