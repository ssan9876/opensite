using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;

namespace OpenSite.Server;

public enum FieldType { Text, Number, Bool, Date, Version }
public sealed record InventoryField(string Id, string Label, FieldType Type, string? Sql = null);
public sealed record InventoryClass(string Id, string Label, string Source, InventoryField[] Fields);

/// <summary>What agents may report and what collection queries may ask. Anything not listed here is dropped on arrival.</summary>
public static class Inventory
{
    const int MaxRows = 5000, MaxText = 500;
    static InventoryField T(string id, string label) => new(id, label, FieldType.Text);
    static InventoryField N(string id, string label) => new(id, label, FieldType.Number);
    static InventoryField B(string id, string label) => new(id, label, FieldType.Bool);
    static InventoryField D(string id, string label) => new(id, label, FieldType.Date);
    static InventoryField V(string id, string label) => new(id, label, FieldType.Version);

    public static readonly InventoryClass[] Catalog =
    [
        new("device", "Device", "site",
        [
            new("name", "Name", FieldType.Text, "d.name"), new("domain", "Domain", FieldType.Text, "d.domain"), new("architecture", "Architecture", FieldType.Text, "d.architecture"),
            new("userName", "Signed-in user", FieldType.Text, "d.user_name"), new("agentVersion", "Agent version", FieldType.Version, "nullif(d.agent_version, '')"),
            new("hasAgent", "Has agent", FieldType.Bool, "(d.key_hash is not null)"), new("lastSeen", "Last contact", FieldType.Date, "d.last_seen"),
            new("lastInventory", "Last inventory", FieldType.Date, "d.last_inventory"), new("enrolledAt", "Enrolled", FieldType.Date, "d.enrolled_at"),
        ]),
        new("system", "Computer system", "agent", [T("manufacturer", "Manufacturer"), T("model", "Model"), T("version", "Model version"), T("serialNumber", "Serial number"), T("sku", "SKU"), T("family", "Family"), T("chassis", "Chassis"), N("memoryGB", "Memory (GB)"), T("biosVendor", "BIOS vendor"), T("biosVersion", "BIOS version"), D("biosDate", "BIOS date")]),
        new("os", "Operating system", "agent", [T("name", "Name"), T("edition", "Edition"), T("release", "Release"), V("version", "Version"), N("build", "Build"), T("installationType", "Installation type"), D("installedAt", "Installed"), D("lastBoot", "Last start"), T("language", "Language"), T("timeZone", "Time zone")]),
        new("security", "Security", "agent", [T("firmware", "Firmware"), B("secureBoot", "Secure Boot on"), B("tpmPresent", "TPM present"), V("tpmVersion", "TPM version")]),
        new("processor", "Processor", "agent", [T("name", "Name"), T("manufacturer", "Manufacturer"), N("logicalProcessors", "Logical processors"), N("speedMHz", "Speed (MHz)")]),
        new("memory", "Memory module", "agent", [T("slot", "Slot"), N("sizeGB", "Size (GB)"), N("speedMTs", "Speed (MT/s)"), T("manufacturer", "Manufacturer"), T("partNumber", "Part number")]),
        new("disk", "Disk", "agent", [N("number", "Number"), T("model", "Model"), T("serialNumber", "Serial number"), T("bus", "Bus"), N("sizeGB", "Size (GB)")]),
        new("volume", "Volume", "agent", [T("letter", "Drive"), T("label", "Label"), T("fileSystem", "File system"), N("sizeGB", "Size (GB)"), N("freeGB", "Free (GB)"), N("freePercent", "Free (%)")]),
        new("network", "Network adapter", "agent", [T("name", "Name"), T("description", "Description"), T("mac", "MAC address"), T("addresses", "IP addresses"), T("gateway", "Gateway"), T("dnsServers", "DNS servers"), B("dhcp", "DHCP"), T("status", "Status"), N("speedMbps", "Speed (Mbps)")]),
        new("software", "Installed software", "agent", [T("name", "Name"), T("publisher", "Publisher"), V("version", "Version"), D("installedAt", "Installed"), T("architecture", "Architecture"), T("scope", "Installed for"), T("productCode", "Product code")]),
        new("service", "Windows service", "agent", [T("name", "Name"), T("displayName", "Display name"), T("status", "Status"), T("startType", "Start type")]),
        new("directory", "Active Directory computer", "directory", [T("ou", "Organizational unit"), T("description", "Description"), T("operatingSystem", "Operating system"), B("enabled", "Enabled"), D("lastLogon", "Last logon (approximate)")]),
        new("directoryGroup", "Active Directory group", "directory", [T("name", "Name")]),
    ];

    /// <summary>What queries of user collections can look at.</summary>
    public static readonly InventoryClass[] UserCatalog =
    [
        new("user", "User", "users",
        [
            new("userName", "User name", FieldType.Text, "u.user_name"), new("displayName", "Display name", FieldType.Text, "u.display_name"), new("mail", "E-mail", FieldType.Text, "u.mail"), new("department", "Department", FieldType.Text, "u.department"),
            new("title", "Title", FieldType.Text, "u.title"), new("ou", "Organizational unit", FieldType.Text, "u.ou"), new("domain", "Domain", FieldType.Text, "(select x.dns_name from directory x where x.id = u.directory_id)"), new("enabled", "Enabled", FieldType.Bool, "u.enabled"),
        ]),
        new("userGroup", "Active Directory group", "users", [new("name", "Name", FieldType.Text, "g")]),
    ];

    public static InventoryClass? Find(string id) => Catalog.FirstOrDefault(c => c.Id == id);

    /// <summary>Keeps only known fields with values of the right type, so later queries can convert them without errors.</summary>
    public static List<string> Clean(InventoryClass c, JsonArray rows)
    {
        var list = new List<string>();
        foreach (var row in rows.OfType<JsonObject>().Take(MaxRows))
        {
            var clean = new JsonObject();
            foreach (var f in c.Fields)
                if (row[f.Id] is JsonValue v && Convert(f.Type, v) is { } good) clean[f.Id] = good;
            if (clean.Count > 0) list.Add(clean.ToJsonString());
        }
        return list;
    }

    static JsonNode? Convert(FieldType t, JsonValue v)
    {
        switch (t)
        {
            case FieldType.Number:
                return v.TryGetValue<double>(out var n) && double.IsFinite(n) && Math.Abs(n) < 1e15 ? JsonValue.Create(Math.Round((decimal)n, 3)) : null;
            case FieldType.Bool: return v.TryGetValue<bool>(out var b) ? JsonValue.Create(b) : null;
            case FieldType.Date:
                return v.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) && d.Year is > 1900 and < 3000
                    ? JsonValue.Create(d.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)) : null;
            default:
                return v.TryGetValue<string>(out var x) && Text(x) is { Length: > 0 } y ? JsonValue.Create(y) : null;
        }
    }

    /// <summary>Trims, shortens and removes control characters. PostgreSQL cannot store a NUL or half a surrogate pair.</summary>
    public static string Text(string? s, int max = MaxText)
    {
        if (s is null) return "";
        var b = new System.Text.StringBuilder(Math.Min(s.Length, max));
        foreach (var r in s.EnumerateRunes()) { if (b.Length + r.Utf16SequenceLength > max) break; if (!System.Text.Rune.IsControl(r)) b.Append(r.ToString()); }
        return b.ToString().Trim();
    }

    public static async Task Replace(NpgsqlConnection db, NpgsqlTransaction tx, int device, string cls, List<string> rows)
    {
        await db.ExecuteAsync("delete from device_inventory where device_id = @device and class = @cls", new { device, cls }, tx);
        if (rows.Count > 0) await db.ExecuteAsync("insert into device_inventory select @device, @cls, r::jsonb from unnest(@rows) r", new { device, cls, rows = rows.ToArray() }, tx);
    }
}

/// <summary>One test on a field. All tests of a criterion must hold on the same inventory row.</summary>
public sealed record FieldTest(string? Field, string? Op, string? Value);
public sealed record Criterion(string? Class, bool Not, FieldTest[]? Tests);
public sealed record DeviceQuery(string? Match, Criterion[]? Criteria)
{
    static readonly Dictionary<FieldType, string[]> Ops = new()
    {
        [FieldType.Text] = ["equals", "notEquals", "contains", "notContains", "startsWith", "endsWith"],
        [FieldType.Number] = ["equals", "notEquals", "less", "atMost", "greater", "atLeast"],
        [FieldType.Version] = ["equals", "notEquals", "less", "atMost", "greater", "atLeast", "startsWith"],
        [FieldType.Date] = ["before", "after", "withinDays", "olderThanDays"],
        [FieldType.Bool] = ["isTrue", "isFalse"],
    };

    /// <summary>Turns the query into SQL. Every value becomes a parameter; class and field names come from the catalog only.</summary>
    public string ToSql(DynamicParameters p, string prefix, bool users = false)
    {
        if (Criteria is not { Length: > 0 and <= 20 }) throw new QueryException("Add between 1 and 20 conditions.");
        if (Match is not ("all" or "any")) throw new QueryException("Choose whether all or any conditions must match.");
        var n = 0;
        string Param(object value) { var name = $"{prefix}{n++}"; p.Add(name, value); return "@" + name; }
        var parts = Criteria.Select(c =>
        {
            var cls = (users ? Inventory.UserCatalog.FirstOrDefault(x => x.Id == c.Class) : Inventory.Find(c.Class ?? "")) ?? throw new QueryException("A condition uses an unknown inventory class.");
            if (c.Tests is not { Length: > 0 and <= 10 }) throw new QueryException($"Add between 1 and 10 tests for \"{cls.Label}\".");
            var tests = string.Join(" and ", c.Tests.Select(t =>
            {
                var f = cls.Fields.FirstOrDefault(x => x.Id == t.Field) ?? throw new QueryException($"\"{cls.Label}\" has no such field.");
                return Test(f, t, Param);
            }));
            if (cls.Id == "userGroup") return $"{(c.Not ? "not " : "")}exists (select 1 from unnest(u.groups) g where {tests})";
            if (cls.Id is "device" or "user") return c.Not ? $"not coalesce({tests}, false)" : $"coalesce({tests}, false)";
            var exists = $"exists (select 1 from device_inventory i where i.device_id = d.id and i.class = '{cls.Id}' and {tests})";
            // "Does not have" must not match devices that simply have not reported yet
            return !c.Not ? exists : cls.Source == "agent" ? $"(d.last_inventory is not null and not {exists})" : $"(d.ad_guid is not null and not {exists})";
        });
        return (users ? "select u.id from directory_user u where " : "select d.id from device d where ") + string.Join(Match == "all" ? " and " : " or ", parts);
    }

    static string Test(InventoryField f, FieldTest t, Func<object, string> param)
    {
        if (!Ops[f.Type].Contains(t.Op)) throw new QueryException($"\"{f.Label}\" cannot be compared that way.");
        var raw = f.Sql ?? $"(i.data->>'{f.Id}')";
        var v = t.Value?.Trim() ?? "";
        if (f.Type != FieldType.Bool && v.Length is 0 or > 500) throw new QueryException($"Enter a value for \"{f.Label}\".");
        var symbol = t.Op switch { "equals" => "=", "notEquals" => "is distinct from", "less" or "before" => "<", "atMost" => "<=", "greater" or "after" => ">", _ => ">=" };
        string TextValue() => param(v.ToLowerInvariant());
        switch (f.Type)
        {
            case FieldType.Text or FieldType.Version when t.Op == "startsWith": return $"starts_with(lower({raw}), {TextValue()})";
            case FieldType.Text:
                return t.Op switch
                {
                    "contains" => $"position({TextValue()} in lower({raw})) > 0",
                    "notContains" => $"coalesce(position({TextValue()} in lower({raw})), 0) = 0",
                    "endsWith" => $"right(lower({raw}), {v.Length}) = {TextValue()}",
                    _ => $"lower({raw}) {symbol} {TextValue()}"
                };
            case FieldType.Version: return $"version_key({raw}) {symbol} version_key({param(v)})";
            case FieldType.Number:
                return decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? $"({raw})::numeric {symbol} {param(n)}" : throw new QueryException($"\"{f.Label}\" needs a number.");
            case FieldType.Bool: return $"({raw})::boolean = {(t.Op == "isTrue" ? "true" : "false")}";
            default:
                if (t.Op is "withinDays" or "olderThanDays")
                    return int.TryParse(v, out var days) && days is >= 0 and <= 36500 ? $"({raw})::timestamptz {(t.Op == "withinDays" ? ">=" : "<")} now() - make_interval(days => {param(days)})" : throw new QueryException($"\"{f.Label}\" needs a number of days.");
                return DateTime.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
                    ? $"({raw})::timestamptz {(t.Op == "before" ? "<" : ">=")} {param(t.Op == "before" ? date : date.AddDays(1))}" : throw new QueryException($"\"{f.Label}\" needs a date.");
        }
    }

    public static DeviceQuery Parse(string json) => JsonSerializer.Deserialize<DeviceQuery>(json, JsonSerializerOptions.Web)!;
}
public sealed class QueryException(string message) : Exception(message);
