using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using OpenSite.Protocol;

namespace OpenSite.Server.Api;

/// <summary>What distribution points talk to, plus the content that the site server hands out itself.</summary>
public static class DpApi
{
    const int WaitSeconds = 50;
    static CurrentDevice Me(this HttpContext c) => (CurrentDevice)c.Items["dp"]!;

    public static async Task Gate(HttpContext c, Func<Task> next)
    {
        var data = c.RequestServices.GetRequiredService<Database>();
        IResult? no = null;
        if (!data.IsConfigured) no = Auth.Problem(409, "This server has not been set up yet.");
        else if (c.GetEndpoint()?.Metadata.GetMetadata<AnonymousApi>() is null)
        {
            if (c.Connection.ClientCertificate is not { } cert) no = Auth.Problem(401, "A distribution point certificate is needed.");
            else
            {
                await using var db = await data.Open(c.RequestAborted);
                var d = await db.QuerySingleOrDefaultAsync<(int Id, Guid Uid, string Name)?>("update distribution_point d set last_seen = now() from site_system s where s.id = d.system_id and d.key_hash = @hash returning d.id, d.uid, s.host_name", new { hash = Trust.KeyHash(cert.PublicKey) });
                if (d is { } dp) c.Items["dp"] = new CurrentDevice(dp.Id, dp.Uid, dp.Name); else no = Auth.Problem(401, "This distribution point was deleted from the site.");
            }
        }
        if (no is not null) await no.ExecuteAsync(c); else await next();
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/download/{name}", (string name) => AgentPackages.OpenFile(name) is { } s ? Results.File(s, "application/octet-stream", name) : Auth.Problem(404, "This server build does not include that program."));

        // The site server as a distribution point. ClientApi.Gate has checked the device; the ticket says what it may download.
        TicketGate? gate = null;
        app.MapGet("/content/{manifest}", (string manifest, HttpContext c, Pki pki, ContentLibrary library) => Send(c, pki, library, manifest, null));
        app.MapGet("/content/{manifest}/{chunk}", (string manifest, string chunk, HttpContext c, Pki pki, ContentLibrary library) => Send(c, pki, library, manifest, chunk));
        IResult Send(HttpContext c, Pki pki, ContentLibrary library, string manifest, string? chunk) =>
            (gate ??= new(() => pki.CaPublic)).Allows(c.Request.Headers[TicketGate.Header], c.Connection.ClientCertificate, manifest) ? Serve(library, manifest, chunk) : Auth.Problem(403, "This computer has no permission to download this content.");

        var dp = app.MapGroup("/dp");
        dp.Map("/{**rest}", () => Auth.Problem(404, "Not found.")).WithMetadata(new AnonymousApi());

        dp.MapPost("/enroll", async (DpEnrollRequest r, HttpContext c, Database data, Pki pki) =>
        {
            if (r.Token is not { Length: > 0 and <= 200 } || r.Csr is null) return Auth.Problem(400, "The request is not valid.");
            PublicKey key;
            try { key = Pki.ReadRequest(r.Csr); } catch (CryptographicException) { return Auth.Problem(400, "The certificate request is not valid."); }
            await using var db = await data.Open();
            await using var tx = await db.BeginTransactionAsync();
            var row = await db.QuerySingleOrDefaultAsync<(int Id, Guid Uid, int System)?>("""
                update distribution_point set key_hash = @key, token_hash = null, token_expires = null, last_seen = now() where token_hash = @token and token_expires > now() and not built_in returning id, uid, system_id
                """, new { key = Trust.KeyHash(key), token = ClientApi.HashToken(r.Token) }, tx);
            if (row is not { } d) return Auth.Problem(403, "The installation token is not valid, has expired or was already used. Create a new install command in the console.");
            var name = await db.ExecuteScalarAsync<string>("update site_system set platform = @Platform, version = @Version, last_seen = now() where id = @System returning host_name", new { d.System, Platform = Inventory.Text(r.Platform, 40), Version = Inventory.Text(r.Version, 32) }, tx);
            await db.ExecuteAsync("insert into audit_log (user_name, action, object_type, object_name, client_ip) values ('distribution point', 'Join site', 'Distribution point', @name, @ip)", new { name, ip = c.Connection.RemoteIpAddress?.ToString() ?? "" }, tx);
            var certificate = pki.IssueDistributionPoint(key, d.Uid);
            await tx.CommitAsync();
            await Database.Status(db, "Information", "Distribution manager", $"Distribution point {name} joined the site.");
            return Results.Ok(new EnrollResponse(d.Uid, data.Config!.SiteCode, certificate));
        }).WithMetadata(new AnonymousApi());

        dp.MapPost("/renew", (RenewRequest r, HttpContext c, Pki pki) =>
        {
            PublicKey key;
            try { key = Pki.ReadRequest(r.Csr); } catch (CryptographicException) { return Auth.Problem(400, "The certificate request is not valid."); }
            return Trust.KeyHash(key).AsSpan().SequenceEqual(Trust.KeyHash(c.Connection.ClientCertificate!.PublicKey))
                ? Results.Ok(new RenewResponse(pki.IssueDistributionPoint(key, c.Me().Uid))) : Auth.Problem(400, "Renewal must use the current key.");
        });

        dp.MapPost("/check-in", CheckIn).WithMetadata(new RequestSizeLimitAttribute(16 * 1024 * 1024));

        dp.MapPost("/pxe", async (PxeQuestion q, HttpContext c, OsdService osd) => Results.Ok(await osd.Ask(q, c.Me().Id) ?? new(0, false, "")));

        dp.MapGet("/wait", async (HttpContext c, DpNotifier notifier, IHostApplicationLifetime life) =>
        {
            var woken = notifier.Register(c.Me().Id);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, life.ApplicationStopping);
            return await Task.WhenAny(woken, Task.Delay(TimeSpan.FromSeconds(WaitSeconds), stop.Token)) == woken ? Results.Ok() : Results.NoContent();
        });

        dp.MapGet("/content/{manifest}", (string manifest, HttpContext c, Database data, ContentLibrary library) => ServeDp(c, data, library, manifest, null));
        dp.MapGet("/content/{manifest}/{chunk}", (string manifest, string chunk, HttpContext c, Database data, ContentLibrary library) => ServeDp(c, data, library, manifest, chunk));
    }

    static IResult Serve(ContentLibrary library, string manifest, string? chunk)
    {
        var file = chunk is not null ? library.Manifests.Find(manifest, chunk) : ChunkStore.IsHash(manifest) && library.Store.Has(manifest) ? library.Store.PathOf(manifest) : null;
        return file is null ? Auth.Problem(404, "The content library does not have this content. Update the package to read its source again.") : Results.File(file, "application/octet-stream");
    }

    /// <summary>A distribution point may only fetch what was distributed to it.</summary>
    static async Task<IResult> ServeDp(HttpContext c, Database data, ContentLibrary library, string manifest, string? chunk)
    {
        await using (var db = await data.Open())
            if (!await db.ExecuteScalarAsync<bool>("select exists (select 1 from package_target t join content x on x.package_id = t.package_id where t.dp_id = @Id and x.manifest = @manifest)", new { c.Me().Id, manifest })) return Auth.Problem(403, "This content is not assigned to this distribution point.");
        return Serve(library, manifest, chunk);
    }

    static async Task<IResult> CheckIn(DpCheckIn r, HttpContext c, Database data, Pki pki, OsdService osd, Listener listener)
    {
        if (r.Nonce is not { Length: >= 16 and <= 100 }) return Auth.Problem(400, "The check-in is not valid.");
        var me = c.Me();
        await using var db = await data.Open();
        await db.ExecuteAsync("""
            update distribution_point set free_bytes = @FreeBytes, total_bytes = @TotalBytes, port = case when @Port between 1 and 65535 then @Port else port end, pxe_status = @Pxe where id = @Id;
            update site_system set version = @Version, platform = @Platform, last_seen = now() where id = (select system_id from distribution_point where id = @Id)
            """, new { me.Id, r.FreeBytes, r.TotalBytes, r.Port, Pxe = r.Pxe is null ? null : Inventory.Text(r.Pxe, 500), Version = Inventory.Text(r.Version, 32), Platform = Inventory.Text(r.Platform, 40) });
        await Upgrades.Report(db, me, "distribution_point", r.UpgradeProblem);
        var items = (r.Items ?? []).Where(i => i is not null && ChunkStore.IsHash(i.Manifest) && i.State is DpStates.Waiting or DpStates.Downloading or DpStates.Validating or DpStates.Complete or DpStates.Failed).DistinctBy(i => i.Package).ToList();
        if (items.Count > 0)
        {
            var news = await db.QueryAsync<(string Name, string State, string Message)>("""
                with x as (select * from unnest(@packages, @manifests, @states, @done, @messages, @nos, @validated) as x(package_id, manifest, state, done_bytes, message, validate_done, validated_at)
                        where exists (select 1 from package_target t where t.dp_id = @Id and t.package_id = x.package_id)),
                    old as (select c.package_id, c.manifest, c.state, c.message from dp_content c where c.dp_id = @Id),
                    up as (insert into dp_content as d (dp_id, package_id, manifest, state, done_bytes, message, validate_done, validated_at) select @Id, package_id, manifest, state, done_bytes, message, validate_done, validated_at from x
                        on conflict (dp_id, package_id) do update set manifest = excluded.manifest, state = excluded.state, done_bytes = excluded.done_bytes, message = excluded.message, validate_done = excluded.validate_done, validated_at = excluded.validated_at,
                            changed_at = case when (d.manifest, d.state, d.message) is distinct from (excluded.manifest, excluded.state, excluded.message) then now() else d.changed_at end)
                select trim(p.name || ' ' || p.version), x.state, x.message from x join package p on p.id = x.package_id left join old o on o.package_id = x.package_id
                where x.state in ('Complete', 'Failed') and (x.manifest, x.state, x.message) is distinct from (o.manifest, o.state, o.message) and not (x.state = 'Complete' and o.state = 'Validating' and x.message = '')
                """, new
            {
                me.Id, packages = items.Select(i => i.Package).ToArray(), manifests = items.Select(i => i.Manifest).ToArray(), states = items.Select(i => i.State).ToArray(), done = items.Select(i => i.Done).ToArray(),
                messages = items.Select(i => Inventory.Text(i.Error, 500)).ToArray(), nos = items.Select(i => i.ValidateNo).ToArray(), validated = items.Select(i => i.Validated?.UtcDateTime).ToArray()
            });
            foreach (var n in news) await Database.Status(db, n.State == "Failed" ? "Error" : n.Message.Length > 0 ? "Warning" : "Information", "Distribution manager", $"{me.Name}: {n.Name} {(n.State == "Failed" ? "could not be copied." : "is complete.")} {n.Message}".Trim());
        }
        var s = await db.QuerySingleAsync<(int? Limit, int? Start, int? End, int Days, bool Upgrade)>("select limit_mbps, hours_start, hours_end, validate_days, auto_upgrade from distribution_point where id = @Id", new { me.Id });
        var assigned = (await db.QueryAsync<(int Package, string Name, string Manifest, long Size, int ValidateNo)>("""
            select p.id, trim(p.name || ' ' || p.version), c.manifest, c.size, coalesce(s.validate_no, 0) from package_target t join package p on p.id = t.package_id join content c on c.id = p.content_id
                left join dp_content s on s.dp_id = t.dp_id and s.package_id = t.package_id where t.dp_id = @Id order by c.created_at
            """, new { me.Id })).Select(a => new DpItem(a.Package, a.Name, a.Manifest, a.Size, a.ValidateNo)).ToArray();
        return Results.Ok(Trust.SignDp(new(me.Uid, r.Nonce, assigned, s.Limit, s.Start, s.End, s.Days, await osd.Settings(db, me.Id, listener.Port), s.Upgrade ? Upgrades.Offer("dp", r.Version, pki) : null), pki.SigningCertificate));
    }
}
