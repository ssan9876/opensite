using Dapper;
using Npgsql;

namespace OpenSite.Server.Api;

public sealed record DirectoryInput(string? Server, int Port, string? Security, string? Fingerprint, string? BindUser, string? BindPassword, bool FindComputers, bool FindUsers, bool SignIn, int SyncMinutes);

public static class DirectoryApi
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/directories", async (Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select d.id, dns_name as "dnsName", netbios_name as "netbiosName", base_dn as "baseDn", server, port, security, fingerprint, bind_user as "bindUser", find_computers as "findComputers", find_users as "findUsers",
                    sign_in as "signIn", sync_minutes as "syncMinutes", last_attempt as "lastAttempt", last_success as "lastSuccess", last_error as "lastError",
                    case when last_error <> '' then 'Error' when last_success is null then 'Not run yet' else 'OK' end as status,
                    (select count(*)::int from device x where x.directory_id = d.id) as computers, (select count(*)::int from directory_user x where x.directory_id = d.id) as users from directory d order by dns_name
                """);
        }).Needs(Permissions.SiteRead);

        // Used by the wizard before anything is saved
        api.MapPost("/directories/test", async (DirectoryInput r, Database data, Pki pki) =>
        {
            await using var db = await data.Open();
            return await Try(db, pki, null, r, info => Task.FromResult(Results.Ok(info)));
        }).Needs(Permissions.SiteManage);

        api.MapPost("/directories", async (DirectoryInput r, HttpContext c, Database data, Pki pki, DirectorySync sync) =>
        {
            await using var db = await data.Open();
            var id = 0;
            var result = await Try(db, pki, null, r, async info =>
            {
                id = await db.ExecuteScalarAsync<int>("""
                    insert into directory (dns_name, netbios_name, base_dn, server, port, security, fingerprint, bind_user, bind_password, find_computers, find_users, sign_in, sync_minutes)
                    values (@DnsName, @NetbiosName, @BaseDn, @Server, @Port, @Security, @Fingerprint, @BindUser, @password, @FindComputers, @FindUsers, @SignIn, @SyncMinutes) returning id
                    """, Values(r, info, pki.Protect(r.BindPassword!)));
                await c.Audit(db, "Connect directory", "Active Directory", info.DnsName);
                return Results.Ok(new { id });
            });
            if (id != 0) await sync.Sync(id);
            return result;
        }).Needs(Permissions.SiteManage);

        api.MapPut("/directories/{id:int}", async (int id, DirectoryInput r, HttpContext c, Database data, Pki pki, DirectorySync sync) =>
        {
            await using var db = await data.Open();
            var saved = false;
            var result = await Try(db, pki, id, r, async info =>
            {
                if (await db.ExecuteScalarAsync<string>("select dns_name from directory where id = @id", new { id }) != info.DnsName) return Auth.Problem(400, $"This server belongs to another domain ({info.DnsName}). Connect it as a new domain instead.");
                var v = Values(r, info, string.IsNullOrEmpty(r.BindPassword) ? null : pki.Protect(r.BindPassword));
                v.Add("id", id);
                await db.ExecuteAsync("""
                    update directory set netbios_name = @NetbiosName, server = @Server, port = @Port, security = @Security, fingerprint = @Fingerprint, bind_user = @BindUser, bind_password = coalesce(@password, bind_password),
                        find_computers = @FindComputers, find_users = @FindUsers, sign_in = @SignIn, sync_minutes = @SyncMinutes where id = @id
                    """, v);
                if (!r.SignIn) await db.ExecuteAsync("delete from session s using admin_user u where u.id = s.user_id and u.directory_id = @id", new { id });
                await c.Audit(db, "Change directory", "Active Directory", info.DnsName);
                saved = true;
                return Results.NoContent();
            });
            if (saved) await sync.Sync(id);
            return result;
        }).Needs(Permissions.SiteManage);

        api.MapPost("/directories/{id:int}/sync", async (int id, DirectorySync sync, Database data) =>
        {
            await using (var db = await data.Open()) if (!await db.ExecuteScalarAsync<bool>("select exists (select 1 from directory where id = @id)", new { id })) return Auth.Problem(404, "The domain no longer exists.");
            return await sync.Sync(id) is { } bad ? Auth.Problem(400, bad) : Results.NoContent();
        }).Needs(Permissions.SiteManage);

        // For choosing groups; read from the domain at that moment
        api.MapGet("/directories/{id:int}/groups", async (int id, string? find, Database data, Pki pki, HttpContext c) =>
        {
            await using var db = await data.Open();
            if (await db.QuerySingleOrDefaultAsync<(string BaseDn, string Netbios)?>("select base_dn, netbios_name from directory where id = @id", new { id }) is not { } d) return Auth.Problem(404, "The domain no longer exists.");
            if (find is not { Length: >= 2 and <= 100 }) return Auth.Problem(400, "Enter at least two characters of the group's name.");
            try
            {
                using var link = await DirectoryLink.Open((await DirectorySync.Settings(db, pki, id))!, ct: c.RequestAborted);
                return Results.Ok(await GroupAccess.Find(link, d.BaseDn, d.Netbios, find, c.RequestAborted));
            }
            catch (Exception e) when (e is DirectoryException or UntrustedCertificateException) { return Auth.Problem(400, e.Message); }
            catch (Novell.Directory.Ldap.LdapException e) { return Auth.Problem(400, "The domain controller answered: " + e.Message); }
        }).Needs(Permissions.SecurityManage);

        api.MapDelete("/directories/{id:int}", async (int id, HttpContext c, Database data, CollectionEvaluator collections) =>
        {
            await using var db = await data.Open();
            if (await db.ExecuteScalarAsync<bool>("select exists (select 1 from admin_user where directory_id = @id and not from_group) or exists (select 1 from admin_group where directory_id = @id)", new { id })) return Auth.Problem(400, "Administrative users or groups from this domain still exist. Delete them first.");
            await using var tx = await db.BeginTransactionAsync();
            if (await db.ExecuteScalarAsync<string?>("select dns_name from directory where id = @id for update", new { id }, tx) is not { } name) return Auth.Problem(404, "The domain no longer exists.");
            await db.ExecuteAsync("""
                delete from device where directory_id = @id and key_hash is null;
                delete from device_inventory i using device d where d.id = i.device_id and i.class in ('directory', 'directoryGroup') and d.directory_id = @id;
                update device set directory_id = null, ad_guid = null where directory_id = @id;
                delete from admin_user where directory_id = @id and from_group;
                delete from directory where id = @id;
                """, new { id }, tx);
            await c.Audit(db, "Disconnect directory", "Active Directory", name, tx: tx);
            await tx.CommitAsync();
            collections.Signal();
            return Results.NoContent();
        }).Needs(Permissions.SiteManage);
    }

    static DynamicParameters Values(DirectoryInput r, DomainInfo info, byte[]? password)
    {
        var p = new DynamicParameters(new { info.DnsName, info.NetbiosName, info.BaseDn, Server = r.Server!.Trim(), r.Port, r.Security, Fingerprint = r.Fingerprint ?? "", BindUser = r.BindUser!.Trim(), r.FindComputers, r.FindUsers, r.SignIn, r.SyncMinutes });
        p.Add("password", password, System.Data.DbType.Binary);
        return p;
    }

    static async Task<IResult> Try(NpgsqlConnection db, Pki pki, int? id, DirectoryInput r, Func<DomainInfo, Task<IResult>> then)
    {
        if (string.IsNullOrWhiteSpace(r.Server) || r.Port is < 1 or > 65535 || r.Security is not ("ldaps" or "starttls")) return Auth.Problem(400, "Enter the domain controller and port.");
        if (string.IsNullOrWhiteSpace(r.BindUser)) return Auth.Problem(400, "Enter the account used to read the directory.");
        if (r.SyncMinutes is < 5 or > 10080) return Auth.Problem(400, "Discovery can run every 5 to 10080 minutes.");
        var password = r.BindPassword;
        if (string.IsNullOrEmpty(password))
        {
            var old = id is null ? null : await DirectorySync.Settings(db, pki, id.Value);
            if (old is null) return Auth.Problem(400, "Enter the password.");
            // Otherwise someone could point the site at their own server and collect the saved password
            if (old.Server != r.Server.Trim() || old.Port != r.Port || old.Security != r.Security || old.Fingerprint != (r.Fingerprint ?? "") || old.BindUser != r.BindUser.Trim()) return Auth.Problem(400, "Enter the password again, because the connection settings changed.");
            password = old.BindPassword;
        }
        try
        {
            DomainInfo info;
            using (var link = await DirectoryLink.Open(new(r.Server.Trim(), r.Port, r.Security, r.Fingerprint ?? "", r.BindUser.Trim(), password))) info = await link.Describe();
            return await then(info);
        }
        catch (UntrustedCertificateException e) { return Results.Json(new { error = e.Message, untrusted = new { e.Fingerprint, e.Subject, e.Expires } }, statusCode: 400); }
        catch (DirectoryException e) { return Auth.Problem(400, e.Message); }
        catch (Novell.Directory.Ldap.LdapException e) { return Auth.Problem(400, "The domain controller answered: " + e.Message); }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return Auth.Problem(409, "This domain is already connected."); }
    }
}
