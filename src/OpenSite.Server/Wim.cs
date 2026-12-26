using System.Buffers.Binary;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace OpenSite.Server;

/// <summary>One image in a .wim file. Edition is Microsoft's short name, such as Enterprise.</summary>
public sealed record WimEdition(int Index, string Name, string Edition, string Version, string Architecture, string[] Languages, long Size);

/// <summary>Reads what a .wim or .esd file says about itself. Applying one is left to Windows' own tools.</summary>
public static class Wim
{
    public static List<WimEdition> Read(Stream s)
    {
        var h = new byte[208];
        s.Position = 0;
        if (s.ReadAtLeast(h, h.Length, false) < h.Length || !h.AsSpan(0, 8).SequenceEqual("MSWIM\0\0\0"u8)) throw new ContentException("This is not a Windows image (.wim) file.");
        if (BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(42)) > 1) throw new ContentException("This image is split into several files. Join them first, for example with DISM /Export-Image.");
        var size = (long)(BinaryPrimitives.ReadUInt64LittleEndian(h.AsSpan(72)) & 0xFFFFFFFFFFFFFF);
        var at = BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(80));
        if ((h[79] & 4) != 0 || size is < 2 or > 64 << 20 || at < 208 || at > s.Length - size) throw new ContentException("The description inside this image file is damaged.");
        var xml = new byte[size];
        s.Position = at;
        s.ReadExactly(xml);
        XElement root;
        try
        {
            using var text = XmlReader.Create(new StringReader(Encoding.Unicode.GetString(xml).TrimStart('\uFEFF').TrimEnd('\0')), new() { DtdProcessing = DtdProcessing.Prohibit });
            root = XElement.Load(text);
        }
        catch (XmlException) { throw new ContentException("The description inside this image file is damaged."); }
        return root.Elements("IMAGE").Select(i =>
        {
            var w = i.Element("WINDOWS");
            var v = w?.Element("VERSION");
            string T(XElement? e, string n) => Inventory.Text(e?.Element(n)?.Value, 200);
            return new WimEdition((int?)i.Attribute("INDEX") ?? 0, T(i, "DISPLAYNAME") is { Length: > 0 } d ? d : T(i, "NAME"), T(w, "EDITIONID"), v is null ? "" : $"{T(v, "MAJOR")}.{T(v, "MINOR")}.{T(v, "BUILD")}.{T(v, "SPBUILD")}",
                T(w, "ARCH") switch { "0" => "x86", "9" => "x64", "12" => "arm64", var x => x }, w?.Element("LANGUAGES")?.Elements("LANGUAGE").Select(l => Inventory.Text(l.Value, 20)).Take(50).ToArray() ?? [], long.TryParse(T(i, "TOTALBYTES"), out var n) ? n : 0);
        }).Where(i => i.Index > 0).OrderBy(i => i.Index).ToList();
    }
}

/// <summary>Opens a file on the site server, or one inside a Windows ISO file there.</summary>
public sealed class SourceFile : IDisposable
{
    readonly FileStream _file;
    readonly DiscUtils.Udf.UdfReader? _disc;
    public Stream Stream { get; }
    public SourceFile(string path, string inner)
    {
        _file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        try
        {
            if (inner.Length == 0) { Stream = _file; return; }
            if (!DiscUtils.Udf.UdfReader.Detect(_file)) throw new ContentException("This ISO file has no UDF file system, so it is not a Windows installation disc.");
            _disc = new(_file);
            var name = inner.Replace('/', '\\');
            if (!_disc.FileExists(name)) throw new ContentException($"The ISO file does not contain {inner}.");
            Stream = _disc.OpenFile(name, FileMode.Open, FileAccess.Read);
        }
        catch (Exception e) when (e is not ContentException) { Dispose(); if (e is IOException or UnauthorizedAccessException) throw; throw new ContentException("The ISO file could not be read: " + e.Message); }
        catch { Dispose(); throw; }
    }
    /// <summary>Image files in a Windows ISO.</summary>
    public static string[] Images(string iso)
    {
        using var f = File.OpenRead(iso);
        if (!DiscUtils.Udf.UdfReader.Detect(f)) throw new ContentException("This ISO file has no UDF file system, so it is not a Windows installation disc.");
        using var disc = new DiscUtils.Udf.UdfReader(f);
        return new[] { "sources/install.wim", "sources/install.esd", "sources/boot.wim" }.Where(n => disc.FileExists(n.Replace('/', '\\'))).ToArray();
    }
    public void Dispose() { _disc?.Dispose(); _file.Dispose(); }
}
