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
        var software = new SoftwareEngine(new Machine(folder), folder, state.Connect, (access, at) => SiteClient.ForContent(at, state.Authority, state.Identity, access.Ticket), Log.Write,
            async (deployment, ct) => { if (await OsdHost.Begin(state, deployment, ct)) return true; both.CancelAfter(2000); return false; });
        software.Load();
        await Task.WhenAll(Connect(state, software, stop), software.Run(stop), CenterPipe.Run(software, state.File.SiteCode, stop));
    }

    static async Task Connect(AgentState state, SoftwareEngine software, CancellationToken stop)
    {
        Log.Write($"Agent {AgentState.Version} started for site {state.File.SiteCode} at {state.File.Server}:{state.File.Port}.");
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
                    var minutes = await CheckIn(state, site, software, completed, stop);
                    if (failures > 0) Log.Write("The site server can be reached again.");
                    failures = 0;
                    var next = DateTimeOffset.UtcNow.AddMinutes(minutes);
                    while (DateTimeOffset.UtcNow < next && !await site.Wait(stop)) await Task.Delay(1000, stop);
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

    /// <summary>Fetches and carries out the current policy. Returns the minutes until the next check-in.</summary>
    static async Task<int> CheckIn(AgentState state, SiteClient site, SoftwareEngine software, List<long> completed, CancellationToken stop)
    {
        for (var round = 0; ; round++)
        {
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            var done = completed.ToArray();
            var signed = await site.CheckIn(new(nonce, AgentState.Version, Environment.MachineName, InventoryCollector.Domain(), InventoryCollector.SignedInUser(), InventoryCollector.Addresses(), done, InventoryCollector.AdSite()), stop);
            var policy = Trust.Open(signed, state.Authority, state.File.DeviceId, nonce);
            completed.RemoveAll(done.Contains);
            if (policy.Software is { } wanted) software.Update(wanted, policy.Actions.Any(a => a.Type == ActionTypes.Policy));
            var requested = policy.Actions.Any(a => a.Type == ActionTypes.Inventory);
            if (requested || state.File.LastInventory is not { } last || DateTimeOffset.UtcNow - last > TimeSpan.FromHours(policy.InventoryHours) || last > DateTimeOffset.UtcNow)
            {
                await site.SendInventory(InventoryCollector.Collect(Log.Write), stop);
                state.File = state.File with { LastInventory = DateTimeOffset.UtcNow };
                state.Save();
                Log.Write("Inventory sent.");
            }
            completed.AddRange(policy.Actions.Where(a => a.Type is ActionTypes.Inventory or ActionTypes.Policy).Select(a => a.Id));
            // Reports finished requests straight away, but never loops on them
            if (completed.Count == 0 || round > 0) return Math.Clamp(policy.CheckInMinutes, 1, 1440);
        }
    }
}
