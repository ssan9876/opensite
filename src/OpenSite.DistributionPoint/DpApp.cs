using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using OpenSite.Protocol;

namespace OpenSite.DistributionPoint;

/// <summary>Keeps in touch with the site server: reports progress and fetches the signed list of assigned content.</summary>
sealed class SiteLink(DpState state, ContentWorker worker, DpBoot boot, DpUpgrade upgrade, ILogger<SiteLink> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stop) => Task.WhenAll(Task.Run(() => worker.Run(stop), stop), Task.Run(() => Talk(stop), stop), Task.Run(() => boot.Service.Run(stop), stop));
    PxeSettings? _pxe;
    string? _reported;

    async Task BootChanged(CancellationToken stop) { try { while (boot.Status(_pxe is not null) == _reported) await Task.Delay(1000, stop); } catch (OperationCanceledException) { } }

    async Task Talk(CancellationToken stop)
    {
        log.LogInformation("Distribution point {Version} for site {Site} at {Server}:{Port}", DpState.Version, state.Config.SiteCode, state.Config.Server, state.Config.Port);
        DpUpgrade.Clean();
        for (var failures = 0; !stop.IsCancellationRequested;)
        {
            try
            {
                await state.RenewIfDue(stop);
                using var site = state.Connect();
                while (true)
                {
                    var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                    Directory.CreateDirectory(state.Config.Content);
                    var (free, total) = ContentDownload.FreeSpace(state.Config.Content) ?? (0, 0);
                    var signed = await site.CheckInDp(new(nonce, DpState.Version, DpState.Platform, state.Config.ListenPort, free, total, worker.Statuses(), _reported = boot.Status(_pxe is not null), upgrade.Problem), stop);
                    var policy = Trust.OpenDp(signed, state.Authority, state.Config.DpId, nonce);
                    worker.Apply(policy);
                    _pxe = policy.Pxe;
                    // Only images that are completely here can be started
                    await boot.Apply(_pxe is { } p ? p with { Images = p.Images.Where(i => worker.Holds(i.Manifest)).ToArray() } : null, site, stop);
                    await upgrade.Consider(policy.Upgrade, site, stop);
                    if (failures > 0) log.LogInformation("The site server can be reached again");
                    failures = 0;
                    if (state.Identity.NotAfter < DateTime.Now.AddDays(60)) break;
                    await Task.Delay(1000, stop);
                    if (worker.Busy) { await Task.Delay(1000, stop); continue; }
                    using var pause = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    var wait = site.WaitDp(pause.Token);
                    await Task.WhenAny(wait, worker.Changed(pause.Token), BootChanged(pause.Token));
                    pause.Cancel();
                    try { await wait; } catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
                }
            }
            catch (Exception) when (stop.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                failures++;
                var refused = e is SiteException { Status: HttpStatusCode.Unauthorized };
                if (failures is 1 or 10 || failures % 100 == 0) log.LogWarning("The site server cannot be used right now: {Message}", (e is SiteException ? e : e.GetBaseException()).Message);
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(refused ? 900 : 60, 2 * Math.Pow(2, Math.Min(failures, 10))) * (0.5 + Random.Shared.NextDouble() / 2)), stop); } catch (OperationCanceledException) { return; }
            }
        }
    }
}

public static class DpApp
{
    public static WebApplication Build(DpState state, TimeProvider? clock = null)
    {
        var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        b.Services.AddWindowsService(o => o.ServiceName = Installer.Service);
        b.Services.AddSystemd();
        b.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        b.Services.AddSingleton(state).AddSingleton(clock ?? TimeProvider.System).AddSingleton<ContentWorker>().AddSingleton<DpUpgrade>().AddSingleton<DpBoot>().AddHostedService<SiteLink>();
        b.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 0;
            k.ListenAnyIP(state.Config.ListenPort, l => l.UseHttps(new TlsHandshakeCallbackOptions
            {
                OnConnection = _ => ValueTask.FromResult(new System.Net.Security.SslServerAuthenticationOptions
                {
                    ServerCertificate = state.Identity, ClientCertificateRequired = true,
                    RemoteCertificateValidationCallback = (_, cert, _, _) => cert is null || cert is X509Certificate2 c && Trust.IssuedBy(c, state.Authority, Trust.ClientAuth)
                })
            }));
        });
        var app = b.Build();
        var worker = app.Services.GetRequiredService<ContentWorker>();
        var upgrade = app.Services.GetRequiredService<DpUpgrade>();
        var gate = new TicketGate(() => state.Authority);
        // Devices ask for /content/{manifest} and /content/{manifest}/{chunk}
        app.Run(async c =>
        {
            var part = c.Request.Path.Value!.Split('/');
            if (!HttpMethods.IsGet(c.Request.Method) || part.Length is not (3 or 4) || part[1] != "content") { c.Response.StatusCode = 404; return; }
            if (!gate.Allows(c.Request.Headers[TicketGate.Header], c.Connection.ClientCertificate, part[2])) { c.Response.StatusCode = 403; return; }
            var file = part.Length == 4 ? worker.Manifests.Find(part[2], part[3]) : ChunkStore.IsHash(part[2]) && worker.Store.Has(part[2]) ? worker.Store.PathOf(part[2]) : null;
            if (file is null) { c.Response.StatusCode = 404; return; }
            upgrade.Used();
            c.Response.ContentType = "application/octet-stream";
            await c.Response.SendFileAsync(file, c.RequestAborted);
        });
        return app;
    }
}
