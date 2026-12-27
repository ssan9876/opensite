using Microsoft.Win32;

namespace OpenSite.Agent;

/// <summary>The devices of this computer, as Windows lists them in the registry.</summary>
static class Devices
{
    static IEnumerable<(string[] Ids, string[] Compatible, bool Works)> All(string? bus = null)
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum");
        foreach (var b in root?.GetSubKeyNames() ?? [])
        {
            if (bus is not null && !b.Equals(bus, StringComparison.OrdinalIgnoreCase)) continue;
            using var kinds = root!.OpenSubKey(b);
            foreach (var kind in kinds?.GetSubKeyNames() ?? [])
            {
                using var k = kinds!.OpenSubKey(kind);
                foreach (var one in k?.GetSubKeyNames() ?? [])
                {
                    using var d = k!.OpenSubKey(one);
                    if (d is not null) yield return (d.GetValue("HardwareID") as string[] ?? [], d.GetValue("CompatibleIDs") as string[] ?? [], d.GetValue("Service") is not null);
                }
            }
        }
    }

    public static string[] HardwareIds() => All().SelectMany(d => d.Ids).Where(i => i.Length is > 0 and <= 200).Select(i => i.ToUpperInvariant()).Distinct().Take(5000).ToArray();

    /// <param name="classes">Such as CC_02 for network controllers and CC_01 for storage controllers.</param>
    public static IEnumerable<string> WithoutDriver(params string[] classes) => All("PCI").Where(d => !d.Works && d.Ids.Concat(d.Compatible).Any(i => classes.Any(c => i.Contains(c, StringComparison.OrdinalIgnoreCase))))
        .SelectMany(d => d.Ids.Concat(d.Compatible)).Where(i => i.Contains("&DEV_", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase);
}
