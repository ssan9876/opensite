using System.Text.Json;
using System.Text.Json.Serialization;
using OpenSite.Protocol;

namespace OpenSite.Agent;

sealed record MachineFacts(int Build, string Architecture, bool Server, long MemoryMb, long FreeDiskMb);

/// <summary>Everything that touches the computer itself, so that the rules can be tested without installing anything.</summary>
interface IMachine
{
    DateTimeOffset Now { get; }
    DateTimeOffset BootTime { get; }
    TimeZoneInfo Zone { get; }
    MachineFacts Facts();
    /// <summary>Tells signed-in users apart. Null if nobody is signed in.</summary>
    string? User { get; }
    /// <param name="user">Look and run as the signed-in user instead of as this service.</param>
    Task<bool> Detect(DetectionRule rule, bool user, CancellationToken ct);
    /// <summary>Runs a command and returns its exit code. Throws <see cref="TimeoutException"/> after stopping it.</summary>
    Task<int> Run(string command, string folder, TimeSpan limit, bool user, CancellationToken ct);
    void Restart(int minutes, string reason);
}

/// <summary>What the agent knows about one deployment. Attempts and RetryAt belong to the current run.</summary>
sealed record Progress(int RunNo, string State, int? Code, string? Message, DateTimeOffset At, int Attempts = 0, DateTimeOffset? RetryAt = null, bool Sent = false, string? Request = null, DateTimeOffset? Boot = null, bool Restarting = false, DateTimeOffset? Done = null, DateTimeOffset? EarlyAt = null);
sealed record SoftwareFile(SoftwarePolicy? Policy, Dictionary<int, Progress> Items);

/// <summary>One line in Software Center.</summary>
sealed record SoftwareItem(int Id, string Name, string Publisher, string Version, string Description, bool Required, bool Uninstall, bool Quiet, string State, string? Message, DateTimeOffset? Deadline, bool CanInstall, bool CanUninstall, string? Warning = null);

[JsonSourceGenerationOptions(WriteIndented = true), JsonSerializable(typeof(SoftwareFile))]
sealed partial class SoftwareJson : JsonSerializerContext;

/// <summary>
/// Carries out deployments: checks what is installed, waits for deadlines and maintenance windows, downloads, installs, checks again and reports.
/// It works from the last policy on disk, so deadlines also hold while the site server is away.
/// </summary>
sealed class SoftwareEngine(IMachine machine, string dir, Func<SiteClient> connect, Func<ContentAccess, ContentLocation, IContentSource> open, Action<string> log, Func<int, CancellationToken, Task<bool>>? begin = null, Func<double>? spread = null, Turn? turn = null)
{
    static readonly TimeSpan Recheck = TimeSpan.FromHours(6);
    readonly Lock _gate = new();
    readonly SemaphoreSlim _signal = new(0, 1);
    readonly string _file = Path.Combine(dir, "software.json");
    readonly ChunkStore _store = new(Path.Combine(dir, "cache", "parts"));
    SoftwareFile _state = new(null, []);
    string _policy = "";
    CancellationTokenSource? _early;
    readonly List<(Deployment Deployment, List<Content> Content)> _ahead = [];

    static string Text(SoftwarePolicy p) => JsonSerializer.Serialize(p with { Deployments = p.Deployments.Select(d => d.Sequence is null ? d with { DoneRun = 0, DoneAt = null } : d).ToArray() }, ProtocolJson.Default.SoftwarePolicy);

    public void Load()
    {
        try { if (File.Exists(_file)) _state = JsonSerializer.Deserialize(File.ReadAllBytes(_file), SoftwareJson.Default.SoftwareFile) ?? _state; }
        catch (JsonException) { log("The saved software state could not be read and is built again."); }
        if (_state.Policy is { } p) _policy = Text(p);
    }

    void Save()
    {
        Directory.CreateDirectory(dir);
        byte[] data;
        lock (_gate) data = JsonSerializer.SerializeToUtf8Bytes(_state, SoftwareJson.Default.SoftwareFile);
        PrivateFiles.Write(_file, data);
    }

    void Signal() { try { _signal.Release(); } catch (SemaphoreFullException) { } }

    /// <param name="retry">An administrator asked for a policy check now, so failed installations are tried again.</param>
    public void Update(SoftwarePolicy policy, bool retry)
    {
        var text = Text(policy);
        lock (_gate)
        {
            if (text == _policy && !retry) return;
            _policy = text;
            var items = new Dictionary<int, Progress>();
            foreach (var d in policy.Deployments)
                if (_state.Items.GetValueOrDefault(d.Id) is { } i && i.RunNo == d.RunNo) items[d.Id] = i.State == SoftwareStates.Failed || retry ? i with { Attempts = 0, RetryAt = null } : i;
            _state = new(policy, items);
            _early?.Cancel();
        }
        Save();
        Signal();
    }

    /// <summary>A person chose something in Software Center. Returns an explanation if it is not possible.</summary>
    public string? Request(int id, bool uninstall)
    {
        lock (_gate)
        {
            if (View().FirstOrDefault(v => v.Id == id) is not { } v) return "This is no longer offered.";
            if (!(uninstall ? v.CanUninstall : v.CanInstall)) return "This is not possible right now.";
            var d = _state.Policy!.Deployments.First(x => x.Id == id);
            var i = _state.Items.GetValueOrDefault(id) ?? new(d.RunNo, SoftwareStates.Available, null, null, machine.Now);
            _state.Items[id] = i with { Request = uninstall ? "uninstall" : "install", State = SoftwareStates.Waiting, Message = "Waiting to start.", Attempts = 0, RetryAt = null };
            _early?.Cancel();
        }
        log($"Software Center asked to {(uninstall ? "uninstall" : "install")} deployment {id}.");
        Save();
        Signal();
        return null;
    }

    public List<SoftwareItem> View()
    {
        lock (_gate)
        {
            if (_state.Policy is not { } p) return [];
            var now = machine.Now;
            return p.Deployments.Where(d => d.Available <= now).Select(d =>
            {
                var app = p.Apps.FirstOrDefault(a => a.Id == d.App);
                var i = _state.Items.GetValueOrDefault(d.Id);
                var state = i?.State ?? SoftwareStates.Waiting;
                var idle = i is not null && i.Request is null && state is SoftwareStates.Available or SoftwareStates.Failed || i is not null && i.Request is null && state == SoftwareStates.Waiting && d.Required;
                return new SoftwareItem(d.Id, app?.Name ?? d.Sequence?.Name ?? $"{d.Program?.Package}: {d.Program?.Name}", app?.Publisher ?? "", app?.Version ?? "", app?.Description ?? d.Sequence?.Description ?? "", d.Required, d.Uninstall, d.Quiet, state, i?.Message, d.Deadline,
                    idle, !d.Required && !d.Uninstall && state == SoftwareStates.Succeeded && i?.Request is null && app?.Types.Any(t => t.Uninstall is not null) == true, d.Sequence?.Erases == true ? "This installs Windows again. The computer restarts, and all programs and files on it are erased. Copy what you want to keep to another place first."
                        : d.Sequence?.Captures == true ? "This makes an image of this computer. Afterwards its Windows starts like a new one, and the organization no longer manages it. Do this only on a computer that was set up for it." : null);
            }).ToList();
        }
    }

    public async Task Run(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var next = machine.Now + Recheck;
            try { next = await Pass(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { log("The software check failed: " + e); next = machine.Now.AddMinutes(15); }
            var wait = next - machine.Now;
            // Never sleeps for long, because the clock may be changed or the computer may sleep in between
            var until = Environment.TickCount64 + (long)Math.Clamp(wait.TotalMilliseconds, 1000, 30 * 60000);
            try
            {
                while (Environment.TickCount64 < until)
                {
                    if (await _signal.WaitAsync((int)Math.Clamp(until - Environment.TickCount64, 1, 20000), stop)) break;
                    if (ForUsers && machine.User is { } user && user != _user) break; // somebody else signed in
                }
            }
            catch (OperationCanceledException) { return; }
        }
    }

    // ---- One check of everything ----

    string? _user;
    bool ForUsers { get { lock (_gate) return _state.Policy?.Apps.Any(a => a.Types.Any(t => t.AsUser)) == true; } }

    DateTimeOffset _next;
    void WakeAt(DateTimeOffset at) { if (at < _next) _next = at; }

    /// <summary>Looks at every deployment once and does what is due. Returns when to look again.</summary>
    public async Task<DateTimeOffset> Pass(CancellationToken stop)
    {
        _next = machine.Now + Recheck;
        _ahead.Clear();
        if (ForUsers) _user = machine.User;
        SoftwarePolicy? policy;
        lock (_gate) policy = _state.Policy;
        if (policy is null) return _next;
        var facts = machine.Facts();
        foreach (var d in policy.Deployments.OrderBy(d => d.Deadline ?? DateTimeOffset.MaxValue).ThenBy(d => d.Id))
        {
            lock (_gate) if (!ReferenceEquals(policy, _state.Policy)) return machine.Now; // a new policy arrived; start over with it
            if (d.Available > machine.Now) { WakeAt(d.Available); continue; }
            await Handle(policy, d, facts, stop);
        }
        CleanCache(policy);
        await Send(stop);
        await Ahead(stop);
        return _next;
    }

    Progress Item(Deployment d) { lock (_gate) return _state.Items.GetValueOrDefault(d.Id) is { } i && i.RunNo == d.RunNo ? i : new(d.RunNo, "", null, null, machine.Now); }

    void Set(Deployment d, string state, string? message = null, int? code = null, Func<Progress, Progress>? also = null)
    {
        lock (_gate)
        {
            if (_state.Policy?.Deployments.Any(x => x.Id == d.Id && x.RunNo == d.RunNo) != true) return; // withdrawn in the meantime
            var old = Item(d);
            var i = also is null ? old : also(old);
            if (i.State != state || i.Message != message || i.Code != code) i = i with { State = state, Message = message, Code = code, At = machine.Now, Sent = false };
            if (i == old) return;
            _state.Items[d.Id] = i;
        }
        Save();
    }

    async Task Send(CancellationToken stop)
    {
        List<DeploymentStatus> list;
        lock (_gate) list = _state.Items.Where(i => !i.Value.Sent && i.Value.State.Length > 0).Select(i => new DeploymentStatus(i.Key, i.Value.RunNo, i.Value.State, i.Value.Code, i.Value.Message, i.Value.At)).ToList();
        if (list.Count == 0) return;
        try
        {
            using var site = connect();
            foreach (var part in list.Chunk(500)) await site.Report(new(part), stop);
            lock (_gate) foreach (var s in list) if (_state.Items.GetValueOrDefault(s.Deployment) is { } i && i.At == s.At && i.State == s.State && i.Message == s.Message) _state.Items[s.Deployment] = i with { Sent = true };
            Save();
        }
        catch (Exception e) when (!stop.IsCancellationRequested) { log("The deployment status could not be sent yet: " + e.GetBaseException().Message); WakeAt(machine.Now.AddMinutes(2)); }
    }

    async Task Handle(SoftwarePolicy p, Deployment d, MachineFacts facts, CancellationToken stop)
    {
        var i = Item(d);
        // After an installation asked for a restart, nothing is decided until the computer has started again
        if (i.State == SoftwareStates.RestartNeeded && i.Boot is { } boot)
        {
            if (Math.Abs((machine.BootTime - boot).TotalSeconds) < 60) { AskRestart(p, d, i); return; }
            i = i with { Boot = null, Restarting = false };
            lock (_gate) _state.Items[d.Id] = i;
        }

        if (d.Program is { } program)
        {
            var turn = d.Repeat is { } rule && d.Deadline is { } first && first <= machine.Now ? RepeatCalendar.Look(rule, first, machine.Now, machine.Zone) : ((DateTimeOffset Last, DateTimeOffset Next)?)null;
            if (turn is { } t) WakeAt(t.Next);
            if (i.State is SoftwareStates.Succeeded or SoftwareStates.RestartNeeded || i.State == "" && d.DoneRun >= d.RunNo)
            {
                if (turn is null || (i.Done ?? d.DoneAt) >= turn.Value.Last) { Set(d, SoftwareStates.Succeeded, i.Message, i.Code); return; }
                i = i with { State = "" }; // its next turn has come
            }
            else if (turn is not null && i.State == SoftwareStates.Failed && i.At < turn.Value.Last) i = i with { RetryAt = null };
            List<Content> files = d.Early && program.Manifest is { } file ? [new(program.Package, file, program.Size)] : [];
            if (!Due(p, d, i, program.TimeoutMinutes, files)) return;
            await Attempt(d, stop, async () => Finished(await Execute(d, program.Package, true, program.Manifest, program.Size, program.Command, program.TimeoutMinutes, stop), program.SuccessCodes, program.RestartCodes));
            return;
        }

        if (d.Sequence is { } sequence) { await Sequence(p, d, i, sequence, stop); return; }
        if (p.Apps.FirstOrDefault(a => a.Id == d.App) is not { } app) return;
        if (Overruled(p, d, app) is { } why) { Set(d, SoftwareStates.Skipped, why, also: x => x with { Request = null }); return; }
        var uninstall = d.Uninstall || i.Request == "uninstall";
        AppType? type;
        try { type = uninstall ? await Installed(app, stop) : app.Types.FirstOrDefault(t => Problem(t, facts) is null); }
        catch (DetectionException e) { Unclear(d, i, e); return; }
        if (uninstall)
        {
            if (type is null) { if (d.Uninstall) Set(d, SoftwareStates.Succeeded, null, i.Code); else Set(d, SoftwareStates.Available, also: x => x with { Request = null }); return; }
            if (!Due(p, d, i, type.TimeoutMinutes)) return;
            await Attempt(d, stop, async () => await Remove(d, app, type, stop) is var r && !d.Uninstall && r.State == SoftwareStates.Succeeded ? new(SoftwareStates.Available, null, null) : r); // a person removed it, so it is on offer again
            return;
        }
        if (type is null) { Set(d, SoftwareStates.NotApplicable, string.Join(" ", app.Types.Select(t => (app.Types.Length > 1 ? t.Name + ": " : "") + Problem(t, facts))), also: x => x with { Request = null }); return; }
        bool present;
        try { present = await Detect(type, stop); } catch (DetectionException e) { Unclear(d, i, e); return; }
        if (present) { Set(d, SoftwareStates.Succeeded, null, i.State is SoftwareStates.Succeeded or SoftwareStates.RestartNeeded ? i.Code : null, x => x with { Request = null, Attempts = 0, RetryAt = null }); return; }
        List<Content> parts = [];
        if (d.Early && d.Required && i.Request is null) try { await Needed(p, app, type, facts, parts, [], stop); } catch (DetectionException) { }
        if (!Due(p, d, i, type.TimeoutMinutes, parts)) return;
        await Attempt(d, stop, () => Install(p, d, app, type, facts, [], stop));
    }

    /// <summary>Only starts it. What happens afterwards is reported by the task sequence itself.</summary>
    async Task Sequence(SoftwarePolicy p, Deployment d, Progress i, SequenceDef sequence, CancellationToken stop)
    {
        if (i.State == SoftwareStates.RestartNeeded) { Fail(d, "The computer restarted, but Windows PE did not start the task sequence."); return; } // a new Windows would have a new agent
        if (d.Required && d.DoneRun >= d.RunNo) { Set(d, SoftwareStates.Succeeded, also: x => x with { Request = null }); return; }
        if (i.State == SoftwareStates.Running) i = i with { State = SoftwareStates.Available };
        if (begin is null || !Due(p, d, i, 60)) return;
        await Attempt(d, stop, async () => await begin(d.Id, stop) ? new(SoftwareStates.RestartNeeded, null, sequence.Erases ? "The computer restarts and installs Windows again." : "The computer restarts into Windows PE.") : new(SoftwareStates.Running, null, "The task sequence is running."));
    }

    /// <summary>Two deployments may want opposite things. Installing wins over removing, and a replacement wins over what it replaces.</summary>
    static string? Overruled(SoftwarePolicy p, Deployment d, AppDef app)
    {
        var installs = p.Deployments.Where(x => x.App is not null && !x.Uninstall && x.Id != d.Id).ToList();
        if (d.Uninstall) return installs.Any(x => x.App == app.Id) ? "Another deployment installs this application." : null;
        return p.Apps.FirstOrDefault(a => a.Supersedes.Any(s => s.App == app.Id) && installs.Any(x => x.App == a.Id && (x.Required || !d.Required))) is { } newer ? $"Replaced by {newer.Name} {newer.Version}.".Replace(" .", ".") : null;
    }

    static string? Problem(AppType t, MachineFacts f) =>
        t.Needs.Architectures is { Length: > 0 } a && !a.Contains(f.Architecture, StringComparer.OrdinalIgnoreCase) ? $"Needs {string.Join(" or ", a)}, this computer is {f.Architecture}."
        : t.Needs.Edition == "server" && !f.Server ? "Needs Windows Server." : t.Needs.Edition == "workstation" && f.Server ? "Is not meant for Windows Server."
        : t.Needs.MinBuild > f.Build ? $"Needs Windows build {t.Needs.MinBuild}, this computer has {f.Build}."
        : t.Needs.MinMemoryMb > f.MemoryMb ? $"Needs {t.Needs.MinMemoryMb} MB of memory." : t.Needs.MinDiskMb > f.FreeDiskMb ? $"Needs {t.Needs.MinDiskMb} MB of free disk space." : null;

    /// <summary>Is it time to act? If not, says why and when it will be.</summary>
    /// <param name="files">What it will need. If the deployment allows it, this is downloaded while it waits.</param>
    bool Due(SoftwarePolicy p, Deployment d, Progress i, int minutes, List<Content>? files = null)
    {
        var now = machine.Now;
        bool Wait(string why)
        {
            var here = files is { Count: > 0 } && files.All(f => File.Exists(Folder(f.Manifest) + ".ready"));
            Set(d, SoftwareStates.Waiting, why + (here ? Here : ""));
            if (files is { Count: > 0 } && !here) _ahead.Add((d, files));
            return false;
        }
        if (i.RetryAt > now) { WakeAt(i.RetryAt.Value); return false; }
        if (i.Request is not null) return true;
        if (!d.Required) { Set(d, i.State == SoftwareStates.Failed ? i.State : SoftwareStates.Available, i.State == SoftwareStates.Failed ? i.Message : null, i.State == SoftwareStates.Failed ? i.Code : null); return false; }
        if (d.Deadline > now) { WakeAt(d.Deadline.Value); return Wait("Waiting for the deadline."); }
        if (d.AnyTime || p.Windows.Length == 0) return true;
        var (open, next) = WindowCalendar.Look(p.Windows, now, machine.Zone, minutes);
        if (open) return true;
        if (next is { } at) WakeAt(at);
        return Wait(next is null ? $"No maintenance window is long enough for the longest run time of {minutes} minutes." : "Waiting for a maintenance window.");
    }

    // ---- Downloading ahead ----

    const string Here = " The files are already here.";
    sealed record Content(string Name, string Manifest, long Size);

    /// <summary>The files of an application and of everything it needs that is not installed yet.</summary>
    async Task Needed(SoftwarePolicy p, AppDef app, AppType type, MachineFacts facts, List<Content> list, HashSet<int> seen, CancellationToken stop)
    {
        if (!seen.Add(app.Id)) return;
        if (type.Manifest is { } m) list.Add(new(app.Name, m, type.Size));
        foreach (var id in app.Needs)
            if (p.Apps.FirstOrDefault(a => a.Id == id) is { } need && need.Types.FirstOrDefault(t => Problem(t, facts) is null) is { } fit && await Installed(need, stop) is null) await Needed(p, need, fit, facts, list, seen, stop);
    }

    /// <summary>Uses the time until something is due. Every computer starts at a slightly different moment, and anything more urgent interrupts it; what was downloaded stays.</summary>
    async Task Ahead(CancellationToken stop)
    {
        foreach (var (d, files) in _ahead.ToArray())
        {
            var now = machine.Now;
            var i = Item(d);
            if (i.State != SoftwareStates.Waiting) continue;
            if (i.EarlyAt is not { } at)
            {
                var room = d.Deadline > now ? Math.Min(30, (d.Deadline.Value - now).TotalMinutes / 2) : 0;
                at = now.AddMinutes(room * (spread ?? Random.Shared.NextDouble)());
                Set(d, i.State, i.Message, i.Code, x => x with { EarlyAt = at });
            }
            if (at > now) { WakeAt(at); continue; }
            if (_next <= now) return;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var left = _next - now;
            limit.CancelAfter(left < TimeSpan.FromHours(6) ? left : TimeSpan.FromHours(6));
            lock (_gate) { if (_state.Policy?.Deployments.Contains(d) != true) { _next = now; return; } _early = limit; }
            try
            {
                foreach (var f in files) await Fetch(d, f.Name, f.Manifest, f.Size, limit.Token);
                Set(d, SoftwareStates.Waiting, i.Message + Here);
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { Set(d, SoftwareStates.Waiting, i.Message); _next = machine.Now; return; }
            catch (Exception e) when (e is SiteException or HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                log($"The files of deployment {d.Id} cannot be downloaded ahead yet: {(e is SiteException ? e : e.GetBaseException()).Message}");
                var again = machine.Now.AddHours(1);
                WakeAt(again);
                Set(d, SoftwareStates.Waiting, i.Message, null, x => x with { EarlyAt = again });
            }
            finally { lock (_gate) _early = null; }
            await Send(stop);
        }
    }

    void AskRestart(SoftwarePolicy p, Deployment d, Progress i)
    {
        if (!d.Restart && d.Sequence is null || i.Restarting) return;
        if (!d.AnyTime && (d.Required || d.Sequence is null) && p.Windows.Length > 0 && WindowCalendar.Look(p.Windows, machine.Now, machine.Zone, p.RestartMinutes) is (false, var next)) { if (next is { } at) WakeAt(at); return; }
        lock (_gate)
        {
            var already = _state.Items.Values.Any(x => x.Restarting && x.Boot is not null);
            _state.Items[d.Id] = i with { Restarting = true };
            if (already) return; // one countdown is enough
        }
        Save();
        // Whoever clicked it has read the warning and is waiting
        var minutes = d.Sequence is not null && !d.Required ? 1 : p.RestartMinutes;
        log($"The computer restarts in {minutes} minutes{(d.Sequence is null ? " to finish an installation" : " into Windows PE")}.");
        if (turn is not null) turn.RestartAt = machine.Now.AddMinutes(minutes);
        machine.Restart(minutes, d.Sequence?.Erases == true ? "Your organization installs Windows again on this computer. All programs and files on it are erased."
            : d.Sequence is not null ? "Your organization runs maintenance on this computer. Save your work." : "Your organization installed software that needs a restart. Save your work.");
    }

    // ---- Doing it ----

    sealed record Result(string State, int? Code, string? Message, bool Later = false);
    class DetectionException(string message) : Exception(message);
    sealed class NobodyException() : DetectionException(Nobody);
    const string Nobody = "Waiting for someone to sign in.";

    /// <summary>With nobody signed in, what is known about the last user stays.</summary>
    void Unclear(Deployment d, Progress i, DetectionException e)
    {
        if (e is not NobodyException) Fail(d, e.Message);
        else if (i.Request is not null || i.State is not (SoftwareStates.Succeeded or SoftwareStates.Available or SoftwareStates.Failed)) Set(d, SoftwareStates.Waiting, Nobody);
    }

    bool _working;
    DateTimeOffset _heldUntil;
    /// <summary>Keeps new installations from starting, because the agent is about to be replaced. Refused while one runs.</summary>
    public bool Hold(TimeSpan time) { lock (_gate) { if (_working) return false; if (turn is not null) turn.HeldUntil = machine.Now + time; _heldUntil = machine.Now + time; return true; } }

    async Task Attempt(Deployment d, CancellationToken stop, Func<Task<Result>> work)
    {
        lock (_gate)
        {
            if (_heldUntil > machine.Now && _heldUntil < machine.Now.AddHours(1)) { WakeAt(_heldUntil); return; }
            _working = true;
        }
        try
        {
            if (turn is not null) await turn.Gate.WaitAsync(stop); // Windows updates may be installing
            try { await AttemptNow(d, stop, work); } finally { turn?.Gate.Release(); }
        }
        finally { lock (_gate) _working = false; }
    }

    async Task AttemptNow(Deployment d, CancellationToken stop, Func<Task<Result>> work)
    {
        Result r;
        var began = machine.Now;
        try { r = await work(); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (NobodyException) { r = new(SoftwareStates.Waiting, null, Nobody, true); }
        catch (Exception e) when (e is DetectionException or TimeoutException or IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception or InvalidOperationException) { r = new(SoftwareStates.Failed, null, e.Message); }
        catch (Exception e) when (e is SiteException or HttpRequestException or OperationCanceledException) { r = new(SoftwareStates.Waiting, null, "The files cannot be downloaded yet: " + (e is SiteException ? e : e.GetBaseException()).Message, true); }
        if (r.State == SoftwareStates.Failed) Fail(d, r.Message, r.Code);
        else if (r.Later) { var at = machine.Now.AddMinutes(5); WakeAt(at); Set(d, r.State, r.Message, r.Code, x => x with { RetryAt = at }); }
        else if (r.State == SoftwareStates.RestartNeeded) { Set(d, r.State, r.Message, r.Code, x => x with { Boot = machine.BootTime, Request = null, Done = began }); if (_state.Policy is { } p) AskRestart(p, d, Item(d)); }
        else Set(d, r.State, r.Message, r.Code, x => x with { Request = null, Attempts = 0, RetryAt = null, Done = r.State == SoftwareStates.Succeeded ? began : x.Done });
        log($"Deployment {d.Id}: {r.State}{(r.Code is { } c ? $" (code {c})" : "")}. {r.Message}");
        await Send(stop);
    }

    /// <summary>Tries again after 1, 4 and 16 hours, then daily. What a person asked for is only tried once.</summary>
    void Fail(Deployment d, string? message, int? code = null)
    {
        DateTimeOffset at = default;
        Set(d, SoftwareStates.Failed, message, code, x => x with { Attempts = x.Attempts + 1, RetryAt = at = machine.Now.AddHours(Math.Min(24, Math.Pow(4, Math.Min(x.Attempts, 5)))), Request = null });
        if (d.Required) WakeAt(at);
    }

    async Task<bool> Detect(AppType t, CancellationToken stop)
    {
        if (t.AsUser && machine.User is null) throw new NobodyException();
        foreach (var r in t.Detection)
            try { if (!await machine.Detect(r, t.AsUser, stop)) return false; }
            catch (Exception e) when (!stop.IsCancellationRequested) { throw new DetectionException($"A detection rule of {t.Name} failed: {e.Message}"); }
        return t.Detection.Length > 0;
    }
    async Task<AppType?> Installed(AppDef app, CancellationToken stop) { foreach (var t in app.Types) if (await Detect(t, stop)) return t; return null; }

    async Task<Result> Install(SoftwarePolicy p, Deployment d, AppDef app, AppType type, MachineFacts facts, HashSet<int> path, CancellationToken stop)
    {
        if (!path.Add(app.Id)) return new(SoftwareStates.Failed, null, "The dependencies go in a circle.");
        var restart = false;
        foreach (var id in app.Needs)
        {
            if (p.Apps.FirstOrDefault(a => a.Id == id) is not { } need) return new(SoftwareStates.Failed, null, "A dependency is missing from the policy.");
            if (await Installed(need, stop) is not null) continue;
            if (need.Types.FirstOrDefault(t => Problem(t, facts) is null) is not { } fit) return new(SoftwareStates.Failed, null, $"It needs {need.Name}, which cannot be installed here. {string.Join(" ", need.Types.Select(t => Problem(t, facts)))}");
            var r = await Install(p, d, need, fit, facts, path, stop);
            if (r.State is not (SoftwareStates.Succeeded or SoftwareStates.RestartNeeded)) return r with { Message = $"It needs {need.Name}. {r.Message}" };
            if (r.State == SoftwareStates.RestartNeeded) restart = true;
        }
        foreach (var old in app.Supersedes.Where(s => s.Uninstall))
            if (p.Apps.FirstOrDefault(a => a.Id == old.App) is { } gone && await Installed(gone, stop) is { } was)
            {
                var r = await Remove(d, gone, was, stop);
                if (r.State is not (SoftwareStates.Succeeded or SoftwareStates.RestartNeeded)) return r with { Message = $"The earlier {gone.Name} {gone.Version} could not be removed. {r.Message}" };
                if (r.State == SoftwareStates.RestartNeeded) restart = true;
            }
        var done = Finished(await Execute(d, app.Name, type.HasContent, type.Manifest, type.Size, type.Install, type.TimeoutMinutes, stop, type.AsUser), type.SuccessCodes, type.RestartCodes);
        path.Remove(app.Id);
        // After a code that asks for a restart, detection may only succeed later
        if (done.State == SoftwareStates.Succeeded && !await Detect(type, stop)) return new(SoftwareStates.Failed, done.Code, "The installation reported success, but the detection rules do not find the application.");
        return done.State == SoftwareStates.Succeeded && restart ? done with { State = SoftwareStates.RestartNeeded, Message = "Restart the computer to finish." } : done;
    }

    async Task<Result> Remove(Deployment d, AppDef app, AppType type, CancellationToken stop)
    {
        if (type.Uninstall is null) return new(SoftwareStates.Failed, null, $"{app.Name} has no uninstall command.");
        var r = Finished(await Execute(d, app.Name, type.HasContent, type.Manifest, type.Size, type.Uninstall, type.TimeoutMinutes, stop, type.AsUser), type.SuccessCodes, type.RestartCodes);
        return r.State == SoftwareStates.Succeeded && await Detect(type, stop) ? new(SoftwareStates.Failed, r.Code, "The uninstall command reported success, but the application is still found.") : r;
    }

    const int InstallerBusy = 1618;
    static Result Finished(int? code, int[] success, int[] restart) => code switch
    {
        null => new(SoftwareStates.Waiting, null, "The site is still preparing the files.", true),
        InstallerBusy when !success.Contains(InstallerBusy) => new(SoftwareStates.Waiting, code, "Another installation is running.", true),
        { } c when restart.Contains(c) => new(SoftwareStates.RestartNeeded, code, "Restart the computer to finish."),
        { } c when success.Contains(c) => new(SoftwareStates.Succeeded, code, null),
        _ => new(SoftwareStates.Failed, code, Explain(code.Value))
    };
    static string Explain(int code)
    {
        var text = code is > 0 and < 16000 && OperatingSystem.IsWindows() ? new System.ComponentModel.Win32Exception(code).Message : "";
        return $"The command ended with code {code}.{(text.Length > 0 && !text.StartsWith("Unknown error") ? " If this is a Windows code, it means: " + text : "")}";
    }

    /// <summary>Downloads the files if there are any, then runs the command in their folder. Null means the content is not ready on the site.</summary>
    async Task<int?> Execute(Deployment d, string name, bool hasContent, string? manifest, long size, string command, int minutes, CancellationToken stop, bool user = false)
    {
        if (user && machine.User is null) throw new NobodyException();
        var folder = Path.Combine(dir, "cache", "empty");
        if (hasContent)
        {
            if (manifest is null) return null;
            folder = await Fetch(d, name, manifest, size, stop);
        }
        else Directory.CreateDirectory(folder);
        Set(d, SoftwareStates.Running, name);
        await Send(stop);
        log($"Running the command for {name}.");
        return await machine.Run(command, folder, TimeSpan.FromMinutes(minutes), user, stop);
    }

    string Folder(string manifest) => Path.Combine(dir, "cache", manifest);

    async Task<string> Fetch(Deployment d, string name, string manifest, long size, CancellationToken stop)
    {
        var folder = Folder(manifest);
        if (File.Exists(folder + ".ready")) return folder;
        Set(d, SoftwareStates.Downloading, name);
        await Send(stop);
        using var site = connect();
        var access = await site.Locate(manifest, stop);
        Exception? last = null;
        foreach (var at in access.Locations)
            try
            {
                var source = open(access, at);
                using var _ = source as IDisposable;
                var shown = -1L;
                await ContentDownload.Run(_store, source, manifest, null, done =>
                {
                    var part = size > 0 ? Math.Min(100, done * 100 / size) : 100;
                    // Only for Software Center; the site hears about the state, not about each percent
                    if (Interlocked.Exchange(ref shown, part) != part) lock (_gate) if (_state.Items.GetValueOrDefault(d.Id) is { State: SoftwareStates.Downloading } i) _state.Items[d.Id] = i with { Message = $"{name}: {part}%" };
                }, null, stop);
                log($"Downloaded {name} ({size >> 20} MB) from {at.Host}:{at.Port}.");
                last = null;
                break;
            }
            catch (Exception e) when (!stop.IsCancellationRequested) { last = e; log($"Downloading {name} from {at.Host}:{at.Port} failed: {e.GetBaseException().Message}"); }
        if (last is not null || access.Locations.Length == 0) throw new HttpRequestException(last?.GetBaseException().Message ?? "No distribution point has them.");

        var m = _store.ReadManifest(manifest) ?? throw new IOException("The downloaded files are damaged.");
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        foreach (var f in m.Files)
        {
            var path = Path.Combine([folder, .. f.Path.Split('/')]); // names were checked when the list was read
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            foreach (var c in f.Chunks)
            {
                var data = await File.ReadAllBytesAsync(_store.PathOf(c.Hash), stop);
                if (ChunkStore.Hash(data) != c.Hash) { _store.Delete(c.Hash); throw new IOException("A downloaded part was damaged on disk."); }
                await output.WriteAsync(data, stop);
            }
        }
        await File.WriteAllTextAsync(folder + ".ready", "", stop);
        foreach (var c in m.DistinctChunks()) _store.Delete(c.Hash);
        return folder;
    }

    /// <summary>Files stay while something may still need them, for example a retry, and go once everything that uses them has finished.</summary>
    void CleanCache(SoftwarePolicy p)
    {
        var cache = new DirectoryInfo(Path.Combine(dir, "cache"));
        if (!cache.Exists) return;
        var keep = new HashSet<string>();
        lock (_gate)
            foreach (var d in p.Deployments.Where(d => _state.Items.GetValueOrDefault(d.Id) is { State: SoftwareStates.Failed or SoftwareStates.Waiting or SoftwareStates.Downloading or SoftwareStates.Running }))
            {
                if (d.Program?.Manifest is { } m) keep.Add(m);
                var want = new Queue<int>(d.App is { } a ? [a] : []);
                for (var seen = new HashSet<int>(); want.TryDequeue(out var id);)
                    if (seen.Add(id) && p.Apps.FirstOrDefault(x => x.Id == id) is { } app)
                    {
                        foreach (var t in app.Types) if (t.Manifest is not null) keep.Add(t.Manifest);
                        foreach (var n in app.Needs.Concat(app.Supersedes.Select(s => s.App))) want.Enqueue(n);
                    }
            }
        try
        {
            foreach (var e in cache.EnumerateFileSystemInfos())
                if (ChunkStore.IsHash(Path.GetFileNameWithoutExtension(e.Name)) && !keep.Contains(Path.GetFileNameWithoutExtension(e.Name))) { if (e is DirectoryInfo f) f.Delete(true); else e.Delete(); }
            _store.DeleteUnused(keep);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log("Old downloads could not be deleted yet: " + e.Message); }
    }
}

static class WindowCalendar
{
    /// <summary>Is a window open now with enough time left, and if not, when does the next long enough one start?</summary>
    public static (bool Open, DateTimeOffset? Next) Look(MaintenanceWindow[] windows, DateTimeOffset now, TimeZoneInfo zone, int minutes)
    {
        DateTimeOffset? next = null;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        foreach (var w in windows.Where(w => w.Minutes >= minutes))
            for (var day = -1; day <= 8; day++) // yesterday's window may run past midnight
            {
                var date = today.AddDays(day);
                if ((w.Days & 1 << (int)date.DayOfWeek) == 0) continue;
                var local = date.ToDateTime(TimeOnly.MinValue).AddMinutes(w.Start);
                while (zone.IsInvalidTime(local)) local = local.AddMinutes(15); // the hour that is skipped in spring
                var start = new DateTimeOffset(local, zone.GetUtcOffset(local));
                if (start <= now && now.AddMinutes(minutes) <= start.AddMinutes(w.Minutes)) return (true, null);
                if (start > now && (next is null || start < next)) next = start;
            }
        return (false, next);
    }
}

static class RepeatCalendar
{
    /// <summary>The latest turn that has begun, and the one after it. Turns that were missed are not made up for one by one.</summary>
    public static (DateTimeOffset Last, DateTimeOffset Next) Look(RepeatRule rule, DateTimeOffset first, DateTimeOffset now, TimeZoneInfo zone)
    {
        var start = TimeZoneInfo.ConvertTime(first, zone).DateTime;
        var every = Math.Max(1, rule.Every);
        DateTimeOffset Turn(int n)
        {
            var local = rule.Unit switch { "months" => start.AddMonths(n * every), "weeks" => start.AddDays(7 * n * every), _ => start.AddDays(n * every) };
            while (zone.IsInvalidTime(local)) local = local.AddMinutes(15); // the hour that is skipped in spring
            return new(local, zone.GetUtcOffset(local));
        }
        var days = (now - first).TotalDays / every;
        var n = Math.Max(0, (int)(days / (rule.Unit switch { "months" => 31, "weeks" => 7, _ => 1 })) - 1); // at or before the right one
        while (Turn(n + 1) <= now) n++;
        return (Turn(n), Turn(n + 1));
    }
}
