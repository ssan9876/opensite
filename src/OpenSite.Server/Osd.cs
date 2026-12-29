using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using OpenSite.Boot;
using OpenSite.Protocol;
using OpenSite.Server.Api;

namespace OpenSite.Server;

/// <summary>Checks a task sequence before it is saved, so that mistakes show up in the console and not on a computer with an empty disk.</summary>
public static partial class SequenceRules
{
    [GeneratedRegex("^[A-Za-z0-9-]{1,40}$")] private static partial Regex Id();
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$")] private static partial Regex VariableName();
    [GeneratedRegex(@"^[A-Za-z0-9.\-]{1,253}$")] private static partial Regex Domain();
    [GeneratedRegex(@"^([A-Za-z0-9\-]|%[A-Za-z0-9_]+%){1,60}$")] private static partial Regex ComputerName();
    [GeneratedRegex("^([A-Z0-9]{5}-){4}[A-Z0-9]{5}$")] private static partial Regex ProductKey();
    [GeneratedRegex("^[a-z]{2,3}(-[A-Za-z0-9]{2,8}){1,2}$")] private static partial Regex Language();

    [GeneratedRegex(@"^([A-Za-z]:|%[A-Za-z0-9_]+%)\\[^<>:""/|?*]{1,200}$")] private static partial Regex FolderPath();

    static readonly Dictionary<string, string[]> Known = new()
    {
        [StepTypes.Group] = [], [StepTypes.Command] = ["command", "timeoutMinutes", "successCodes"], [StepTypes.PowerShell] = ["script", "timeoutMinutes"], [StepTypes.Variable] = ["variable", "value"], [StepTypes.Restart] = ["target"],
        [StepTypes.Partition] = ["disk"], [StepTypes.Image] = ["image", "index"], [StepTypes.Settings] = ["computerName", "owner", "organization", "timeZone", "language", "keyboard"], [StepTypes.Agent] = [],
        [StepTypes.App] = ["apps"], [StepTypes.Program] = ["program"], [StepTypes.Domain] = ["domain", "ou", "user"], [StepTypes.BitLocker] = ["method", "everything", "directory"], [StepTypes.Updates] = ["kinds"], [StepTypes.Network] = ["mode", "address", "prefix", "gateway", "dns", "suffix"],
        [StepTypes.Drivers] = ["package"], [StepTypes.AutoDrivers] = [], [StepTypes.Prepare] = [], [StepTypes.Capture] = ["name", "force"], [StepTypes.Content] = ["package", "folder", "variable"]
    };
    /// <summary>Set by the engine itself.</summary>
    public static readonly string[] ReadOnlyVariables = ["OSDrive", "EfiDrive", "ImageArchitecture", "InWinPE", "RunId", "LastStepSucceeded"];
    public static string? VariableProblem(string? name) => name is null || !VariableName().IsMatch(name) ? "A variable name has letters, digits and underscores, and does not start with a digit."
        : ReadOnlyVariables.Contains(name, StringComparer.OrdinalIgnoreCase) || name.StartsWith("Setup_", StringComparison.OrdinalIgnoreCase) ? $"{name} is set by the task sequence itself." : null;

    /// <summary>What a sequence does: whether it erases the disk, starts in the installed Windows, and sends an image to the site.</summary>
    public sealed record Shape(bool Erases, bool InWindows, bool Captures);

    public static InputException Bad(string message) => new(message);
    public static int[] Numbers(string s) => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => int.TryParse(x, out var n) ? n : throw Bad("A list of numbers is not valid.")).ToArray();

    /// <param name="secrets">Which encrypted settings exist after saving, as "step/setting".</param>
    public static Shape Check(OsdStep[] steps, HashSet<string> secrets)
    {
        var all = new List<OsdStep>();
        void Walk(OsdStep[] list, int depth)
        {
            if (depth > 10) throw Bad("Groups can be nested up to 10 deep.");
            foreach (var s in list)
            {
                if (s is null || s.Id is null || !Id().IsMatch(s.Id)) throw Bad("A step has no valid ID.");
                all.Add(s);
                if (all.Count > 500) throw Bad("A task sequence can have up to 500 steps.");
                if (string.IsNullOrWhiteSpace(s.Name) || s.Name.Length > 200) throw Bad("Each step needs a name of up to 200 characters.");
                if (s.Type is null || !Known.TryGetValue(s.Type, out var settings)) throw Bad($"{s.Name}: this step type does not exist.");
                if (s.Children is { Length: > 0 } && s.Type != StepTypes.Group) throw Bad($"{s.Name}: only groups can contain steps.");
                foreach (var (k, v) in s.Settings ?? [])
                {
                    if (StepTypes.Secrets.Contains((s.Type, k))) throw Bad($"{s.Name}: passwords must be sent separately.");
                    if (!settings.Contains(k)) throw Bad($"{s.Name}: \"{k}\" is not a setting of this step.");
                    if (v is null || v.Length > (k == "script" ? 100_000 : 4000) || k != "script" && v.AsSpan().IndexOfAny('\0', '\r', '\n') >= 0) throw Bad($"{s.Name}: \"{k}\" is too long or has more than one line.");
                }
                Settings(s, secrets);
                if (s.Condition is { } c) Condition(s, c, 0);
                Walk(s.Children ?? [], depth + 1);
            }
        }
        Walk(steps, 0);
        if (all.DistinctBy(s => s.Id).Count() != all.Count) throw Bad("Two steps have the same ID.");

        // Order. Steps in a group that is switched off do not run.
        IEnumerable<OsdStep> Active(OsdStep s) => s.Disabled ? [] : s.Type == StepTypes.Group ? (s.Children ?? []).SelectMany(Active) : [s];
        var run = steps.SelectMany(Active).ToList();
        if (run.Count == 0) throw Bad("The sequence has no active step.");
        // Either all the steps that install Windows, or none of them
        var erases = run.Any(s => s.Type is StepTypes.Agent || StepTypes.Before.Contains(s.Type));
        if (erases) foreach (var (type, what) in new[] { (StepTypes.Partition, "Partition Disk"), (StepTypes.Image, "Apply Operating System"), (StepTypes.Agent, "Setup Windows and Agent") })
            if (run.Count(s => s.Type == type) != 1) throw Bad($"The sequence needs exactly one active \"{what}\" step.");
        var setup = run.FindIndex(s => s.Type == StepTypes.Agent);
        if (run.FindIndex(s => s.Type == StepTypes.Partition) > run.FindIndex(s => s.Type == StepTypes.Image)) throw Bad("Partition Disk must come before Apply Operating System.");
        if (run.Take(run.FindIndex(s => s.Type == StepTypes.Image)).FirstOrDefault(s => s.Type is StepTypes.Drivers or StepTypes.AutoDrivers) is { } soon) throw Bad($"{soon.Name}: drivers go into the new Windows, so this step must come after Apply Operating System.");
        // Where each step runs: in Windows PE, in Windows, and perhaps in Windows PE again
        var inWindows = !erases && run.FirstOrDefault(s => s.Type == StepTypes.Capture || StepTypes.After.Contains(s.Type))?.Type != StepTypes.Capture;
        var (windows, second) = (inWindows, false);
        for (var i = 0; i < run.Count; i++)
        {
            var s = run[i];
            if (StepTypes.Before.Contains(s.Type) && i > setup) throw Bad($"{s.Name}: this step only works in Windows PE, so it must come before Setup Windows and Agent.");
            if (StepTypes.After.Contains(s.Type) && !windows) throw Bad(second ? $"{s.Name}: this step needs Windows, but the sequence is in Windows PE at this point." : $"{s.Name}: this step needs the installed Windows, so it must come after Setup Windows and Agent.");
            if (s.Type == StepTypes.Capture && (windows || erases && !second)) throw Bad($"{s.Name}: Windows must not be running while it is captured. Put Prepare for Capture before this step.");
            if (s.Type == StepTypes.Agent) windows = true;
            if (s.Type == StepTypes.Prepare || s.Type == StepTypes.Restart && s.Get("target") == "winpe") (windows, second) = (false, true);
        }
        if (run.Count(s => s.Type == StepTypes.Capture) > 1 || run.Count(s => s.Type == StepTypes.Prepare) > 1) throw Bad("A sequence can capture one image.");
        if (run.Any(s => s.Type == StepTypes.Prepare) && !run.Any(s => s.Type == StepTypes.Capture)) throw Bad("Prepare for Capture makes Windows start like a new computer, so a Capture Operating System Image step must follow.");
        if (erases && !run.Any(s => s.Type == StepTypes.Domain || s.Type == StepTypes.Settings && secrets.Contains(s.Id + "/adminPassword"))) throw Bad("Nobody could sign in to the finished computer. Set a local administrator password, or join a domain.");
        return new(erases, inWindows, run.Any(s => s.Type == StepTypes.Capture));
    }

    static void Settings(OsdStep s, HashSet<string> secrets)
    {
        void Need(bool ok, string message) { if (!ok) throw Bad($"{s.Name}: {message}"); }
        if (s.Get("timeoutMinutes") is { Length: > 0 } t) Need(int.TryParse(t, out var minutes) && minutes is >= 1 and <= 720, "the longest run time must be 1 to 720 minutes.");
        switch (s.Type)
        {
            case StepTypes.Command: Need(s.Get("command").Trim().Length > 0, "enter a command."); Numbers(s.Get("successCodes")); break;
            case StepTypes.PowerShell: Need(s.Get("script").Trim().Length > 0, "enter a script."); break;
            case StepTypes.Variable: Need(VariableName().IsMatch(s.Get("variable")), "a variable name has letters, digits and underscores."); Need(!ReadOnlyVariables.Contains(s.Get("variable"), StringComparer.OrdinalIgnoreCase), "this variable is set by the task sequence itself."); break;
            case StepTypes.Partition: Need(s.Get("disk") is "" || int.TryParse(s.Get("disk"), out var disk) && disk is >= 0 and < 64, "enter a disk number, or leave it empty."); break;
            case StepTypes.Image: Need(int.TryParse(s.Get("image"), out _), "choose an operating system image."); Need(int.TryParse(s.Get("index"), out var index) && index > 0, "choose an edition."); break;
            case StepTypes.App: Need(Numbers(s.Get("apps")).Length is > 0 and <= 50, "choose 1 to 50 applications."); break;
            case StepTypes.Program: Need(int.TryParse(s.Get("program"), out _), "choose a program."); break;
            case StepTypes.Restart: Need(s.Get("target") is "" or "windows" or "winpe", "choose what to restart into."); break;
            case StepTypes.Capture: Need(s.Get("name").Trim().Length is > 0 and <= 150, "enter a name for the new image."); Need(s.Get("force") is "" or "true" or "false", "the setting is not valid."); break;
            case StepTypes.Drivers: Need(int.TryParse(s.Get("package"), out _), "choose a driver package."); break;
            case StepTypes.Content: Need(int.TryParse(s.Get("package"), out _), "choose a package."); Need(s.Get("variable") is "" || VariableName().IsMatch(s.Get("variable")) && !ReadOnlyVariables.Contains(s.Get("variable"), StringComparer.OrdinalIgnoreCase), "a variable name has letters, digits and underscores.");
                Need(s.Get("folder") is "" || FolderPath().IsMatch(s.Get("folder")), "enter a full path such as C:\\Setup or %OSDrive%\\Setup, or leave it empty."); break;
            case StepTypes.Domain: Need(Domain().IsMatch(s.Get("domain")), "enter the domain name."); Need(s.Get("user").Trim().Length > 0, "enter an account that may join computers."); Need(secrets.Contains(s.Id + "/password"), "enter the password."); break;
            case StepTypes.BitLocker: Need(s.Get("method") is "" or "xts-aes-128" or "xts-aes-256", "choose an encryption method."); break;
            case StepTypes.Updates: Need(s.Get("kinds").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).All(k => UpdateKinds.All.Contains(k)), "a kind of update does not exist."); break;
            case StepTypes.Network:
                Need(s.Get("mode") is "static" or "dhcp", "choose how the adapter gets its address.");
                if (s.Get("mode") == "dhcp") break;
                foreach (var (k, what) in new[] { ("address", "an address"), ("prefix", "a prefix length"), ("dns", "at least one DNS server") }) Need(s.Get(k).Trim().Length > 0, $"enter {what}.");
                foreach (var (k, what) in new[] { ("address", "address"), ("gateway", "gateway"), ("dns", "list of DNS servers") }) // variables are checked on the computer
                    Need(s.Get(k).Contains('%') || s.Get(k).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).All(x => System.Net.IPAddress.TryParse(x, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork), $"this is not a valid {what}.");
                Need(s.Get("prefix").Contains('%') || int.TryParse(s.Get("prefix"), out var bits) && bits is >= 8 and <= 30, "the prefix length must be 8 to 30, such as 24 for 255.255.255.0.");
                break;
            case StepTypes.Settings:
                Need(s.Get("computerName") is "" || ComputerName().IsMatch(s.Get("computerName")), "a computer name has letters, digits and hyphens. It may contain variables such as %SerialNumber%.");
                Need(s.Get("language") is "" || Language().IsMatch(s.Get("language")), "a language looks like en-US.");
                Need(s.Get("keyboard") is "" || Language().IsMatch(s.Get("keyboard")) || Regex.IsMatch(s.Get("keyboard"), "^[0-9a-fA-F]{4}:[0-9a-fA-F]{8}$"), "a keyboard looks like en-US or 0409:00000409.");
                break;
        }
    }

    public static string? SecretProblem(OsdStep step, string setting, string value) => !StepTypes.Secrets.Contains((step.Type, setting)) ? "This step has no such password." : value.Length is 0 or > 256 || value.Any(char.IsControl) ? $"{step.Name}: enter a password of up to 256 characters."
        : setting == "adminPassword" && value.Length < 8 ? $"{step.Name}: the administrator password needs at least 8 characters." : setting == "productKey" && !ProductKey().IsMatch(value) ? $"{step.Name}: a product key looks like XXXXX-XXXXX-XXXXX-XXXXX-XXXXX." : null;

    static void Condition(OsdStep s, OsdCondition c, int depth)
    {
        if (depth > 10) throw Bad($"{s.Name}: the condition is nested too deep.");
        switch (c.Kind)
        {
            case "all" or "any" or "none":
                if (c.Items is not { Length: > 0 and <= 100 }) throw Bad($"{s.Name}: a condition group is empty.");
                foreach (var i in c.Items) Condition(s, i ?? throw Bad($"{s.Name}: a condition is not complete."), depth + 1);
                break;
            case "variable":
                if (!VariableName().IsMatch(c.Variable ?? "") || c.Test is not ("equals" or "not-equals" or "exists" or "missing" or "version") || c.Value?.Length > 4000 || c.Value is null && c.Test is "equals" or "not-equals" or "version") throw Bad($"{s.Name}: a condition is not complete.");
                break;
            case "rule": SoftwareApi.CheckRule(c.Rule ?? throw Bad($"{s.Name}: a condition is not complete."), s.Name); break;
            default: throw Bad($"{s.Name}: this kind of condition does not exist.");
        }
    }

    public static (int[] Images, int[] Apps, int[] Programs, int[] Drivers, int[] Packages) Uses(OsdStep[] steps)
    {
        var all = steps.SelectMany(s => s.Tree()).ToList();
        int[] Of(string type, string setting) => all.Where(s => s.Type == type).SelectMany(s => Numbers(s.Get(setting))).Distinct().ToArray();
        return (Of(StepTypes.Image, "image"), Of(StepTypes.App, "apps"), Of(StepTypes.Program, "program"), Of(StepTypes.Drivers, "package"), Of(StepTypes.Content, "package"));
    }

    public static OsdStep[] Parse(string json) => JsonSerializer.Deserialize<OsdStep[]>(json, JsonSerializerOptions.Web)!;
}

/// <summary>Decides which computer may install which operating system. All safeguards against wiping the wrong computer are here.</summary>
public sealed class OsdService(Database data, Pki pki)
{
    public sealed record Match(int? Device, string? Name, bool Blocked);
    public sealed class Offer { public int Id { get; set; } public int Sequence { get; set; } public string Name { get; set; } = ""; public string Description { get; set; } = ""; public bool Required { get; set; } public int BootImage { get; set; } public int RunNo { get; set; } public bool InWindows { get; set; } public bool Captures { get; set; } public int Collection { get; set; } }
    readonly SemaphoreSlim _wrong = new(1);

    static string[] Macs(IEnumerable<string>? macs) => (macs ?? []).Where(m => m is { Length: 17 }).Select(m => m.ToUpperInvariant().Replace('-', ':')).Distinct().Take(32).ToArray();

    /// <summary>By hardware ID. A network address counts only for a record that has no hardware ID yet, because docks and adapters move between computers.</summary>
    static async Task<Match> Find(NpgsqlConnection db, string[] ids, string[] macs, NpgsqlTransaction? tx = null) =>
        await db.QueryFirstOrDefaultAsync<(int Id, string Name, bool Blocked)?>("select id, name, blocked from device where hardware_id = any(@ids) or (hardware_id is null and macs && @macs) order by (hardware_id is null), last_seen desc nulls last, id limit 1",
            new { ids = ids.Select(i => i.ToUpperInvariant()).ToArray(), macs }, tx) is { } d ? new(d.Id, d.Name, d.Blocked) : new(null, null, false);

    /// <param name="from">pe for a computer in Windows PE, windows for one that runs Windows.</param>
    /// <param name="chosen">In Windows PE, also this one that was chosen in Windows before.</param>
    static async Task<List<Offer>> Offers(NpgsqlConnection db, Match who, NpgsqlTransaction? tx = null, string from = "pe", int? chosen = null) => who.Blocked ? [] : (await db.QueryAsync<Offer>("""
        select d.id, t.id as "Sequence", t.name, t.description, d.required, t.boot_image_id as "BootImage", d.run_no as "RunNo", t.in_windows as "InWindows", t.captures as "Captures", c.id as "Collection" from deployment d join task_sequence t on t.id = d.sequence_id join collection c on c.id = d.collection_id
        where d.enabled and d.available_at <= now() and case when @from = 'windows' then d.start <> 'network' else not t.in_windows and (d.start <> 'windows' or d.id = @chosen) end
            and case when @Device::int is null then c.unknown and not d.required and (select unknown_computers from osd_settings)
                else exists (select 1 from collection_member m where m.collection_id = c.id and m.device_id = @Device) and not exists (select 1 from collection_member m join collection p on p.id = m.collection_id and p.protected where m.device_id = @Device) end
            and not exists (select 1 from osd_run r where r.device_id = @Device and r.state = 'Running')
            and (not d.required or not exists (select 1 from osd_run r where r.device_id = @Device and r.deployment_id = d.id and r.run_no = d.run_no and not r.repeat))
        order by d.required desc, d.id
        """, new { who.Device, from, chosen }, tx)).ToList();

    /// <summary>What to tell a computer that asks for something to start from.</summary>
    /// <param name="dp">The distribution point that asks. Null for the site server itself.</param>
    public async Task<PxeAnswer?> Ask(PxeQuestion q, int? dp)
    {
        await using var db = await data.Open();
        var offers = await Offers(db, await Find(db, (q.Ids ?? []).Take(4).ToArray(), Macs([q.Mac])));
        if (offers.FirstOrDefault() is not { } o) return null;
        var there = await db.ExecuteScalarAsync<bool>("select exists (select 1 from package_status s join package p on p.id = s.package_id join distribution_point d on d.id = s.dp_id where p.image_id = @BootImage and (d.id = @dp or @dp::int is null and d.built_in) and s.state in ('Complete', 'Validating'))", new { o.BootImage, dp });
        return there ? new(o.BootImage, o.Required, offers.Count == 1 || o.Required ? o.Name : $"{offers.Count} operating systems") : null;
    }

    /// <summary>What a distribution point needs to start computers, or null if it should not.</summary>
    public async Task<PxeSettings?> Settings(NpgsqlConnection db, int dp, int port)
    {
        if (await db.QuerySingleOrDefaultAsync<(bool On, int Delay)?>("select pxe, pxe_delay from distribution_point where id = @dp", new { dp }) is not { On: true } p) return null;
        var images = new List<BootImage>();
        foreach (var i in (await db.QueryAsync<(int Id, string Manifest, int Index)>("""
            select i.id, c.manifest, i.boot_index from os_image i join package p on p.image_id = i.id join content c on c.id = p.content_id join package_target t on t.package_id = p.id and t.dp_id = @dp where i.kind = 'boot' order by i.id
            """, new { dp })).ToList()) images.Add(new(i.Id, i.Manifest, i.Index, await DriverApi.ForBootImage(db, i.Id, dp)));
        var files = BootService.FileNames.Select(n => new BootFile(n, AgentPackages.FileHash(n) ?? "")).ToArray();
        return new(p.Delay, [.. images], files, new(data.Config!.HostName, port, pki.CaPublic.RawData, []));
    }

    async Task<(bool Ok, bool Needed)> Password(NpgsqlConnection db, string? given)
    {
        if (await db.ExecuteScalarAsync<byte[]?>("select password from osd_settings") is not { } box) return (true, false);
        if (string.IsNullOrEmpty(given)) return (false, true);
        if (CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), SHA256.HashData(Encoding.UTF8.GetBytes(pki.Unprotect(box))))) return (true, true);
        await _wrong.WaitAsync(); // one wrong guess per second for the whole site
        try { await Task.Delay(1000); } finally { _wrong.Release(); }
        throw new InputException("The password is not correct.");
    }

    public async Task<OsdOffers> List(OsdAsk r)
    {
        await using var db = await data.Open();
        var prompt = await db.ExecuteScalarAsync<bool>("select command_prompt from osd_settings");
        var sent = await Sent(db, r);
        if (sent is null && !(await Password(db, r.Password)).Ok) return new(true, null, false, []);
        var who = sent ?? await Find(db, r.Identity.HardwareId is { } h ? [h] : [], Macs(r.Identity.Macs));
        return new(false, who.Name, prompt, (await Offers(db, who, chosen: sent is null ? null : r.Deployment)).Where(o => sent is null || o.Id == r.Deployment).Select(o => new OsdOffer(o.Id, o.Name, o.Description, o.Required)).ToArray());
    }

    /// <summary>The computer whose agent got a key for this deployment while it was in Windows.</summary>
    static async Task<Match?> Sent(NpgsqlConnection db, OsdAsk r, NpgsqlTransaction? tx = null) => r.Key is not { Length: 64 } || r.Deployment is null ? null :
        await db.QuerySingleOrDefaultAsync<(int Id, string Name, bool Blocked)?>("select d.id, d.name, d.blocked from osd_key k join device d on d.id = k.device_id where k.hash = @hash and k.deployment_id = @Deployment and k.expires_at > now()", new { hash = ClientApi.HashToken(r.Key), r.Deployment }, tx) is { } d ? new(d.Id, d.Name, d.Blocked) : null;

    /// <summary>A computer that runs Windows. It proved who it is with its certificate, so no password is asked for.</summary>
    public async Task<OsdBegin> Begin(OsdAsk r, string address, CurrentDevice me)
    {
        await using var db = await data.Open();
        var who = new Match(me.Id, me.Name, false);
        if ((await Offers(db, who, null, "windows")).FirstOrDefault(o => o.Id == r.Deployment) is not { } offer) throw new InputException("This task sequence is no longer offered to this computer.");
        if (offer.InWindows) return new(await Start(r, address, who), null);
        if (!r.Identity.Architecture.Equals("x64", StringComparison.OrdinalIgnoreCase)) throw new InputException("Task sequences that use Windows PE only work on x64 computers.");
        var boot = await BootFor(db, offer.BootImage) ?? throw new InputException("The boot image is not ready yet.");
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await db.ExecuteAsync("insert into osd_key (device_id, deployment_id, hash) values (@Id, @deployment, @hash) on conflict (device_id) do update set deployment_id = excluded.deployment_id, hash = excluded.hash, expires_at = excluded.expires_at", new { me.Id, deployment = offer.Id, hash = ClientApi.HashToken(key) });
        return new(null, boot, key);
    }

    static async Task<OsdBoot?> BootFor(NpgsqlConnection db, int image, NpgsqlTransaction? tx = null) =>
        await db.QuerySingleOrDefaultAsync<(int Id, string Name, string Manifest, long Size, int Index)?>("select i.id, i.name, c.manifest, c.size, i.boot_index from os_image i join package p on p.image_id = i.id join content c on c.id = p.content_id where i.id = @image", new { image }, tx) is { } b
            ? new(new(b.Id, b.Name, b.Manifest, b.Size), b.Index, await DriverApi.ForBootImage(db, image, null, tx)) : null;

    /// <summary>Later ones win: other collections by name, the collection that is deployed to, the device.</summary>
    async Task<OsdVariable[]> Variables(NpgsqlConnection db, int? device, int collection, NpgsqlTransaction tx)
    {
        var all = new Dictionary<string, OsdVariable>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value, box) in (await db.QueryAsync<(string, string?, byte[]?)>("""
            select v.name, v.value, v.box from variable v left join collection c on c.id = v.collection_id
            where v.device_id = @device or v.collection_id = @collection or exists (select 1 from collection_member m where m.collection_id = v.collection_id and m.device_id = @device)
            order by v.device_id is not null, v.collection_id is not distinct from @collection, c.name desc, v.id
            """, new { device, collection }, tx)).ToList()) all[name] = new(name, value ?? pki.Unprotect(box!), box is not null);
        return [.. all.Values];
    }

    /// <param name="known">Set if the computer runs Windows and proved who it is.</param>
    public async Task<OsdStart> Start(OsdAsk r, string address, Match? known = null)
    {
        if (r.Nonce is not { Length: >= 16 and <= 100 } || r.Deployment is null) throw new InputException("The request is not valid.");
        await using var db = await data.Open();
        var sent = known is null ? await Sent(db, r) : null;
        if (known is null && sent is null && !(await Password(db, r.Password)).Ok) throw new InputException("A password is needed.");
        var macs = Macs(r.Identity.Macs);
        string Clip(string? s, int n) => Inventory.Text(s, n);
        await using var tx = await db.BeginTransactionAsync();
        await db.ExecuteAsync("lock table device in share row exclusive mode", transaction: tx);
        var who = known ?? sent ?? await Find(db, r.Identity.HardwareId is { } h ? [h] : [], macs, tx);
        if ((await Offers(db, who, tx, known is null ? "pe" : "windows", sent is null ? null : r.Deployment)).FirstOrDefault(o => o.Id == r.Deployment) is not { } offer || known is not null && !offer.InWindows) throw new InputException("This task sequence is no longer offered to this computer.");
        var s = await db.QuerySingleAsync<(string Steps, int Hours)>("select t.steps::text, (select run_hours from osd_settings) from task_sequence t where t.id = @Sequence", new { offer.Sequence }, tx);
        var steps = SequenceRules.Parse(s.Steps);
        var uses = SequenceRules.Uses(steps);

        var images = (await db.QueryAsync<(int Id, string Name, string? Manifest, long? Size, string Source, string Inner, string Editions)>("select i.id, i.name, c.manifest, c.size, p.source, p.inner_path, i.editions::text from os_image i join package p on p.image_id = i.id left join content c on c.id = p.content_id where i.id = any(@Images)", new { uses.Images }, tx)).Select(i =>
            new OsdImage(i.Id, i.Name, i.Manifest ?? throw new InputException($"The image {i.Name} is not ready yet."), i.Size ?? 0, ContentLibrary.ImageFile(i.Source, i.Inner), JsonSerializer.Deserialize<WimEdition[]>(i.Editions, JsonSerializerOptions.Web)!.FirstOrDefault()?.Architecture ?? "x64")).ToArray();
        foreach (var i in images) if (!i.Architecture.Equals(r.Identity.Architecture, StringComparison.OrdinalIgnoreCase)) throw new InputException($"The image {i.Name} is for {i.Architecture} computers, this one is {r.Identity.Architecture}.");
        var apps = await SoftwareCatalog.Apps(db, uses.Apps);
        var programs = (await db.QueryAsync<(int Id, string Name, string Package, string? Manifest, long? Size, string Command, int Minutes, int[] Success, int[] Restart)>("""
            select g.id, g.name, trim(p.name || ' ' || p.version), c.manifest, c.size, g.command, g.timeout_minutes, g.success_codes, g.restart_codes from package_program g join package p on p.id = g.package_id left join content c on c.id = p.content_id where g.id = any(@Programs)
            """, new { uses.Programs }, tx)).Select(g => new ProgramDef(g.Id, g.Name, g.Package, g.Manifest ?? throw new InputException($"The files of {g.Package} are not ready yet."), g.Size ?? 0, g.Command, g.Minutes, g.Success, g.Restart)).ToArray();
        var packages = (await db.QueryAsync<(int Id, string Name, string? Manifest, long? Size)>("select p.id, trim(p.name || ' ' || p.version), c.manifest, c.size from package p left join content c on c.id = p.content_id where p.id = any(@all)", new { all = uses.Drivers.Concat(uses.Packages).ToArray() }, tx)).Select(p => new OsdPackage(p.Id, p.Name, p.Manifest ?? throw new InputException($"The files of {p.Name} are not ready yet."), p.Size ?? 0)).ToArray();
        foreach (var a in apps) if (a.Types.Any(t => t.HasContent && t.Manifest is null)) throw new InputException($"The files of {a.Name} are not ready yet.");
        var restarts = steps.SelectMany(t => t.Tree()).Any(t => t.Type == StepTypes.Prepare || t.Type == StepTypes.Restart && t.Get("target") == "winpe");
        var boot = restarts ? await BootFor(db, offer.BootImage, tx) ?? throw new InputException("The boot image is not ready yet.") : null;
        var variables = await Variables(db, who.Device, offer.Collection, tx);
        var manifests = images.Select(i => i.Manifest).Concat(apps.SelectMany(a => a.Types).Select(t => t.Manifest)).Concat(programs.Select(p => p.Manifest)).Concat(packages.Select(p => p.Manifest)).Append(boot?.Image.Manifest).Concat(boot?.Drivers.Select(d => d.Manifest) ?? []).OfType<string>().Distinct().ToArray();
        var where = (r.Identity.Addresses ?? []).Append(address).Select(a => Clip(a, 45)).Distinct().Take(16).ToArray();

        // The first step erases the disk, so everything must be within reach before that
        async Task<bool> Reachable(string manifest)
        {
            foreach (var p in (await db.QueryAsync<int>("select p.id from package p join content c on c.package_id = p.id where c.manifest = @manifest", new { manifest }, tx)).ToList())
                if ((await ContentLocator.Find(db, where, null, p)).Count > 0) return true;
            return false;
        }
        List<string> lacking = [];
        foreach (var i in images) if (!await Reachable(i.Manifest)) lacking.Add(i.Name);
        foreach (var g in programs) if (!await Reachable(g.Manifest!)) lacking.Add(g.Package);
        foreach (var p in packages) if (!await Reachable(p.Manifest)) lacking.Add(p.Name);
        if (boot is not null && !await Reachable(boot.Image.Manifest)) lacking.Add(boot.Image.Name);
        foreach (var a in apps)
        {
            var any = a.Types.Length == 0; // which type fits is only known in the new Windows, so one that can be had is enough
            foreach (var t in a.Types) any = any || !t.HasContent || await Reachable(t.Manifest!);
            if (!any) lacking.Add(a.Name);
        }
        if (lacking.Count > 0)
        {
            await tx.RollbackAsync();
            var text = $"No distribution point that this computer may use has: {string.Join(", ", lacking.Distinct())}. Check the distribution and the boundary groups. Nothing was erased.";
            await Database.Status(db, "Error", "Operating system deployment", $"{who.Name ?? Clip(r.Identity.Name, 63)} could not start {offer.Name}. {text}");
            throw new InputException(text);
        }

        var device = who.Device ?? await db.ExecuteScalarAsync<int>("insert into device (name, hardware_id, macs, serial_number, manufacturer, model, architecture) values (@name, @hardware, @macs, @serial, @manufacturer, @model, @architecture) returning id", new
        {
            name = Clip(r.Identity.Name, 63) is { Length: > 0 } n ? n : "New computer", hardware = r.Identity.HardwareId is { } x ? Clip(x, 64).ToUpperInvariant() : null, macs, serial = Clip(r.Identity.SerialNumber, 128),
            manufacturer = Clip(r.Identity.Manufacturer, 200), model = Clip(r.Identity.Model, 200), architecture = Clip(r.Identity.Architecture, 16)
        }, tx);
        if (who.Device is not null && r.Identity.HardwareId is { } hardwareId) await db.ExecuteAsync("update device set hardware_id = coalesce(hardware_id, @id), macs = @macs where id = @device", new { id = Clip(hardwareId, 64).ToUpperInvariant(), macs, device }, tx);
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var count = steps.SelectMany(t => t.Tree()).Count(t => t.Type != StepTypes.Group);
        var run = await db.ExecuteScalarAsync<Guid>("""
            insert into osd_run (deployment_id, device_id, sequence_id, sequence_name, run_no, secret_hash, manifests, steps, captures, message, addresses, expires_at) values (@Id, @device, @Sequence, @Name, @RunNo, @hash, @manifests, @count, @Captures, 'Starting', @where, now() + make_interval(hours => @Hours)) returning id
            """, new { offer.Id, device, offer.Sequence, offer.Name, offer.RunNo, offer.Captures, hash = ClientApi.HashToken(secret), manifests, count, where, s.Hours }, tx);
        await db.ExecuteAsync("delete from osd_key where device_id = @device", new { device }, tx);
        await Report(db, run, SoftwareStates.Running, "Starting", tx);
        await db.ExecuteAsync("insert into audit_log (user_name, action, object_type, object_name, client_ip, detail) values ('task sequence', 'Start operating system deployment', 'Device', (select name from device where id = @device), @address, @Name)", new { device, address, offer.Name }, tx);
        await tx.CommitAsync();
        await Database.Status(db, "Information", "Operating system deployment", $"{who.Name ?? Clip(r.Identity.Name, 63)} started {offer.Name}.");
        return new(Trust.SignJob(new(run, r.Nonce, offer.Name, who.Name, steps, images, apps, programs, packages, boot, variables), pki.SigningCertificate), secret);
    }

    /// <summary>Also shows the run under Deployments.</summary>
    public static Task Report(NpgsqlConnection db, Guid run, string state, string message, NpgsqlTransaction? tx = null) => db.ExecuteAsync("""
        insert into deployment_status as s (deployment_id, device_id, run_no, state, message, changed_at) select deployment_id, device_id, run_no, @state, @message, now() from osd_run where id = @run and deployment_id is not null
        on conflict (deployment_id, device_id) do update set run_no = excluded.run_no, state = excluded.state, message = excluded.message, changed_at = now()
        """, new { run, state, message }, tx);

    public sealed record Run(Guid Id, int Device, string Name, string[] Manifests, string[] Addresses, int? Sequence, string Title, bool Captures);
    public async Task<Run?> Load(NpgsqlConnection db, string? secret) => secret is not { Length: 64 } ? null :
        await db.QuerySingleOrDefaultAsync<(Guid, int, string, string[], string[], int?, string, bool)?>("select r.id, r.device_id, d.name, r.manifests, r.addresses, r.sequence_id, r.sequence_name, r.captures from osd_run r join device d on d.id = r.device_id where r.secret_hash = @hash and r.state = 'Running' and r.expires_at > now() and not d.blocked", new { hash = ClientApi.HashToken(secret) })
            is { } r ? new(r.Item1, r.Item2, r.Item3, r.Item4, r.Item5, r.Item6, r.Item7, r.Item8) : null;

    /// <summary>Runs that never reported an end.</summary>
    public static async Task Expire(NpgsqlConnection db)
    {
        foreach (var (id, name) in await db.QueryAsync<(Guid, string)>("update osd_run r set state = 'Failed', message = 'The computer stopped reporting. Last: ' || r.message, secret_hash = null, changed_at = now() from device d where d.id = r.device_id and r.state = 'Running' and r.expires_at < now() returning r.id, d.name"))
        {
            await Report(db, id, SoftwareStates.Failed, "The computer stopped reporting.");
            await Database.Status(db, "Error", "Operating system deployment", $"{name} stopped reporting during a task sequence.");
        }
        await db.ExecuteAsync("delete from osd_run where state <> 'Running' and changed_at < now() - interval '180 days'");
    }
}

/// <summary>Network boot on the site server itself.</summary>
public sealed class SiteBoot(Database data, OsdService osd, ContentLibrary library, DpNotifier notifier, Listener listener, ILogger<BootService> log) : BackgroundService, IBootSite
{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]?> Files = new();
    public ChunkStore Store => library.Store;
    public Task<PxeAnswer?> Ask(PxeQuestion q, CancellationToken ct) => osd.Ask(q, null);
    public byte[]? ReadFile(string name) => Files.GetOrAdd(name, n => { using var s = AgentPackages.OpenFile(n); if (s is null) return null; using var m = new MemoryStream(); s.CopyTo(m); return m.ToArray(); });
    public Task<string[]> SiteAddresses(System.Net.IPAddress local, CancellationToken ct) => Task.FromResult(new[] { local.ToString() });

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try { await data.Upgraded.WaitAsync(stop); } catch (OperationCanceledException) { return; }
        var boot = new BootService(this, log);
        var work = Task.Run(() => boot.Run(stop), stop);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var db = await data.Open(stop);
                if (await db.QuerySingleOrDefaultAsync<int?>("select id from distribution_point where built_in") is { } id)
                {
                    var settings = await osd.Settings(db, id, listener.Port);
                    var missing = settings is not null && settings.Files.Any(f => f.Hash.Length == 0);
                    boot.Apply(missing ? null : settings);
                    await db.ExecuteAsync("update distribution_point set pxe_status = @text where id = @id and pxe_status is distinct from @text", new { id, text = missing ? "This server build does not include the network boot files." : settings is null ? null : boot.Status ?? "Starting" });
                    using var pause = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    pause.CancelAfter(TimeSpan.FromSeconds(settings is null || boot.Status is null ? 5 : 15));
                    try { await notifier.Register(id).WaitAsync(pause.Token); } catch (OperationCanceledException) { }
                }
            }
            catch (Exception) when (stop.IsCancellationRequested) { }
            catch (Exception e) { log.LogError(e, "Network boot settings could not be read; will retry"); try { await Task.Delay(5000, stop); } catch (OperationCanceledException) { } }
        }
        try { await work; } catch (OperationCanceledException) { }
    }
}
