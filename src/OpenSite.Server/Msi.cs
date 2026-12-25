using System.Buffers.Binary;
using System.Text;

namespace OpenSite.Server;

/// <summary>Reads the Property table of a Windows Installer file. Works on Linux too, where Windows Installer does not exist.</summary>
public static class Msi
{
    public static Dictionary<string, string> Properties(Stream file)
    {
        try { return new Reader(file).Properties(); }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or EndOfStreamException or OverflowException) { throw new InvalidDataException("This is not a readable Windows Installer file."); }
    }

    /// <summary>A Windows Installer file is a small file system (Compound File Binary). Streams hold the database tables.</summary>
    sealed class Reader
    {
        const uint End = 0xFFFFFFFE;
        const int MaxStream = 64 * 1024 * 1024;
        readonly Stream _file;
        readonly int _sector, _miniSector, _cutoff;
        readonly uint[] _fat, _miniFat;
        readonly byte[] _mini;
        readonly Dictionary<string, (uint Start, long Size)> _streams = [];

        public Reader(Stream file)
        {
            _file = file;
            var h = new byte[512];
            file.ReadExactly(h);
            if (BinaryPrimitives.ReadUInt64LittleEndian(h) != 0xE11AB1A1E011CFD0) throw new InvalidDataException("This is not a Windows Installer file.");
            int shift = U16(h, 30), miniShift = U16(h, 32);
            if (shift is not (9 or 12) || miniShift != 6) throw new InvalidDataException("This is not a readable Windows Installer file.");
            (_sector, _miniSector, _cutoff) = (1 << shift, 1 << miniShift, (int)U32(h, 56));
            var tables = Enumerable.Range(0, 109).Select(i => U32(h, 76 + i * 4)).ToList();
            for (uint next = U32(h, 68), n = 0; next < End - 1 && n < 10000; n++)
            {
                var s = Sector(next);
                for (var i = 0; i < _sector / 4 - 1; i++) tables.Add(U32(s, i * 4));
                next = U32(s, _sector - 4);
            }
            _fat = tables.Where(t => t < End - 1).SelectMany(t => Numbers(Sector(t))).ToArray();
            _miniFat = U32(h, 60) >= End - 1 ? [] : Numbers(Chain(U32(h, 60), long.MaxValue)).ToArray();
            var dir = Chain(U32(h, 48), long.MaxValue);
            (uint, long) root = (End, 0);
            for (var at = 0; at + 128 <= dir.Length; at += 128)
            {
                var length = U16(dir, at + 64);
                var entry = (U32(dir, at + 116), (long)BinaryPrimitives.ReadUInt32LittleEndian(dir.AsSpan(at + 120)));
                if (dir[at + 66] == 5) root = entry;
                else if (dir[at + 66] == 2 && length is >= 2 and <= 64) _streams[Name(Encoding.Unicode.GetString(dir, at, length - 2))] = entry;
            }
            _mini = root.Item1 >= End - 1 ? [] : Chain(root.Item1, root.Item2);
        }

        static int U16(byte[] b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at));
        static uint U32(byte[] b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
        static IEnumerable<uint> Numbers(byte[] b) { for (var i = 0; i + 4 <= b.Length; i += 4) yield return U32(b, i); }

        byte[] Sector(uint n)
        {
            var b = new byte[_sector];
            _file.Position = (n + 1L) * _sector;
            _file.ReadAtLeast(b, _sector, false);
            return b;
        }

        byte[] Chain(uint at, long size)
        {
            using var m = new MemoryStream();
            for (; at < End - 1 && m.Length < size; at = _fat[at]) { if (m.Length > MaxStream) throw new InvalidDataException("This Windows Installer file is damaged."); m.Write(Sector(at)); }
            return size < m.Length ? m.ToArray()[..(int)size] : m.ToArray();
        }

        byte[] Read(string name)
        {
            if (!_streams.TryGetValue(name, out var s)) throw new InvalidDataException("This file has no Windows Installer database.");
            if (s.Size > MaxStream) throw new InvalidDataException("This Windows Installer file is too large to read.");
            if (s.Size >= _cutoff) return Chain(s.Start, s.Size);
            var b = new byte[s.Size];
            var done = 0;
            for (var at = s.Start; done < b.Length; at = _miniFat[at]) { var n = Math.Min(_miniSector, b.Length - done); Array.Copy(_mini, (int)at * _miniSector, b, done, n); done += n; }
            return b;
        }

        /// <summary>Table names are packed, two characters in one.</summary>
        static string Name(string packed)
        {
            const string set = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz._";
            var s = new StringBuilder();
            foreach (var c in packed)
                if (c is >= '\u3800' and < '\u4800') s.Append(set[(c - 0x3800) & 63]).Append(set[(c - 0x3800) >> 6]);
                else if (c is >= '\u4800' and < '\u4840') s.Append(set[c - 0x4800]);
                else if (c == '\u4840') s.Append('!');
                else s.Append(c);
            return s.ToString();
        }

        public Dictionary<string, string> Properties()
        {
            byte[] pool = Read("!_StringPool"), data = Read("!_StringData"), table = Read("!Property");
            var encoding = U16(pool, 0) == 65001 ? Encoding.UTF8 : Encoding.Latin1;
            var wide = (U16(pool, 2) & 0x8000) != 0;
            var strings = new List<string> { "" };
            for (int i = 4, at = 0; i + 4 <= pool.Length; i += 4)
            {
                int size = U16(pool, i), used = U16(pool, i + 2);
                if (size == 0 && used != 0 && i + 8 <= pool.Length) { i += 4; size = U16(pool, i) | U16(pool, i + 2) << 16; }
                strings.Add(encoding.GetString(data, at, size));
                at += size;
            }
            var width = wide ? 3 : 2;
            var rows = table.Length / (2 * width);
            string Text(int n) { var o = n * width; return strings[U16(table, o) | (wide ? table[o + 2] << 16 : 0)]; }
            return Enumerable.Range(0, rows).ToDictionary(r => Text(r), r => Text(rows + r)); // stored column by column
        }
    }
}
