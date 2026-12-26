using System.Buffers.Binary;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using OpenSite.Protocol;

namespace OpenSite.Agent;

/// <summary>Reads hardware and software facts straight from firmware, registry and Win32, without WMI, so it also works in WinPE.</summary>
static class InventoryCollector
{
    public static InventoryReport Collect(Action<string> log)
    {
        var classes = new Dictionary<string, JsonArray>();
        // One failing area must not lose the others. A failed class is left out, so the site keeps the previous data.
        void Add(string name, Func<IEnumerable<JsonObject>> read)
        {
            try { classes[name] = new JsonArray(read().ToArray<JsonNode?>()); } catch (Exception e) { log($"Inventory of {name} failed: {e.Message}"); }
        }
        var bios = Smbios.Read();
        Add("system", () => [bios.System]);
        Add("memory", () => bios.Memory);
        Add("os", Os);
        Add("security", Security);
        Add("processor", Processor);
        Add("disk", Disks);
        Add("volume", Volumes);
        Add("network", Network);
        Add("software", Software);
        Add("service", Services);
        return new(classes);
    }

    static IEnumerable<JsonObject> Os()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")!;
        string S(string n) => k.GetValue(n)?.ToString() ?? "";
        var build = Environment.OSVersion.Version.Build;
        yield return new()
        {
            // The registry still says "Windows 10" on Windows 11
            ["name"] = build >= 22000 ? S("ProductName").Replace("Windows 10", "Windows 11") : S("ProductName"),
            ["edition"] = S("EditionID"), ["release"] = S("DisplayVersion"), ["version"] = $"10.0.{build}.{S("UBR")}".TrimEnd('.'), ["build"] = build, ["installationType"] = S("InstallationType"),
            ["installedAt"] = k.GetValue("InstallDate") is int i ? DateTimeOffset.FromUnixTimeSeconds((uint)i).ToString("O") : null,
            ["lastBoot"] = DateTimeOffset.UtcNow.AddMilliseconds(-Environment.TickCount64).ToString("O"),
            ["language"] = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Nls\Language", "InstallLanguage", null)?.ToString() is { } l && int.TryParse(l, NumberStyles.HexNumber, null, out var id) ? LanguageName(id) : null,
            ["timeZone"] = TimeZoneInfo.Local.Id
        };
    }

    // The agent runs without culture data, so the name comes from Windows
    static string LanguageName(int id) => Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\MIME\Database\Rfc1766", id.ToString("X4"), null)?.ToString()?.Split(';')[0] ?? $"0x{id:X4}";

    static IEnumerable<JsonObject> Security()
    {
        Native.GetFirmwareType(out var firmware);
        var tpm = Native.Tbsi_GetDeviceInfo(16, out var t) == 0 && t.Version != 0;
        yield return new()
        {
            ["firmware"] = firmware switch { 1 => "BIOS", 2 => "UEFI", _ => "Unknown" },
            ["secureBoot"] = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled", 0) is 1,
            ["tpmPresent"] = tpm, ["tpmVersion"] = tpm ? t.Version == 2 ? "2.0" : "1.2" : null
        };
    }

    static IEnumerable<JsonObject> Processor()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        yield return new() { ["name"] = (k?.GetValue("ProcessorNameString") as string)?.Trim(), ["manufacturer"] = k?.GetValue("VendorIdentifier") as string, ["logicalProcessors"] = Environment.ProcessorCount, ["speedMHz"] = k?.GetValue("~MHz") as int? };
    }

    static double Gb(double bytes) => Math.Round(bytes / (1L << 30), 1);

    static IEnumerable<JsonObject> Volumes() =>
        from d in DriveInfo.GetDrives() where d.DriveType == DriveType.Fixed && d.IsReady
        select new JsonObject { ["letter"] = d.Name.TrimEnd('\\'), ["label"] = d.VolumeLabel, ["fileSystem"] = d.DriveFormat, ["sizeGB"] = Gb(d.TotalSize), ["freeGB"] = Gb(d.TotalFreeSpace), ["freePercent"] = d.TotalSize == 0 ? null : Math.Round(100.0 * d.TotalFreeSpace / d.TotalSize, 1) };

    internal static IEnumerable<JsonObject> Disks()
    {
        const uint queryProperty = 0x002D1400, geometry = 0x000700A0;
        for (var n = 0; n < 64; n++)
        {
            // No access rights are requested: these two calls only read descriptions
            using var h = Native.CreateFile($@"\\.\PhysicalDrive{n}", 0, 3, 0, 3, 0, 0);
            if (h.IsInvalid) continue;
            var b = new byte[4096];
            if (!Native.DeviceIoControl(h, queryProperty, new byte[12], 12, b, b.Length, out var got, 0) || got < 36) continue;
            string Text(int at) { var o = BitConverter.ToInt32(b, at); return o <= 0 || o >= got ? "" : Encoding.ASCII.GetString(b, o, Math.Max(0, Array.IndexOf(b, (byte)0, o) - o)).Trim(); }
            var g = new byte[256];
            var sized = Native.DeviceIoControl(h, geometry, null, 0, g, g.Length, out _, 0);
            yield return new()
            {
                ["number"] = n, ["model"] = $"{Text(12)} {Text(16)}".Trim(), ["serialNumber"] = Text(24), ["sizeGB"] = sized ? Gb(BitConverter.ToInt64(g, 24)) : null,
                ["bus"] = BitConverter.ToInt32(b, 28) switch { 1 => "SCSI", 3 => "ATA", 7 => "USB", 8 => "RAID", 9 => "iSCSI", 10 => "SAS", 11 => "SATA", 12 => "SD", 13 => "MMC", 14 => "Virtual", 15 => "File-backed virtual", 16 => "Storage Spaces", 17 => "NVMe", 19 => "UFS", _ => "Other" }
            };
        }
    }

    static IEnumerable<NetworkInterface> Adapters() => NetworkInterface.GetAllNetworkInterfaces().Where(n => n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) && n.GetPhysicalAddress().GetAddressBytes().Length == 6
        && !(n.Name.Length > 5 && n.Name[^5] == '-' && n.Name[^4..].All(char.IsAsciiDigit))); // leaves out the filter layers Windows lists as adapters, such as "Wi-Fi-QoS Packet Scheduler-0000"

    static IEnumerable<JsonObject> Network()
    {
        foreach (var n in Adapters())
        {
            var p = n.GetIPProperties();
            bool? dhcp = null;
            try { dhcp = p.GetIPv4Properties().IsDhcpEnabled; } catch (NetworkInformationException) { }
            yield return new()
            {
                ["name"] = n.Name, ["description"] = n.Description, ["mac"] = string.Join(":", n.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2"))),
                ["addresses"] = string.Join(", ", p.UnicastAddresses.Select(a => a.Address)), ["gateway"] = string.Join(", ", p.GatewayAddresses.Select(a => a.Address)), ["dnsServers"] = string.Join(", ", p.DnsAddresses),
                ["dhcp"] = dhcp, ["status"] = n.OperationalStatus.ToString(), ["speedMbps"] = n.OperationalStatus == OperationalStatus.Up && n.Speed > 0 ? n.Speed / 1000000 : null
            };
        }
    }

    public static string[] Macs() => Adapters().Select(n => string.Join(":", n.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2")))).Distinct().Take(16).ToArray();

    public static string[] Addresses() => Adapters().Where(n => n.OperationalStatus == OperationalStatus.Up).SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
        .Where(a => a.AddressFamily == AddressFamily.InterNetwork || a is { AddressFamily: AddressFamily.InterNetworkV6, IsIPv6LinkLocal: false }).OrderBy(a => a.AddressFamily).Select(a => a.ToString()).Distinct().Take(16).ToArray();

    static IEnumerable<JsonObject> Software()
    {
        const string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        var native = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        var list = new List<JsonObject>();
        void Read(RegistryKey root, string sub, string arch, string scope)
        {
            using var all = root.OpenSubKey(sub);
            foreach (var name in all?.GetSubKeyNames() ?? [])
            {
                using var k = all!.OpenSubKey(name);
                if (k?.GetValue("DisplayName") is not string title || title.Trim().Length == 0 || k.GetValue("SystemComponent") is 1 || k.GetValue("ParentKeyName") is not null) continue;
                list.Add(new()
                {
                    ["name"] = title.Trim(), ["publisher"] = k.GetValue("Publisher") as string, ["version"] = k.GetValue("DisplayVersion")?.ToString(), ["architecture"] = arch, ["scope"] = scope, ["productCode"] = name,
                    ["installedAt"] = DateTime.TryParseExact(k.GetValue("InstallDate")?.ToString(), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.ToString("yyyy-MM-dd") : null
                });
            }
        }
        using (var m = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)) Read(m, path, native, "Computer");
        using (var m = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32)) Read(m, path, "x86", "Computer");
        // Programs installed for one user are visible while that user's profile is loaded
        foreach (var sid in Registry.Users.GetSubKeyNames().Where(s => s.StartsWith("S-1-5-21-") && !s.EndsWith("_Classes")))
            try { Read(Registry.Users, $@"{sid}\{path}", native, "User"); } catch (System.Security.SecurityException) { }
        return list;
    }

    static IEnumerable<JsonObject> Services()
    {
        var list = new List<JsonObject>();
        foreach (var s in ServiceController.GetServices())
            using (s)
                try { list.Add(new() { ["name"] = s.ServiceName, ["displayName"] = s.DisplayName, ["status"] = s.Status.ToString(), ["startType"] = s.StartType.ToString() }); } catch (InvalidOperationException) { }
        return list;
    }

    public static SystemIdentity Identity()
    {
        var b = Smbios.Read();
        return new(Environment.MachineName, Domain(), b.HardwareId, (string?)b.System["serialNumber"], RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant());
    }

    /// <summary>The DNS name of the joined domain, or null in a workgroup.</summary>
    public static string? Domain()
    {
        if (Native.NetGetJoinInformation(null, out var name, out var status) != 0) return null;
        Native.NetApiBufferFree(name);
        return status == 3 ? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters", "Domain", null) as string : null;
    }

    /// <summary>The Active Directory site this computer is in. Boundary groups can refer to it.</summary>
    public static string? AdSite()
    {
        if (Domain() is null || Native.DsGetSiteName(null, out var p) != 0) return null;
        try { return System.Runtime.InteropServices.Marshal.PtrToStringUni(p); } finally { Native.NetApiBufferFree(p); }
    }

    public static string? SignedInUser()
    {
        var session = Native.WTSGetActiveConsoleSessionId();
        string Query(int kind)
        {
            if (session == uint.MaxValue || !Native.WTSQuerySessionInformation(0, session, kind, out var p, out _)) return "";
            try { return Marshal.PtrToStringUni(p) ?? ""; } finally { Native.WTSFreeMemory(p); }
        }
        var user = Query(5);
        return user.Length == 0 ? null : $"{Query(7)}\\{user}";
    }
}

sealed class Smbios
{
    public JsonObject System { get; } = [];
    public List<JsonObject> Memory { get; } = [];
    public string? HardwareId { get; private set; }

    static readonly string[] Placeholders = ["to be filled by o.e.m.", "default string", "system serial number", "system manufacturer", "system product name", "system version", "not specified", "none", "n/a", "o.e.m.", "0", "unknown", "not available"];

    public static Smbios Read()
    {
        var r = new Smbios();
        const uint rsmb = 0x52534D42;
        var size = Native.GetSystemFirmwareTable(rsmb, 0, null, 0);
        if (size < 8) return r;
        var b = new byte[size];
        if (Native.GetSystemFirmwareTable(rsmb, 0, b, size) < 8) return r;
        double memory = 0;
        for (var at = 8; at + 4 <= b.Length && b[at + 1] >= 4 && at + b[at + 1] <= b.Length;)
        {
            var type = b[at];
            var s = b.AsSpan(at, b[at + 1]).ToArray();
            var end = at + s.Length;
            var strings = new List<string>();
            while (end < b.Length && b[end] != 0)
            {
                var stop = Array.IndexOf(b, (byte)0, end);
                if (stop < 0) stop = b.Length;
                strings.Add(Encoding.Latin1.GetString(b, end, stop - end).Trim());
                end = stop + 1;
            }
            at = end + (strings.Count == 0 ? 2 : 1);
            string? Text(int offset) => offset < s.Length && s[offset] is > 0 and var i && i <= strings.Count && strings[i - 1] is { Length: > 0 } t && !Placeholders.Contains(t.ToLowerInvariant()) ? t : null;
            ushort Word(int offset) => offset + 2 <= s.Length ? BinaryPrimitives.ReadUInt16LittleEndian(s.AsSpan(offset)) : (ushort)0;
            switch (type)
            {
                case 0:
                    r.System["biosVendor"] = Text(4); r.System["biosVersion"] = Text(5);
                    if (DateTime.TryParseExact(Text(8), "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) r.System["biosDate"] = d.ToString("yyyy-MM-dd");
                    break;
                case 1 when s.Length >= 24:
                    r.System["manufacturer"] = Text(4); r.System["model"] = Text(5); r.System["version"] = Text(6); r.System["serialNumber"] = Text(7); r.System["sku"] = Text(0x19); r.System["family"] = Text(0x1A);
                    var id = s.AsSpan(8, 16);
                    // Blank and well-known filler IDs are shared by many computers, so they identify nothing
                    if (id.ContainsAnyExcept((byte)0) && id.ContainsAnyExcept((byte)0xFF) && new Guid(id) != new Guid("03000200-0400-0500-0006-000700080009")) r.HardwareId = new Guid(id).ToString().ToUpperInvariant();
                    break;
                case 3 when s.Length > 5 && r.System["chassis"] is null:
                    r.System["chassis"] = (s[5] & 0x7F) switch { 3 or 4 or 5 or 6 or 7 or 15 or 16 or 35 or 36 => "Desktop", 13 => "All-in-one", 8 or 9 or 10 or 14 => "Laptop", 11 or 30 => "Tablet", 31 or 32 => "Convertible", 17 or 23 or 28 or 29 => "Server", 1 => "Virtual or other", _ => "Other" };
                    break;
                case 17:
                    var raw = Word(0x0C);
                    if (raw is 0 or 0xFFFF) break;
                    double gb = raw == 0x7FFF && s.Length >= 0x20 ? BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(0x1C)) / 1024.0 : (raw & 0x8000) != 0 ? (raw & 0x7FFF) / 1048576.0 : raw / 1024.0;
                    memory += gb;
                    r.Memory.Add(new() { ["slot"] = Text(0x10), ["sizeGB"] = Math.Round(gb, 2), ["speedMTs"] = Word(0x15) is > 0 and < 0xFFFF and var v ? v : null, ["manufacturer"] = Text(0x17), ["partNumber"] = Text(0x1A) });
                    break;
            }
            if (type == 127) break;
        }
        r.System["memoryGB"] = Math.Round(memory > 0 ? memory : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (double)(1L << 30), 1);
        return r;
    }
}
