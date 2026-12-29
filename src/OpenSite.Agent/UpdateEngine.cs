using System.Text.Json;
using System.Text.Json.Serialization;
using OpenSite.Protocol;

namespace OpenSite.Agent;

/// <summary>Windows Update itself, so that the rules can be tested without installing anything.</summary>
interface IUpdateSource
{
    Task<UpdateFound[]> Scan(CancellationToken ct);
    /// <summary>Downloads the updates, and installs them if asked to.</summary>
    Task<(UpdateResult[] Results, bool Restart)> Install(string[] ids, bool install, CancellationToken ct);
    /// <summary>Switches the automatic updates of Windows off, or back to how they were.</summary>
    void Control(bool on);
}

/// <summary>Software and updates do not install at the same time, and nothing starts while the computer counts down to a restart.</summary>
sealed class Turn
{
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public DateTimeOffset RestartAt { get; set; }
    public DateTimeOffset HeldUntil { get; set; }
    /// <summary>A person can cancel a restart, so this ends a little after it was due.</summary>
    public bool Busy(DateTimeOffset now) => RestartAt > now.AddMinutes(-10) || HeldUntil > now;
}

sealed record UpdateItem(string State, int? Code, string? Message, DateTimeOffset At, int Attempts = 0, DateTimeOffset? RetryAt = null);
sealed record UpdateFile(UpdatePolicy? Policy, DateTimeOffset? PolicyAt, DateTimeOffset? Scanned, string? Error, UpdateFound[] Needed, Dictionary<string, UpdateItem> Items, bool Sent, DateTimeOffset? Boot, bool Restarting, bool Request);

[JsonSourceGenerationOptions(WriteIndented = true), JsonSerializable(typeof(UpdateFile))]
sealed partial class UpdateJson : JsonSerializerContext;

/// <summary>Looks for Windows updates, reports them, and installs what the site orders at its deadline. Like software, this works from the last policy while the site is away.</summary>
sealed class UpdateEngine(IMachine machine, IUpdateSource source, string dir, Turn turn, Func<UpdateReport, CancellationToken, Task> send, Action<string> log)
{
    public const int ItemId = -1; // in Software Center, next to the deployments
    /// <summary>After this long without the site, Windows looks after itself again.</summary>
    static readonly TimeSpan Abandoned = TimeSpan.FromDays(14);
    readonly Lock _gate = new();
    readonly SemaphoreSlim _signal = new(0, 1);
    readonly string _file = Path.Combine(dir, "updates.json");
    UpdateFile _s = new(null, null, null, null, [], [], true, null, false, false);
    bool _scan;
    volatile bool _working;
    public bool Working => _working;

    public void Load()
    {
        try { if (File.Exists(_file)) _s = JsonSerializer.Deserialize(File.ReadAllBytes(_file), UpdateJson.Default.UpdateFile) ?? _s; }
        catch (JsonException) { log("The saved state of Windows updates could not be read and is built again."); }
    }

    void Save(Func<UpdateFile, UpdateFile> change)
    {
        Directory.CreateDirectory(dir);
        byte[] data;
        lock (_gate) { _s = change(_s); data = JsonSerializer.SerializeToUtf8Bytes(_s, UpdateJson.Default.UpdateFile); }
        PrivateFiles.Write(_file, data);
    }
    void Signal() { try { _signal.Release(); } catch (SemaphoreFullException) { } }

    /// <param name="scan">An administrator asked for a look now, so failed updates are tried again too.</param>
    public void Update(UpdatePolicy policy, bool scan)
    {
        bool same;
        lock (_gate) same = _s.Policy is { } old && JsonSerializer.Serialize(old, ProtocolJson.Default.UpdatePolicy) == JsonSerializer.Serialize(policy, ProtocolJson.Default.UpdatePolicy);
        if (same && !scan && machine.Now - _s.PolicyAt < TimeSpan.FromHours(1)) return;
        Save(s => s with { Policy = policy, PolicyAt = machine.Now, Items = scan ? s.Items.ToDictionary(i => i.Key, i => i.Value with { Attempts = 0, RetryAt = null }) : s.Items });
        if (scan) _scan = true;
        if (!same || scan) Signal();
    }

    /// <summary>Someone chose "Install now" in Software Center.</summary>
    public string? Request()
    {
        if (View().FirstOrDefault() is not { CanInstall: true }) return "This is not possible right now.";
        Save(s => s with { Request = true, Items = s.Items.ToDictionary(i => i.Key, i => i.Value with { Attempts = 0, RetryAt = null }) });
        log("Software Center asked to install the Windows updates.");
        Signal();
        return null;
    }

    static bool Open(UpdateFile s, UpdateFound u, DateTimeOffset now) => s.Policy!.Orders.Any(o => o.Id == u.Id && o.Available <= now) && s.Items.GetValueOrDefault(u.Id)?.State is not (UpdateStates.RestartNeeded or UpdateStates.Installed);

    /// <summary>All open updates together are one line in Software Center.</summary>
    public List<SoftwareItem> View()
    {
        UpdateFile s;
        lock (_gate) s = _s;
        if (s.Policy is null) return [];
        var now = machine.Now;
        var restart = s.Boot is not null;
        var open = restart ? s.Needed.Where(u => s.Items.GetValueOrDefault(u.Id)?.State == UpdateStates.RestartNeeded).ToList() : s.Needed.Where(u => Open(s, u, now)).ToList();
        if (open.Count == 0) return [];
        var failed = open.Select(u => s.Items.GetValueOrDefault(u.Id)).FirstOrDefault(i => i?.State == UpdateStates.Failed);
        var state = restart ? SoftwareStates.RestartNeeded : _working ? SoftwareStates.Running : s.Request ? SoftwareStates.Waiting : failed is not null ? SoftwareStates.Failed : SoftwareStates.Waiting;
        return [new(ItemId, open.Count == 1 ? "Windows update" : $"Windows updates ({open.Count})", "Microsoft", "", string.Join("\n", open.Select(u => u.Title)), true, false, s.Policy.Quiet, state,
            restart ? "Restart the computer to finish." : _working ? "Installing." : s.Request ? "Waiting to start." : failed?.Message, s.Policy.Orders.Where(o => open.Any(u => u.Id == o.Id)).Min(o => (DateTimeOffset?)o.Deadline), !restart && !_working && !s.Request, false)];
    }

    public async Task Run(CancellationToken stop)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(30 + Random.Shared.Next(60)), stop); } catch (OperationCanceledException) { return; } // lets the computer start first
        while (!stop.IsCancellationRequested)
        {
            var next = machine.Now.AddMinutes(30);
            try { next = await Pass(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { log("Windows updates could not be checked: " + e); }
            var wait = next - machine.Now;
            try { await _signal.WaitAsync(wait < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : wait > TimeSpan.FromMinutes(30) ? TimeSpan.FromMinutes(30) : wait, stop); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Does what is due and returns when to look again.</summary>
    public async Task<DateTimeOffset> Pass(CancellationToken stop)
    {
        var next = machine.Now.AddHours(6);
        void Wake(DateTimeOffset at) { if (at < next) next = at; }
        if (_s.Policy is not { } p) return next;
        try { source.Control(p.Control && machine.Now - _s.PolicyAt < Abandoned); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException) { log("The automatic updates of Windows could not be switched: " + e.Message); }

        if (_s.Boot is { } boot)
        {
            if (Math.Abs((machine.BootTime - boot).TotalSeconds) < 60)
            {
                await Send(Wake, stop);
                if (!p.Restart || _s.Restarting) return next;
                if (!p.AnyTime && p.Windows.Length > 0 && WindowCalendar.Look(p.Windows, machine.Now, machine.Zone, p.RestartMinutes) is (false, var later)) { if (later is { } at) Wake(at); return next; }
                if (turn.Busy(machine.Now)) { Wake(machine.Now.AddMinutes(5)); return next; }
                turn.RestartAt = machine.Now.AddMinutes(p.RestartMinutes);
                Save(s => s with { Restarting = true });
                log($"The computer restarts in {p.RestartMinutes} minutes to finish Windows updates.");
                machine.Restart(p.RestartMinutes, "Your organization installed Windows updates that need a restart. Save your work.");
                return next;
            }
            Save(s => s with { Boot = null, Restarting = false });
            _scan = true;
        }

        if (_scan || _s.Scanned is not { } last || machine.Now - last > TimeSpan.FromHours(p.ScanHours) || last > machine.Now) await Scan(stop);
        await Send(Wake, stop);
        Wake((_s.Scanned ?? machine.Now).AddHours(p.ScanHours));
        if (_s.Error is not null) { Save(s => s with { Request = false }); return next; }

        p = _s.Policy!; // it may have changed while Windows was looking
        var now = machine.Now;
        foreach (var o in p.Orders.Where(o => _s.Needed.Any(u => u.Id == o.Id))) { if (o.Available > now) Wake(o.Available); else if (o.Deadline > now) Wake(o.Deadline); }
        var open = _s.Needed.Where(u => Open(_s, u, now)).ToList();
        foreach (var u in open) if (_s.Items.GetValueOrDefault(u.Id)?.RetryAt is { } at && at > now) Wake(at);
        open.RemoveAll(u => _s.Items.GetValueOrDefault(u.Id)?.RetryAt > now);
        if (open.Count == 0) { if (_s.Request) Save(s => s with { Request = false }); return next; }
        if (turn.Busy(now)) { Wake(now.AddMinutes(5)); return next; }

        // Once one update is due, all that are available go with it, so that one restart is enough
        var due = _s.Request || p.Orders.Any(o => o.Deadline <= now && open.Any(u => u.Id == o.Id));
        if (due && !_s.Request && !p.AnyTime && p.Windows.Length > 0 && WindowCalendar.Look(p.Windows, now, machine.Zone, p.Minutes) is (false, var start)) { due = false; if (start is { } at) Wake(at); }
        if (due) { await Work(open, true, stop); await Send(Wake, stop); return machine.Now; }
        var missing = open.Where(u => _s.Items.GetValueOrDefault(u.Id)?.State != UpdateStates.Downloaded).ToList();
        if (missing.Count > 0) { await Work(missing, false, stop); await Send(Wake, stop); }
        return next;
    }

    async Task Scan(CancellationToken stop)
    {
        _scan = false;
        try
        {
            var found = await source.Scan(stop);
            var ids = found.Select(u => u.Id).ToHashSet();
            // What is gone from the list was installed, or replaced by something newer
            Save(s => s with { Scanned = machine.Now, Error = null, Needed = found, Sent = false, Items = s.Items.Where(i => ids.Contains(i.Key) && i.Value.State != UpdateStates.Installing)
                .ToDictionary(i => i.Key, i => i.Value.State is UpdateStates.RestartNeeded or UpdateStates.Installed ? new UpdateItem(UpdateStates.Failed, null, "It was installed, but Windows still offers it.", machine.Now, i.Value.Attempts + 1, machine.Now.AddHours(24)) : i.Value) });
            log($"Windows Update offers {found.Length} updates.");
        }
        catch (Exception e) when (!stop.IsCancellationRequested) { Save(s => s with { Scanned = machine.Now, Error = e.Message, Sent = false }); log("Windows Update could not be searched: " + e.Message); }
    }

    async Task Work(List<UpdateFound> list, bool install, CancellationToken stop)
    {
        await turn.Gate.WaitAsync(stop);
        try
        {
            if (turn.Busy(machine.Now)) return;
            _working = install;
            var ids = list.Select(u => u.Id).ToArray();
            void Set(IEnumerable<UpdateResult> results, bool restart) => Save(s =>
            {
                var items = new Dictionary<string, UpdateItem>(s.Items);
                foreach (var r in results)
                {
                    var tries = items.GetValueOrDefault(r.Id)?.Attempts ?? 0;
                    var state = r.State == UpdateStates.Installed && restart ? UpdateStates.RestartNeeded : r.State;
                    items[r.Id] = new(state, r.Code, r.Message, machine.Now, state == UpdateStates.Failed ? tries + 1 : tries, state == UpdateStates.Failed ? machine.Now.AddHours(Math.Min(24, Math.Pow(4, Math.Min(tries, 5)))) : null);
                }
                return s with { Items = items, Sent = false, Boot = restart ? machine.BootTime : s.Boot };
            });
            if (install)
            {
                Set(ids.Select(i => new UpdateResult(i, UpdateStates.Installing, null, null, machine.Now)), false);
                await Send(_ => { }, stop);
                log($"Installing {ids.Length} Windows updates.");
            }
            try
            {
                var (results, restart) = await source.Install(ids, install, stop);
                Set(results, restart && install);
                foreach (var r in results.Where(r => r.State == UpdateStates.Failed)) log($"{list.FirstOrDefault(u => u.Id == r.Id)?.Title}: {r.Message}");
                // Without a restart the next look shows whether it worked; it also forgets what is installed
                if (install && !restart) { await Send(_ => { }, stop); _scan = true; }
                if (install) log($"Windows updates: {results.Count(r => r.State == UpdateStates.Installed)} installed, {results.Count(r => r.State == UpdateStates.Failed)} failed{(restart ? ", a restart is needed" : "")}.");
            }
            catch (Exception e) when (!stop.IsCancellationRequested) { Set(ids.Select(i => new UpdateResult(i, UpdateStates.Failed, null, e.Message, machine.Now)), false); log("The Windows updates could not be installed: " + e.Message); }
            if (install) Save(s => s with { Request = false });
        }
        finally { _working = false; turn.Gate.Release(); }
    }

    async Task Send(Action<DateTimeOffset> wake, CancellationToken stop)
    {
        UpdateFile s;
        lock (_gate) s = _s;
        if (s.Sent) return;
        try
        {
            await send(new(s.Scanned, s.Error, s.Needed, s.Items.Select(i => new UpdateResult(i.Key, i.Value.State, i.Value.Code, i.Value.Message, i.Value.At)).ToArray()), stop);
            Save(x => ReferenceEquals(x.Items, s.Items) && ReferenceEquals(x.Needed, s.Needed) ? x with { Sent = true } : x);
        }
        catch (Exception e) when (!stop.IsCancellationRequested) { log("The state of Windows updates could not be sent yet: " + e.GetBaseException().Message); wake(machine.Now.AddMinutes(5)); }
    }
}
