using Dapper;

namespace OpenSite.Server;

/// <summary>Applies schema upgrades at start, then runs the once-a-minute housekeeping.</summary>
public sealed class Maintenance(Database data, Pki pki, Listener listener, ContentLibrary library, ILogger<Maintenance> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var ready = false;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (data.IsConfigured)
                {
                    await using var db = await data.Open(stop);
                    if (!ready)
                    {
                        await Database.Migrate(db);
                        await SetupEngine.SyncRoles(db);
                        await ContentLocator.AddBuiltIn(db, data.Config!.HostName, listener.Port);
                        await db.ExecuteAsync("update distribution_point set port = @Port where built_in", listener);
                        await db.ExecuteAsync("update remote_install set state = 'Failed', log = log || 'The site server was restarted during the installation.', finished_at = now() where state = 'Running'");
                        pki.Ensure(data.Config!.HostName);
                        await Database.Status(db, "Information", "Site server", $"Site server {Info.Version} started.");
                        ready = true;
                        data.MarkUpgraded();
                    }
                    await db.ExecuteAsync("update site_system set last_seen = now(), version = @Version, platform = @Platform where lower(host_name) = lower(@HostName)", new { Info.Version, Info.Platform, data.Config!.HostName });
                    await db.ExecuteAsync("delete from device_action where completed_at < now() - interval '30 days'; delete from enrollment_token where expires_at < now() - interval '30 days'; delete from remote_install where finished_at < now() - interval '90 days' and dp_id is null");
                    await OsdService.Expire(db);
                    await Captures.Clean(db, library);
                    await Api.UpdateCatalog.Clean(db);
                    await db.ExecuteAsync("delete from session where expires_at < now() or last_seen < now() - interval '1 day'");
                    if (pki.SiteCertificate.NotAfter < DateTime.Now.AddDays(30)) pki.Ensure(data.Config.HostName);
                }
            }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogError(e, "Maintenance failed; will retry"); }
            try { await Task.Delay(ready ? TimeSpan.FromMinutes(1) : TimeSpan.FromSeconds(5), stop); } catch (OperationCanceledException) { }
        }
    }
}
