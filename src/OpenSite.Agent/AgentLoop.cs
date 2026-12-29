using System.Net;
using System.Security.Cryptography;
using OpenSite.Protocol;

namespace OpenSite.Agent;

static class AgentLoop
{
    /// <summary>Returns when it should stop, or when a task sequence was started that runs in this Windows.</summary>
    public static async Task Run(AgentState state, CancellationToken end)
    {
        using var both = CancellationTokenSource.CreateLinkedTokenSource(end);
        var stop = both.Token;
        // Command lines and downloads are kept away from ordinary users
        var folder = Path.Combine(AgentState.Dir, "software");
        PrivateFiles.CreateFolder(folder);
        var turn = new Turn();
        var software = new SoftwareEngine(new Machine(folder), folder, state.Connect, (access, at) => SiteClient.ForContent(at, state.Authority, state.Identity, access.Ticket), Log.Write,
            async (deployment, ct) => { if (await OsdHost.Begin(state, deployment, ct)) return true; both.CancelAfter(2000); return false; }, turn: turn);
        software.Load();
        var updates = new UpdateEngine(new Machine(folder), new WindowsUpdates(folder), folder, turn, async (r, ct) => { using var site = state.Connect(); await site.ReportUpdates(r, ct); }, Log.Write);
        updates.Load();
        await Task.WhenAll(Connect(state, software, updates, stop), software.Run(stop), updates.Run(stop), CenterPipe.Run(software, updates, state.File.SiteCode, stop));
    }

    static async Task Connect(AgentState state, SoftwareEngine software, UpdateEngine updates, CancellationToken stop)
    {
        Log.Write($"Agent {AgentState.Version} started for site {state.File.SiteCode} at {state.File.Server}:{state.File.Port}.");
        AgentUpgrade.Clean();
        var failures = 0;
        var completed = new List<long>();
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await state.RenewIfDue(stop);
                using var site = state.Connect();
                while (true)
                {
                    var user = InventoryCollector.SignedInUser();
                    var next = await CheckIn(state, site, software, updates, completed, stop);
                    if (failures > 0) Log.Write("The site server can be reached again.");
                    failures = 0;
                    // Some software is meant for certain users, so another one signing in is worth asking for
                    while (DateTimeOffset.UtcNow < next && !await site.Wait(stop) && InventoryCollector.SignedInUser() == user) await Task.Delay(1000, stop);
                    if (state.Identity.NotAfter < DateTime.Now.AddDays(60)) break;
                }
            }
            catch (Exception) when (stop.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                failures++;
                if (failures is 1 or 10 || failures % 100 == 0) Log.Write($"The site server cannot be used right now: {(e is SiteException ? e : e.GetBaseException()).Message}");
                // Waits longer each time, with some randomness so that many agents do not all return at once
                var seconds = Math.Min(e is SiteException { Status: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized } ? 900 : 300, 5 * Math.Pow(2, Math.Min(failures, 10)));
                try { await Task.Delay(TimeSpan.FromSeconds(seconds * (0.5 + Random.Shared.NextDouble() / 2)), stop); } catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Fetches and carries out the current policy. Returns when to check in again.</summary>
    static async Task<DateTimeOffset> CheckIn(AgentState state, SiteClient site, SoftwareEngine software, UpdateEngine updates, List<long> completed, CancellationToken stop)
    {
        for (var round = 0; ; round++)
        {
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            var done = completed.ToArray();
            var signed = await site.CheckIn(new(nonce, AgentState.Version, Environment.MachineName, InventoryCollector.Domain(), InventoryCollector.SignedInUser(), InventoryCollector.Addresses(), done, InventoryCollector.AdSite(), AgentUpgrade.Problem), stop);
            var policy = Trust.Open(signed, state.Authority, state.File.DeviceId, nonce);
            completed.RemoveAll(done.Contains);
            if (policy.Software is { } wanted) software.Update(wanted, policy.Actions.Any(a => a.Type == ActionTypes.Policy));
            if (policy.Updates is { } ring) updates.Update(ring, policy.Actions.Any(a => a.Type == ActionTypes.Updates));
            var requested = policy.Actions.Any(a => a.Type == ActionTypes.Inventory);
            if (requested || state.File.LastInventory is not { } last || DateTimeOffset.UtcNow - last > TimeSpan.FromHours(policy.InventoryHours) || last > DateTimeOffset.UtcNow)
            {
                await site.SendInventory(InventoryCollector.Collect(Log.Write), stop);
                state.File = state.File with { LastInventory = DateTimeOffset.UtcNow };
                state.Save();
                Log.Write("Inventory sent.");
            }
            completed.AddRange(policy.Actions.Where(a => a.Type is ActionTypes.Inventory or ActionTypes.Policy or ActionTypes.Updates).Select(a => a.Id));
            // Reports finished requests straight away, but never loops on them
            if (completed.Count > 0 && round == 0) continue;
            var next = DateTimeOffset.UtcNow.AddMinutes(Math.Clamp(policy.CheckInMinutes, 1, 1440));
            return policy.Upgrade is { } newer && await AgentUpgrade.Consider(state, site, newer, policy.UpgradeWithin, time => !updates.Working && software.Hold(time), stop) is { } again && again < next ? again : next;
        }
    }
}
