using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using OpenSite.Protocol;

namespace OpenSite.Server.Api;

public sealed record CurrentDevice(int Id, Guid Uid, string Name);

/// <summary>The management point: everything agents talk to. Devices prove who they are with the certificate issued at enrolment.</summary>
public static class ClientApi
{
    const int WaitSeconds = 50;
    public static byte[] HashToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
    static CurrentDevice Device(this HttpContext c) => (CurrentDevice)c.Items["device"]!;
    static object Clip(SystemIdentity i) => new { Name = Inventory.Text(i.Name, 63), Domain = Inventory.Text(i.Domain, 255).ToLowerInvariant(), HardwareId = Inventory.Text(i.HardwareId, 64) is { Length: > 0 } h ? h.ToUpperInvariant() : null, SerialNumber = Inventory.Text(i.SerialNumber, 128), Architecture = Inventory.Text(i.Architecture, 16) };

    /// <summary>Runs before every /mp endpoint. TLS has already checked that the certificate is ours and in date.</summary>
    public static async Task Gate(HttpContext c, Func<Task> next)
    {
        var data = c.RequestServices.GetRequiredService<Database>();
        if (!data.IsConfigured) { await Deny(c, 409, "This server has not been set up yet."); return; }
        if (c.GetEndpoint()?.Metadata.GetMetadata<AnonymousApi>() is not null) { await next(); return; }
        // A computer in Windows PE has only a ticket, which the content handler checks
        if (c.Connection.ClientCertificate is null && c.Request.Path.StartsWithSegments("/content")) { await next(); return; }
        if (c.Connection.ClientCertificate is not { } cert) { await Deny(c, 401, "A device certificate is needed."); return; }
        await using (var db = await data.Open(c.RequestAborted))
        {
            var d = await db.QuerySingleOrDefaultAsync<(int Id, Guid Uid, string Name, bool Blocked)?>("select id, uid, name, blocked from device where key_hash = @hash", new { hash = Trust.KeyHash(cert.PublicKey) });
            if (d is not { } device) { await Deny(c, 401, "This device is not enrolled, or it was deleted from the site."); return; }
            if (device.Blocked) { await Deny(c, 403, "This device is blocked."); return; }
            await db.ExecuteAsync("update device set last_seen = now() where id = @Id", new { device.Id });
            c.Items["device"] = new CurrentDevice(device.Id, device.Uid, device.Name);
        }
        await next();
    }

    static Task Deny(HttpContext c, int status, string message) { c.Response.StatusCode = status; return c.Response.WriteAsJsonAsync(new { error = message }); }

    public static void Map(WebApplication app)
    {
        app.MapGet("/agent/{arch}", (string arch) => AgentPackages.Open(arch) is { } s ? Results.File(s, "application/octet-stream", $"opensite-agent-{arch}.exe") : Auth.Problem(404, "This server build does not include that agent."));

        var mp = app.MapGroup("/mp");
        mp.Map("/{**rest}", () => Auth.Problem(404, "Not found.")).WithMetadata(new AnonymousApi());
        mp.MapGet("/authority", (Pki pki) => Results.Bytes(pki.CaPublic.RawData, "application/pkix-cert")).WithMetadata(new AnonymousApi());
        mp.MapPost("/enroll", Enroll).WithMetadata(new AnonymousApi());

        mp.MapPost("/renew", (RenewRequest r, HttpContext c, Pki pki) =>
        {
            PublicKey key;
            try { key = Pki.ReadRequest(r.Csr); } catch (CryptographicException) { return Auth.Problem(400, "The certificate request is not valid."); }
            // Renewal keeps the key, so both the old and the new certificate work if the answer is lost on the way
            return Trust.KeyHash(key).AsSpan().SequenceEqual(Trust.KeyHash(c.Connection.ClientCertificate!.PublicKey))
                ? Results.Ok(new RenewResponse(pki.IssueDevice(key, c.Device().Uid))) : Auth.Problem(400, "Renewal must use the device's current key.");
        });

        mp.MapPost("/check-in", async (CheckIn r, HttpContext c, Database data, Pki pki) =>
        {
            if (r.Nonce is not { Length: >= 16 and <= 100 } || string.IsNullOrWhiteSpace(r.Name)) return Auth.Problem(400, "The check-in is not valid.");
            var me = c.Device();
            await using var db = await data.Open();
            await db.ExecuteAsync("update device set name = @Name, domain = @Domain, user_name = @User, agent_version = @Version, addresses = @Addresses, ad_site = @AdSite where id = @Id",
                new { me.Id, Name = Inventory.Text(r.Name, 63), Domain = Inventory.Text(r.Domain, 255).ToLowerInvariant(), User = Inventory.Text(r.User, 255), Version = Inventory.Text(r.AgentVersion, 32), Addresses = (r.Addresses ?? []).Take(16).Select(a => Inventory.Text(a, 45)).ToArray(), AdSite = Inventory.Text(r.AdSite, 100) });
            await Upgrades.Report(db, me, "device", r.UpgradeProblem);
            if (r.Completed is { Length: > 0 and <= 100 } done) await db.ExecuteAsync("update device_action set completed_at = now() where device_id = @Id and id = any(@done) and completed_at is null", new { me.Id, done });
            var settings = await db.QuerySingleAsync<(int CheckIn, int Inventory)>("select check_in_minutes, inventory_hours from client_settings");
            var actions = (await db.QueryAsync<(long Id, string Type)>("update device_action set delivered_at = now() where device_id = @Id and completed_at is null returning id, type", new { me.Id })).Select(a => new AgentAction(a.Id, a.Type)).ToArray();
            var (newer, within) = await Upgrades.Agent(db, me.Id, r.AgentVersion, pki);
            var software = await SoftwareCatalog.For(db, me.Id);
            var updates = await UpdateCatalog.For(db, me.Id, software.Windows, software.RestartMinutes);
            return Results.Ok(Trust.Sign(new(me.Uid, r.Nonce, settings.CheckIn, settings.Inventory, actions, software, newer, within, updates), pki.SigningCertificate));
        });

        mp.MapPost("/software", async (SoftwareReport r, HttpContext c, Database data) =>
        {
            if (r.Items is not { Length: <= 1000 } items) return Auth.Problem(400, "The report is not valid.");
            var id = c.Device().Id;
            await using var db = await data.Open();
            foreach (var s in items.Where(s => s is not null && SoftwareStates.All.Contains(s.State)))
                await db.ExecuteAsync("""
                    insert into deployment_status as s (deployment_id, device_id, run_no, state, code, message, changed_at) select d.id, @id, @RunNo, @State, @Code, @message, least(@at, now()) from deployment d where d.id = @Deployment and @RunNo <= d.run_no
                        and (exists (select 1 from collection_target t where t.collection_id = d.collection_id and t.device_id = @id) or exists (select 1 from deployment_status o where o.deployment_id = d.id and o.device_id = @id))
                    on conflict (deployment_id, device_id) do update set run_no = excluded.run_no, state = excluded.state, code = excluded.code, message = excluded.message, changed_at = excluded.changed_at where excluded.run_no >= s.run_no
                    """, new { id, s.Deployment, s.RunNo, s.State, s.Code, message = Inventory.Text(s.Message, 1000), at = s.At.UtcDateTime });
            return Results.NoContent();
        });

        mp.MapPost("/updates", async (UpdateReport r, HttpContext c, Database data, Notifier notifier) =>
        {
            if (r.Needed is not { Length: <= 1000 } || r.Results is not { Length: <= 1000 }) return Auth.Problem(400, "The report is not valid.");
            await using var db = await data.Open();
            if (await UpdateCatalog.Report(db, c.Device().Id, r)) notifier.Wake(c.Device().Id); // the orders for what is new
            return Results.NoContent();
        });

        mp.MapPost("/locate", async (ContentRequest r, HttpContext c, Database data, Pki pki) =>
        {
            var me = c.Device();
            await using var db = await data.Open();
            // Only for content that this device was told to install
            var packages = ChunkStore.IsHash(r.Manifest) ? await SoftwareCatalog.PackagesFor(db, me.Id, r.Manifest) : [];
            if (packages.Length == 0) return Auth.Problem(404, "This content is not deployed to this device, or there is a newer version.");
            var where = await db.QuerySingleAsync<(string[] Addresses, string Site)>("select addresses, ad_site from device where id = @Id", new { me.Id });
            var found = await ContentLocator.Find(db, where.Addresses, where.Site, packages[0]);
            foreach (var p in packages.Skip(1)) if (found.Count == 0) found = await ContentLocator.Find(db, where.Addresses, where.Site, p);
            if (found.Count == 0) return Auth.Problem(409, "No distribution point that this computer may use has the content yet.");
            var ticket = Trust.SignTicket(new(Convert.ToHexStringLower(Trust.KeyHash(c.Connection.ClientCertificate!.PublicKey)), r.Manifest, DateTimeOffset.UtcNow.AddHours(24)), pki.SigningCertificate);
            return Results.Ok(new ContentAccess(ticket, found.Select(f => new ContentLocation(f.Host, f.Port, f.BuiltIn ? null : f.Uid)).ToArray()));
        });

        mp.MapPost("/osd-begin", async (OsdAsk r, HttpContext c, OsdService service) =>
        {
            if (!OsdApi.Valid(r)) return Auth.Problem(400, "The request is not valid.");
            try { return Results.Ok(await service.Begin(r, c.Connection.RemoteIpAddress?.MapToIPv4().ToString() ?? "", c.Device())); }
            catch (InputException e) { return Auth.Problem(400, e.Message); }
        });

        mp.MapPost("/inventory", async (InventoryReport r, HttpContext c, Database data, CollectionEvaluator collections) =>
        {
            var id = c.Device().Id;
            await using var db = await data.Open();
            await using var tx = await db.BeginTransactionAsync();
            await db.ExecuteAsync("select 1 from device where id = @id for update", new { id }, tx);
            foreach (var cls in Inventory.Catalog.Where(x => x.Source == "agent"))
                if (r.Classes is not null && r.Classes.TryGetValue(cls.Id, out var rows) && rows is not null) await Inventory.Replace(db, tx, id, cls.Id, Inventory.Clean(cls, rows));
            await db.ExecuteAsync("""
                update device d set last_inventory = now(),
                    manufacturer = coalesce(s.data->>'manufacturer', ''), model = coalesce(s.data->>'model', ''), serial_number = coalesce(s.data->>'serialNumber', d.serial_number),
                    os_name = coalesce(o.data->>'name', ''), os_version = coalesce(o.data->>'version', '')
                from (select 1) x left join lateral (select data from device_inventory where device_id = @id and class = 'system' limit 1) s on true
                    left join lateral (select data from device_inventory where device_id = @id and class = 'os' limit 1) o on true
                where d.id = @id
                """, new { id }, tx);
            await tx.CommitAsync();
            collections.Signal();
            return Results.NoContent();
        }).WithMetadata(new RequestSizeLimitAttribute(16 * 1024 * 1024));

        mp.MapGet("/wait", async (HttpContext c, Database data, Notifier notifier, IHostApplicationLifetime life) =>
        {
            var id = c.Device().Id;
            var woken = notifier.Register(id); // first register, then look, so nothing is missed in between
            await using (var db = await data.Open())
                if (await db.ExecuteScalarAsync<bool>("select exists (select 1 from device_action where device_id = @id and completed_at is null and delivered_at is null)", new { id })) return Results.Ok();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, life.ApplicationStopping);
            return await Task.WhenAny(woken, Task.Delay(TimeSpan.FromSeconds(WaitSeconds), stop.Token)) == woken ? Results.Ok() : Results.NoContent();
        });
    }

    static async Task<IResult> Enroll(EnrollRequest r, HttpContext c, Database data, Pki pki, CollectionEvaluator collections)
    {
        if (r.Token is not { Length: > 0 and <= 200 } || r.Csr is null || r.Identity is not { } who || string.IsNullOrWhiteSpace(who.Name)) return Auth.Problem(400, "The enrolment request is not valid.");
        PublicKey key;
        try { key = Pki.ReadRequest(r.Csr); } catch (CryptographicException) { return Auth.Problem(400, "The certificate request is not valid."); }
        var hash = Trust.KeyHash(key);
        var clean = new DynamicParameters(Clip(who));
        clean.Add("hash", hash);
        clean.Add("version", Inventory.Text(r.AgentVersion, 32));
        var name = Inventory.Text(who.Name, 63);

        await using var db = await data.Open();
        await using var tx = await db.BeginTransactionAsync();
        await db.ExecuteAsync("lock table device in share row exclusive mode", transaction: tx); // two enrolments of one computer must not both insert
        var token = await db.QuerySingleOrDefaultAsync<(int Id, string Name, bool Replace, int? Device)?>("""
            update enrollment_token set uses = uses + 1 where token_hash = @token and expires_at > now() and (max_uses is null or uses < max_uses) returning id, name, allow_replace, device_id
            """, new { token = HashToken(r.Token) }, tx);
        if (token is not { } t) return Auth.Problem(403, "The installation token is not valid, has expired or was already used. Create a new install command in the console.");

        // The same hardware must not silently take over an enrolled device, because it would then receive that device's policies
        var known = t.Device ?? await db.QueryFirstOrDefaultAsync<int?>("select id from device where hardware_id = @HardwareId and key_hash is not null order by last_seen desc limit 1", clean, tx);
        if (known is not null && !t.Replace)
            return Auth.Problem(409, "This computer is already enrolled. Delete it in the console first, or use an install command that allows replacing devices.");
        // Otherwise adopt the record that Active Directory discovery made for this computer, if there is one
        var id = known ?? await db.QueryFirstOrDefaultAsync<int?>("select id from device where key_hash is null and lower(name) = lower(@Name) and domain = @Domain limit 1", clean, tx);
        clean.Add("id", id);
        var (device, uid) = await db.QuerySingleAsync<(int, Guid)>(id is null
            ? "insert into device (name, domain, hardware_id, serial_number, architecture, key_hash, agent_version, enrolled_at, last_seen) values (@Name, @Domain, @HardwareId, @SerialNumber, @Architecture, @hash, @version, now(), now()) returning id, uid"
            : """
              update device set name = @Name, domain = @Domain, hardware_id = @HardwareId, serial_number = @SerialNumber, architecture = @Architecture, key_hash = @hash, agent_version = @version,
                  enrolled_at = now(), last_seen = now(), last_inventory = null where id = @id returning id, uid
              """, clean, tx);
        await db.ExecuteAsync("insert into audit_log (user_name, action, object_type, object_name, client_ip, detail) values (@who, @action, 'Device', @name, @ip, @detail)",
            new { who = "agent", action = known is null ? "Enrol device" : "Replace device", name, ip = c.Connection.RemoteIpAddress?.ToString() ?? "", detail = $"Install command \"{t.Name}\"" }, tx);
        var certificate = pki.IssueDevice(key, uid);
        await tx.CommitAsync();
        await Database.Status(db, known is null ? "Information" : "Warning", "Management point", known is null ? $"{name} enrolled." : $"{name} enrolled again and replaced its earlier record.");
        collections.Signal();
        return Results.Ok(new EnrollResponse(uid, data.Config!.SiteCode, certificate));
    }
}
