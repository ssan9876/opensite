using System.Text;

namespace OpenSite.Protocol;

/// <summary>What a driver's .inf file says about itself. Reads only what is needed to choose a driver; Windows does the rest.</summary>
public sealed record InfFile(string Class, string ClassGuid, string Provider, string Version, string Date, string[] Architectures, string[] HardwareIds)
{
    public const int MaxBytes = 8 << 20;

    /// <summary>Null if this is not a driver, for example an .inf that belongs to something else.</summary>
    public static InfFile? Parse(byte[] data)
    {
        if (data.Length > MaxBytes) return null;
        var text = data is [0xFF, 0xFE, ..] ? Encoding.Unicode.GetString(data, 2, data.Length - 2) : data is [0xFE, 0xFF, ..] ? Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2)
            : data is [0xEF, 0xBB, 0xBF, ..] ? Encoding.UTF8.GetString(data, 3, data.Length - 3) : data.Length > 3 && data[1] == 0 && data[3] == 0 ? Encoding.Unicode.GetString(data) : Encoding.Latin1.GetString(data);
        var sections = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        List<string>? now = null;
        var joined = "";
        foreach (var raw in text.Split('\n'))
        {
            var line = joined + Uncomment(raw).Trim();
            joined = "";
            if (line.EndsWith('\\') && !line.StartsWith('[')) { joined = line[..^1]; continue; }
            if (line.Length == 0) continue;
            if (line[0] == '[')
            {
                var name = line.IndexOf(']') is > 0 and var end ? line[1..end].Trim() : line[1..];
                if (!sections.TryGetValue(name, out now)) sections[name] = now = [];
            }
            else now?.Add(line);
        }
        if (!sections.TryGetValue("Version", out var version)) return null;
        var strings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in sections.GetValueOrDefault("Strings") ?? []) if (Pair(l) is ({ } k, { } v)) strings[k] = Unquote(v);
        string Say(string value)
        {
            value = Unquote(value);
            return value.Length > 2 && value[0] == '%' && value[^1] == '%' ? strings.GetValueOrDefault(value[1..^1], value) : value;
        }
        string Of(string key) => version.Select(Pair).FirstOrDefault(p => key.Equals(p.Key, StringComparison.OrdinalIgnoreCase)) is { Value: { } v } ? Say(v) : "";
        if (!Of("Signature").Contains("Windows", StringComparison.OrdinalIgnoreCase) && !Of("Signature").Contains("CHICAGO", StringComparison.OrdinalIgnoreCase)) return null;
        var ver = Of("DriverVer").Split(',', StringSplitOptions.TrimEntries);

        var (archs, ids) = (new SortedSet<string>(), new SortedSet<string>(StringComparer.Ordinal));
        foreach (var maker in sections.GetValueOrDefault("Manufacturer") ?? [])
        {
            // %Maker% = Models, NTamd64.10.0, NTarm64: one list of devices for each kind of Windows
            var parts = Split(Pair(maker) is { Value: { } right } ? right : maker);
            foreach (var target in parts.Length > 1 ? parts.Skip(1) : [""])
            {
                var arch = target.Split('.')[0].ToUpperInvariant() switch { "NTAMD64" => "x64", "NTARM64" => "arm64", "" or "NT" or "NTX86" => "x86", _ => null };
                if (arch is null || !sections.TryGetValue(target.Length == 0 ? parts[0] : $"{parts[0]}.{target}", out var models)) continue;
                foreach (var m in models)
                    foreach (var id in Split(Pair(m).Value ?? "").Skip(1).Select(x => Say(x).ToUpperInvariant()).Where(x => x.Length is > 0 and <= 200))
                        { ids.Add(id); archs.Add(arch); }
            }
        }
        return ids.Count == 0 ? null : new(Of("Class"), Of("ClassGuid").Trim('{', '}').ToUpperInvariant(), Of("Provider"), ver.ElementAtOrDefault(1) ?? "", ver[0], [.. archs], [.. ids.Take(20000)]);
    }

    static string Uncomment(string line)
    {
        var quoted = false;
        for (var i = 0; i < line.Length; i++) if (line[i] == '"') quoted = !quoted; else if (line[i] == ';' && !quoted) return line[..i];
        return line;
    }
    static string Unquote(string s) { s = s.Trim(); return s.Length > 1 && s[0] == '"' && s[^1] == '"' ? s[1..^1].Replace("\"\"", "\"") : s; }
    static (string Key, string Value) Pair(string line)
    {
        var quoted = false;
        for (var i = 0; i < line.Length; i++) if (line[i] == '"') quoted = !quoted; else if (line[i] == '=' && !quoted) return (Unquote(line[..i]), line[(i + 1)..].Trim());
        return default;
    }
    static string[] Split(string s)
    {
        var (list, start, quoted) = (new List<string>(), 0, false);
        for (var i = 0; i < s.Length; i++) if (s[i] == '"') quoted = !quoted; else if (s[i] == ',' && !quoted) { list.Add(s[start..i].Trim()); start = i + 1; }
        list.Add(s[start..].Trim());
        return [.. list];
    }
}
