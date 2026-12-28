using Dapper;
using Npgsql;

namespace OpenSite.Server.Api;

public sealed record UserInput(string? UserName, string? DisplayName, bool Enabled, int[]? RoleIds, string? Password, int? DirectoryUserId = null, int[]? CollectionIds = null);
public sealed record GroupInput(int DirectoryId, Guid Guid, int[]? RoleIds, int[]? CollectionIds);
public sealed record ResetInput(string? Password);
public sealed record RoleInput(string? Name, string? Description, string[]? Permissions);
public sealed record SiteInput(string? Name);

public static class AdminApi
{
    public static RouteHandlerBuilder Needs(this RouteHandlerBuilder b, string permission) => b.WithMetadata(new Requires(permission));

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/ping", async (Database data) =>
        {
            await using var db = await data.Open();
            var s = await db.QuerySingleAsync<(string Code, string Name)>("select code, name from site");
            return new { product = "OpenSite", version = Info.Version, siteCode = s.Code, siteName = s.Name };
        }).WithMetadata(new AnonymousApi());

        api.MapGet("/site", async (Database data, Pki pki) =>
        {
            await using var db = await data.Open();
            var s = await db.QuerySingleAsync<(string Code, string Name, DateTime Created)>("select code, name, created_at from site");
            var cfg = data.Config!;
            return new
            {
                s.Code, s.Name, s.Created, cfg.HostName, cfg.ContentPath, Info.Version, Info.Platform,
                Database = $"{cfg.Database.Name} on {cfg.Database.Host}:{cfg.Database.Port}", DatabaseVersion = db.PostgreSqlVersion.ToString(),
                SchemaVersion = await db.ExecuteScalarAsync<int>("select max(version) from schema_version"),
                CertificateExpires = pki.ServerCertificate.NotAfter.ToUniversalTime(),
                CertificateFingerprint = pki.ServerCertificate.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256)
            };
        }).Needs(Permissions.SiteRead).Limited(Limit.Open);

        api.MapPut("/site", async (SiteInput r, HttpContext c, Database data) =>
        {
            if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 100) return Auth.Problem(400, "Enter a name of up to 100 characters.");
            await using var db = await data.Open();
            await db.ExecuteAsync("update site set name = @name", new { name = r.Name.Trim() });
            await c.Audit(db, "Rename site", "Site", data.Config!.SiteCode, detail: r.Name.Trim());
            return Results.NoContent();
        }).Needs(Permissions.SiteManage);

        api.MapGet("/site-systems", async (Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select s.id, s.host_name as "hostName", s.platform, s.version, s.created_at as "createdAt", s.last_seen as "lastSeen",
                    case when s.last_seen > now() - interval '3 minutes' then 'OK' else 'Not reporting' end as status,
                    array(select role from site_system_role r where r.system_id = s.id order by role) as roles from site_system s order by host_name
                """);
        }).Needs(Permissions.SiteRead).Limited(Limit.Open);

        api.MapGet("/status-messages", async (Database data, long? before) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""select id, at, severity, component, host_name as "hostName", message from status_message where @before::bigint is null or id < @before order by id desc limit 500""", new { before });
        }).Needs(Permissions.MonitoringRead);

        api.MapGet("/audit", async (Database data, long? before) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select id, at, user_name as "userName", action, object_type as "objectType", object_name as "objectName", case when success then 'Success' else 'Failed' end as result,
                    client_ip as "clientIp", detail from audit_log where @before::bigint is null or id < @before order by id desc limit 500
                """, new { before });
        }).Needs(Permissions.AuditRead);

        api.MapGet("/permissions", () => Permissions.Catalog).Needs(Permissions.SecurityRead);
        MapRoles(api);
        MapUsers(api);
        MapGroups(api);
        ConsoleAccess.Map(api);
    }

    static void MapRoles(RouteGroupBuilder api)
    {
        api.MapGet("/roles", async (Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select r.id, r.name, r.description, r.built_in as "builtIn", r.permissions, (select count(*)::int from admin_user_role u where u.role_id = r.id) + (select count(*)::int from admin_group_role g where g.role_id = r.id) as members from security_role r order by r.name
                """);
        }).Needs(Permissions.SecurityRead);

        static string? Check(RoleInput r, CurrentUser me) =>
            string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 80 ? "Enter a name of up to 80 characters."
            : r.Permissions is not { Length: > 0 } p ? "Select at least one permission."
            : p.Any(x => Permissions.Catalog.All(k => k.Id != x)) ? "The role contains an unknown permission."
            : !Permissions.Covers(me.Permissions, p) ? "You cannot grant permissions that you do not have." : null;

        api.MapPost("/roles", async (RoleInput r, HttpContext c, Database data) =>
        {
            if (Check(r, c.User()) is { } bad) return Auth.Problem(400, bad);
            await using var db = await data.Open();
            return await Unique("A role with this name already exists.", async () =>
            {
                var id = await db.ExecuteScalarAsync<int>("insert into security_role (name, description, permissions) values (@Name, @Description, @Permissions) returning id",
                    new { Name = r.Name!.Trim(), Description = r.Description ?? "", Permissions = r.Permissions!.Distinct().ToArray() });
                await c.Audit(db, "Create role", "Role", r.Name!.Trim(), detail: string.Join(", ", r.Permissions!));
                return Results.Ok(new { id });
            });
        }).Needs(Permissions.SecurityManage);

        api.MapPut("/roles/{id:int}", async (int id, RoleInput r, HttpContext c, Database data) =>
        {
            if (Check(r, c.User()) is { } bad) return Auth.Problem(400, bad);
            await using var db = await data.Open();
            var old = await db.QuerySingleOrDefaultAsync<(bool BuiltIn, string[] Permissions)?>("select built_in, permissions from security_role where id = @id", new { id });
            if (old is not { } o) return Auth.Problem(404, "The role no longer exists.");
            if (o.BuiltIn) return Auth.Problem(400, "Built-in roles cannot be changed. Create a new role instead.");
            if (!Permissions.Covers(c.User().Permissions, o.Permissions)) return Auth.Problem(403, "This role has permissions that you do not have.");
            return await Unique("A role with this name already exists.", async () =>
            {
                await db.ExecuteAsync("update security_role set name = @Name, description = @Description, permissions = @Permissions where id = @id",
                    new { id, Name = r.Name!.Trim(), Description = r.Description ?? "", Permissions = r.Permissions!.Distinct().ToArray() });
                await c.Audit(db, "Change role", "Role", r.Name!.Trim(), detail: string.Join(", ", r.Permissions!));
                return Results.NoContent();
            });
        }).Needs(Permissions.SecurityManage);

        api.MapDelete("/roles/{id:int}", async (int id, HttpContext c, Database data) =>
        {
            await using var db = await data.Open();
            var old = await db.QuerySingleOrDefaultAsync<(string Name, bool BuiltIn, string[] Permissions)?>("select name, built_in, permissions from security_role where id = @id", new { id });
            if (old is not { } o) return Auth.Problem(404, "The role no longer exists.");
            if (o.BuiltIn) return Auth.Problem(400, "Built-in roles cannot be deleted.");
            if (!Permissions.Covers(c.User().Permissions, o.Permissions)) return Auth.Problem(403, "This role has permissions that you do not have.");
            try { await db.ExecuteAsync("delete from security_role where id = @id", new { id }); }
            catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RestrictViolation)
            { return Auth.Problem(400, "This role is still assigned to users or groups."); }
            await c.Audit(db, "Delete role", "Role", o.Name);
            return Results.NoContent();
        }).Needs(Permissions.SecurityManage);
    }

    static void MapUsers(RouteGroupBuilder api)
    {
        api.MapGet("/admin-users", async (Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select u.id, u.user_name as "userName", u.display_name as "displayName", u.enabled, u.created_at as "createdAt", u.last_login as "lastLogin", case when u.directory_id is null then 'Local' when u.from_group then 'Active Directory group' else 'Active Directory' end as source, u.from_group as "fromGroup", array(select g.name from admin_group g join admin_user_group ug on ug.group_id = g.id where ug.user_id = u.id order by g.name) as groups, u.must_change_password as "mustChangePassword",
                    case when not u.enabled then 'Disabled' when u.locked_until > now() then 'Locked' else 'Enabled' end as status,
                    array(select r.name from security_role r join admin_user_role ur on ur.role_id = r.id where ur.user_id = u.id order by r.name) as roles,
                    array(select ur.role_id from admin_user_role ur where ur.user_id = u.id) as "roleIds",
                    array(select s.collection_id from admin_user_scope s where s.user_id = u.id) as "collectionIds", array(select k.name from admin_user_scope s join collection k on k.id = s.collection_id where s.user_id = u.id order by k.name) as limits from admin_user u order by u.user_name
                """);
        }).Needs(Permissions.SecurityRead);

        api.MapPost("/admin-users", async (UserInput r, HttpContext c, Database data) =>
        {
            if (r.DirectoryUserId is not null) return await AddDirectoryUser(r, c, data);
            var name = r.UserName?.Trim() ?? "";
            if (!SetupEngine.UserPattern().IsMatch(name)) return Auth.Problem(400, "Use up to 64 letters, digits, dots, dashes and underscores for the user name.");
            if (Passwords.Problem(r.Password, name) is { } p) return Auth.Problem(400, p);
            await using var db = await data.Open();
            await using var tx = await db.BeginTransactionAsync();
            if (await RoleProblem(db, tx, r.RoleIds, c.User()) is { } bad) return Auth.Problem(400, bad);
            return await Unique("A user with this name already exists.", async () =>
            {
                var id = await db.ExecuteScalarAsync<int>("insert into admin_user (user_name, display_name, password_hash, enabled, must_change_password) values (@name, @display, @hash, @Enabled, true) returning id",
                    new { name, display = r.DisplayName?.Trim() is { Length: > 0 } d ? d : name, hash = Passwords.Hash(r.Password!), r.Enabled }, tx);
                await SetRoles(db, tx, id, r.RoleIds!);
                if (await SetLimits(db, tx, id, r.CollectionIds) is { } no) return Auth.Problem(400, no);
                await c.Audit(db, "Create user", "User", name, tx: tx);
                await tx.CommitAsync();
                return Results.Ok(new { id });
            });
        }).Needs(Permissions.SecurityManage);

        api.MapPut("/admin-users/{id:int}", (int id, UserInput r, HttpContext c, Database data) => Change(id, c, data, "Change user", async (db, tx, name) =>
        {
            if (await db.ExecuteScalarAsync<bool>("select from_group from admin_user where id = @id", new { id }, tx)) return "This person's access comes from a group. Change the group, or add the person as a user of their own.";
            if (id == c.User().Id && !r.Enabled) return "You cannot disable your own account.";
            if (await RoleProblem(db, tx, r.RoleIds, c.User()) is { } bad) return bad;
            await db.ExecuteAsync("update admin_user set display_name = @display, enabled = @Enabled, locked_until = null, failed_count = 0 where id = @id",
                new { id, display = r.DisplayName?.Trim() is { Length: > 0 } d ? d : name, r.Enabled }, tx);
            await SetRoles(db, tx, id, r.RoleIds!);
            if (await SetLimits(db, tx, id, r.CollectionIds) is { } no) return no;
            if (!r.Enabled) await db.ExecuteAsync("delete from session where user_id = @id", new { id }, tx);
            return null;
        })).Needs(Permissions.SecurityManage);

        api.MapPost("/admin-users/{id:int}/password", (int id, ResetInput r, HttpContext c, Database data) => Change(id, c, data, "Reset password", async (db, tx, name) =>
        {
            if (id == c.User().Id) return "Use \"Change password\" for your own account.";
            if (await db.ExecuteScalarAsync<bool>("select directory_id is not null from admin_user where id = @id", new { id }, tx)) return "This user signs in with Active Directory. Reset the password there.";
            if (Passwords.Problem(r.Password, name) is { } p) return p;
            await db.ExecuteAsync("update admin_user set password_hash = @hash, must_change_password = true, locked_until = null, failed_count = 0 where id = @id", new { id, hash = Passwords.Hash(r.Password!) }, tx);
            await db.ExecuteAsync("delete from session where user_id = @id", new { id }, tx);
            return null;
        })).Needs(Permissions.SecurityManage);

        api.MapDelete("/admin-users/{id:int}", (int id, HttpContext c, Database data) => Change(id, c, data, "Delete user", async (db, tx, _) =>
        {
            if (id == c.User().Id) return "You cannot delete your own account.";
            await db.ExecuteAsync("delete from admin_user where id = @id", new { id }, tx);
            return null;
        })).Needs(Permissions.SecurityManage);
    }

    static async Task<IResult> AddDirectoryUser(UserInput r, HttpContext c, Database data)
    {
        await using var db = await data.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await RoleProblem(db, tx, r.RoleIds, c.User()) is { } bad) return Auth.Problem(400, bad);
        var u = await db.QuerySingleOrDefaultAsync<(string Name, string Display, int Directory, Guid Guid, bool SignIn)?>("""
            select d.netbios_name || '\' || u.user_name, u.display_name, d.id, u.ad_guid, d.sign_in from directory_user u join directory d on d.id = u.directory_id where u.id = @DirectoryUserId
            """, r, tx);
        if (u is not { } x) return Auth.Problem(400, "The directory user no longer exists.");
        if (!x.SignIn) return Auth.Problem(400, "Console sign-in is not turned on for this domain. Change it under Active Directory Domains.");
        return await Unique("This user already has access to the console.", async () =>
        {
            // From now on this entry decides, instead of the groups that this person is in
            if (await db.ExecuteScalarAsync<int?>("select id from admin_user where ad_guid = @Guid and from_group for update", new { x.Guid }, tx) is { } through)
            {
                if (!Permissions.Covers(c.User().Permissions, await Held(db, tx, through))) return Auth.Problem(403, "This user has permissions that you do not have.");
                await db.ExecuteAsync("delete from admin_user where id = @through", new { through }, tx);
            }
            var id = await db.ExecuteScalarAsync<int>("insert into admin_user (user_name, display_name, enabled, directory_id, ad_guid) values (@Name, @display, true, @Directory, @Guid) returning id",
                new { x.Name, display = x.Display.Length > 0 ? x.Display : x.Name, x.Directory, x.Guid }, tx);
            await SetRoles(db, tx, id, r.RoleIds!);
            if (await SetLimits(db, tx, id, r.CollectionIds) is { } no) return Auth.Problem(400, no);
            await c.Audit(db, "Create user", "User", x.Name, detail: "Active Directory", tx: tx);
            await tx.CommitAsync();
            return Results.Ok(new { id });
        });
    }

    static async Task<List<string>> Held(NpgsqlConnection db, NpgsqlTransaction tx, int user) => (await db.QueryAsync<string>("""
        select unnest(r.permissions) from security_role r join admin_user_role ur on ur.role_id = r.id where ur.user_id = @user
        union select unnest(r.permissions) from security_role r join admin_group_role gr on gr.role_id = r.id join admin_user_group ug on ug.group_id = gr.group_id where ug.user_id = @user
        """, new { user }, tx)).ToList();

    static void MapGroups(RouteGroupBuilder api)
    {
        api.MapGet("/admin-groups", async (Database data) =>
        {
            await using var db = await data.Open();
            return await db.QueryAsync("""
                select g.id, g.name, d.dns_name as domain, d.sign_in as "signIn", g.created_at as "createdAt", case when d.sign_in then 'Enabled' else 'Disabled' end as status,
                    array(select r.name from security_role r join admin_group_role gr on gr.role_id = r.id where gr.group_id = g.id order by r.name) as roles,
                    array(select gr.role_id from admin_group_role gr where gr.group_id = g.id) as "roleIds",
                    array(select s.collection_id from admin_group_scope s where s.group_id = g.id) as "collectionIds", array(select k.name from admin_group_scope s join collection k on k.id = s.collection_id where s.group_id = g.id order by k.name) as limits,
                    array(select u.user_name from admin_user u join admin_user_group ug on ug.user_id = u.id where ug.group_id = g.id order by u.user_name) as people from admin_group g join directory d on d.id = g.directory_id order by g.name
                """);
        }).Needs(Permissions.SecurityRead);

        api.MapPost("/admin-groups", async (GroupInput r, HttpContext c, Database data, Pki pki) =>
        {
            await using var db = await data.Open();
            if (await db.QuerySingleOrDefaultAsync<(string BaseDn, string Netbios, bool SignIn)?>("select base_dn, netbios_name, sign_in from directory where id = @DirectoryId", new { r.DirectoryId }) is not { } d) return Auth.Problem(400, "Choose a domain.");
            if (!d.SignIn) return Auth.Problem(400, "Console sign-in is not turned on for this domain. Change it under Active Directory Domains.");
            string? name;
            try { using var link = await DirectoryLink.Open((await DirectorySync.Settings(db, pki, r.DirectoryId))!); name = await GroupAccess.NameOf(link, d.BaseDn, d.Netbios, r.Guid); }
            catch (Exception e) when (e is DirectoryException or UntrustedCertificateException or Novell.Directory.Ldap.LdapException) { return Auth.Problem(400, e.Message); }
            if (name is null) return Auth.Problem(400, "Choose a security group of this domain.");
            await using var tx = await db.BeginTransactionAsync();
            if (await RoleProblem(db, tx, r.RoleIds, c.User()) is { } bad) return Auth.Problem(400, bad);
            return await Unique("This group already has access to the console.", async () =>
            {
                var id = await db.ExecuteScalarAsync<int>("insert into admin_group (directory_id, ad_guid, name) values (@DirectoryId, @Guid, @name) returning id", new { r.DirectoryId, r.Guid, name }, tx);
                await SetRoles(db, tx, id, r.RoleIds!, "group");
                if (await SetLimits(db, tx, id, r.CollectionIds, "group") is { } no) return Auth.Problem(400, no);
                await c.Audit(db, "Create group access", "Group", name, tx: tx);
                await tx.CommitAsync();
                return Results.Ok(new { id });
            });
        }).Needs(Permissions.SecurityManage);

        api.MapPut("/admin-groups/{id:int}", (int id, GroupInput r, HttpContext c, Database data) => ChangeGroup(id, c, data, "Change group access", async (db, tx) =>
        {
            if (await RoleProblem(db, tx, r.RoleIds, c.User()) is { } bad) return bad;
            await SetRoles(db, tx, id, r.RoleIds!, "group");
            return await SetLimits(db, tx, id, r.CollectionIds, "group");
        })).Needs(Permissions.SecurityManage);

        api.MapDelete("/admin-groups/{id:int}", (int id, HttpContext c, Database data) => ChangeGroup(id, c, data, "Delete group access", async (db, tx) =>
        {
            await db.ExecuteAsync("delete from admin_group where id = @id; delete from admin_user u where u.from_group and not exists (select 1 from admin_user_group g where g.user_id = u.id)", new { id }, tx);
            return null;
        })).Needs(Permissions.SecurityManage);
    }

    static async Task<IResult> ChangeGroup(int id, HttpContext c, Database data, string action, Func<NpgsqlConnection, NpgsqlTransaction, Task<string?>> change)
    {
        await using var db = await data.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await db.ExecuteScalarAsync<string?>("select name from admin_group where id = @id for update", new { id }, tx) is not { } name) return Auth.Problem(404, "The group no longer has access.");
        var held = await db.QueryAsync<string>("select distinct unnest(r.permissions) from security_role r join admin_group_role gr on gr.role_id = r.id where gr.group_id = @id", new { id }, tx);
        if (!Permissions.Covers(c.User().Permissions, held)) return Auth.Problem(403, "This group has permissions that you do not have.");
        if (await change(db, tx) is { } bad) return Auth.Problem(400, bad);
        await c.Audit(db, action, "Group", name, tx: tx);
        await tx.CommitAsync();
        return Results.NoContent();
    }

    /// <summary>Applies a change to a user, unless it exceeds the caller's own access or leaves no Full Administrator.</summary>
    static async Task<IResult> Change(int id, HttpContext c, Database data, string action, Func<NpgsqlConnection, NpgsqlTransaction, string, Task<string?>> change)
    {
        await using var db = await data.Open();
        await using var tx = await db.BeginTransactionAsync();
        // Serialises these changes, so two administrators cannot remove each other at the same moment.
        await db.ExecuteAsync("lock table admin_user_role in share row exclusive mode", transaction: tx);
        var name = await db.ExecuteScalarAsync<string?>("select user_name from admin_user where id = @id for update", new { id }, tx);
        if (name is null) return Auth.Problem(404, "The user no longer exists.");
        if (!Permissions.Covers(c.User().Permissions, await Held(db, tx, id))) return Auth.Problem(403, "This user has permissions that you do not have.");
        if (await change(db, tx, name) is { } bad) return Auth.Problem(400, bad);
        if (!await db.ExecuteScalarAsync<bool>("select exists (select 1 from admin_user u join admin_user_role ur on ur.user_id = u.id join security_role r on r.id = ur.role_id where u.enabled and u.directory_id is null and '*' = any(r.permissions) and not exists (select 1 from admin_user_scope s where s.user_id = u.id))", transaction: tx))
            return Auth.Problem(400, "At least one enabled Full Administrator with a local account and without a limit must remain.");
        await c.Audit(db, action, "User", name, tx: tx);
        await tx.CommitAsync();
        return Results.NoContent();
    }

    static async Task<string?> RoleProblem(NpgsqlConnection db, NpgsqlTransaction tx, int[]? ids, CurrentUser me)
    {
        if (ids is not { Length: > 0 }) return "Select at least one security role.";
        var roles = (await db.QueryAsync<(int Id, string[] Permissions)>("select id, permissions from security_role where id = any(@ids)", new { ids }, tx)).ToList();
        return roles.Count != ids.Distinct().Count() ? "A selected role no longer exists."
            : roles.Any(r => !Permissions.Covers(me.Permissions, r.Permissions)) ? "You cannot assign a role with permissions that you do not have." : null;
    }

    static async Task SetRoles(NpgsqlConnection db, NpgsqlTransaction tx, int id, int[] roles, string kind = "user")
    {
        await db.ExecuteAsync($"delete from admin_{kind}_role where {kind}_id = @id", new { id }, tx);
        await db.ExecuteAsync($"insert into admin_{kind}_role select @id, unnest(@roles)", new { id, roles = roles.Distinct().ToArray() }, tx);
    }

    /// <summary>Null leaves the limits as they are. An empty list means no limit.</summary>
    static async Task<string?> SetLimits(NpgsqlConnection db, NpgsqlTransaction tx, int id, int[]? collections, string kind = "user")
    {
        if (collections is null) return null;
        var ids = collections.Distinct().ToArray();
        if (await db.ExecuteScalarAsync<int>("select count(*)::int from collection where id = any(@ids) and not users and not unknown", new { ids }, tx) != ids.Length) return "Choose device collections for the limit.";
        await db.ExecuteAsync($"delete from admin_{kind}_scope where {kind}_id = @id; insert into admin_{kind}_scope select @id, unnest(@ids)", new { id, ids }, tx);
        return null;
    }

    static async Task<IResult> Unique(string message, Func<Task<IResult>> work)
    {
        try { return await work(); }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return Auth.Problem(409, message); }
    }
}
