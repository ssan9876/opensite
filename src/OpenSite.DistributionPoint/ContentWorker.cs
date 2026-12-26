using System.Collections.Concurrent;
using OpenSite.Protocol;

namespace OpenSite.DistributionPoint;

/// <summary>Makes the stored content match what the site assigned: one package at a time it downloads, checks and removes.</summary>
public sealed class ContentWorker(DpState state, ILogger<ContentWorker> log, TimeProvider clock)
{
    readonly Lock _gate = new();
    readonly SemaphoreSlim _work = new(0), _changed = new(0);
    readonly ConcurrentDictionary<int, (string State, long Done, string? Message)> _live = new();
    readonly Dictionary<int, (int Failures, DateTimeOffset Next)> _retry = [];
    readonly Dictionary<int, Held> _held = state.LoadHeld();
    readonly Throttle _throttle = new(clock);
    DpPolicy? _policy;
    (DpItem Item, CancellationTokenSource Stop)? _current;
    public ChunkStore Store { get; } = new(Path.Combine(state.Config.Content, "store"));
    public ManifestCache Manifests => field ??= new(Store);
    public bool Busy => _current is not null;

    static void Signal(SemaphoreSlim s) { if (s.CurrentCount == 0) s.Release(); }
    /// <summary>Completes when there is news to report to the site.</summary>
    public Task Changed(CancellationToken ct) => _changed.WaitAsync(ct);

    public void Apply(DpPolicy p)
    {
        lock (_gate)
        {
            foreach (var i in p.Items)
                if (_policy?.Items.FirstOrDefault(x => x.Package == i.Package) is not { } old || old.Manifest != i.Manifest || old.ValidateNo != i.ValidateNo) _retry.Remove(i.Package);
            _policy = p;
            _throttle.Rate = p.LimitMbps is { } m ? m * 125_000L : null;
            if (_current is { } c && !p.Items.Any(i => i.Package == c.Item.Package && i.Manifest == c.Item.Manifest)) c.Stop.Cancel();
        }
        Signal(_work);
    }

    public bool Holds(string manifest) { lock (_gate) return _held.Values.Any(h => h.Manifest == manifest); }

    public DpItemStatus[] Statuses()
    {
        lock (_gate)
            return (_policy?.Items ?? []).Select(i =>
            {
                var held = _held.GetValueOrDefault(i.Package);
                var complete = held?.Manifest == i.Manifest;
                var (text, done, message) = _live.TryGetValue(i.Package, out var l) ? l : complete ? (DpStates.Complete, i.Size, held!.Note) : (DpStates.Waiting, 0, null);
                return new DpItemStatus(i.Package, i.Manifest, text, done, message, held?.ValidateNo ?? 0, held?.Validated);
            }).ToArray();
    }

    void Show(int package, string text, long done, string? message = null)
    {
        var news = !_live.TryGetValue(package, out var old) || old.State != text || old.Message != message;
        _live[package] = (text, done, message);
        if (news) Signal(_changed);
    }

    void Keep(int package, Held? held)
    {
        lock (_gate)
        {
            if (held is null) _held.Remove(package); else _held[package] = held;
            state.SaveHeld(_held);
        }
    }

    public async Task Run(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            DpItem? item = null;
            var validate = false;
            var wait = TimeSpan.FromMinutes(1);
            try
            {
                int[] gone = [];
                lock (_gate)
                {
                    if (_policy is { } p)
                    {
                        var now = clock.GetUtcNow();
                        gone = _held.Keys.Where(k => p.Items.All(i => i.Package != k)).ToArray();
                        var open = p.Items.Where(i => !_retry.TryGetValue(i.Package, out var r) || r.Next <= now).ToList();
                        item = open.FirstOrDefault(i => _held.GetValueOrDefault(i.Package)?.Manifest != i.Manifest);
                        if (item is null && (item = open.FirstOrDefault(i => _held[i.Package] is var h && (h.ValidateNo < i.ValidateNo || h.Validated is not { } v || now - v > TimeSpan.FromDays(p.ValidateDays)))) is not null) validate = true;
                        if (_retry.Count > 0 && _retry.Values.Min(r => r.Next) - now is var next && next < wait) wait = next > TimeSpan.Zero ? next : TimeSpan.Zero;
                        if (item is not null) _current = (item, CancellationTokenSource.CreateLinkedTokenSource(stop));
                    }
                }
                foreach (var k in gone) { Keep(k, null); _live.TryRemove(k, out _); log.LogInformation("Package {Package} is no longer assigned and was removed", k); }
                if (gone.Length > 0) Clean();
                if (item is null) { await _work.WaitAsync(wait, stop); continue; }
                if (validate) await Validate(item, _current!.Value.Stop.Token); else await Download(item, _current!.Value.Stop.Token);
                lock (_gate) _retry.Remove(item.Package);
                _live.TryRemove(item.Package, out _);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (OperationCanceledException) when (item is not null) { _live.TryRemove(item.Package, out _); Clean(); } // reassigned while it was being worked on
            catch (Exception e) when (item is not null)
            {
                var failures = _retry.GetValueOrDefault(item.Package).Failures + 1;
                lock (_gate) _retry[item.Package] = (failures, clock.GetUtcNow() + TimeSpan.FromSeconds(Math.Min(900, 10 * Math.Pow(2, Math.Min(failures - 1, 10)))));
                var message = e is HttpRequestException h ? $"The site server cannot be reached. {h.GetBaseException().Message}" : e.Message;
                log.LogWarning("{Name}: {Message}", item.Name, message);
                Show(item.Package, DpStates.Failed, _live.GetValueOrDefault(item.Package).Done, message);
            }
            finally
            {
                lock (_gate) { _current?.Stop.Dispose(); _current = null; }
                if (item is not null) Signal(_changed);
            }
        }
    }

    void Clean()
    {
        string[] keep;
        lock (_gate) keep = [.. _held.Values.Select(h => h.Manifest).OfType<string>(), .. _policy?.Items.Select(i => i.Manifest) ?? []];
        var freed = Store.DeleteUnused(keep.Distinct());
        if (freed > 0) log.LogInformation("Freed {Size} MB", freed >> 20);
    }

    bool HoursOpen()
    {
        if (_policy is not { HoursStart: { } from, HoursEnd: { } to } || from == to) return true;
        var h = clock.GetLocalNow().Hour;
        return from < to ? h >= from && h < to : h >= from || h < to;
    }

    async Task Download(DpItem item, CancellationToken ct)
    {
        using var site = state.Connect();
        long done = 0;
        async Task Allowed(CancellationToken stop)
        {
            while (!HoursOpen())
            {
                Show(item.Package, DpStates.Waiting, Interlocked.Read(ref done), $"Waiting for the transfer hours, {_policy!.HoursStart}:00 to {_policy.HoursEnd}:00.");
                await Task.Delay(TimeSpan.FromSeconds(5), clock, stop);
            }
            Show(item.Package, DpStates.Downloading, Interlocked.Read(ref done));
        }
        Show(item.Package, DpStates.Downloading, 0);
        await ContentDownload.Run(Store, site, item.Manifest, _throttle, n => { Interlocked.Exchange(ref done, n); Show(item.Package, DpStates.Downloading, n); }, Allowed, ct);
        var old = _held.GetValueOrDefault(item.Package);
        Keep(item.Package, new(item.Manifest, clock.GetUtcNow(), item.ValidateNo, old is { Manifest: null } ? old.Note : null));
        log.LogInformation("{Name} is complete", item.Name);
        if (old?.Manifest is { } previous) { Manifests.Forget(previous); Clean(); }
    }

    async Task Validate(DpItem item, CancellationToken ct)
    {
        Show(item.Package, DpStates.Validating, 0);
        var bad = 0;
        if (Store.ReadManifest(item.Manifest) is { } m)
        {
            long done = 0;
            foreach (var c in m.DistinctChunks())
            {
                if (!await Store.Verify(c.Hash, ct)) { Store.Delete(c.Hash); bad++; }
                Show(item.Package, DpStates.Validating, done += c.Size);
            }
        }
        else { Store.Delete(item.Manifest); bad++; }
        var held = _held[item.Package];
        if (bad > 0) log.LogWarning("{Name}: {Count} damaged parts were found and will be downloaded again", item.Name, bad);
        Keep(item.Package, bad > 0 ? held with { Manifest = null, ValidateNo = item.ValidateNo, Note = $"{bad} damaged {(bad == 1 ? "part was" : "parts were")} found and replaced on {clock.GetUtcNow():yyyy-MM-dd}." }
            : new(held.Manifest, clock.GetUtcNow(), item.ValidateNo));
    }
}
