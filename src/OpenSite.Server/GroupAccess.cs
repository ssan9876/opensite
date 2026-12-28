using Dapper;
using Novell.Directory.Ldap;
using Npgsql;
using OpenSite.Server.Api;

namespace OpenSite.Server;

/// <summary>Console access for the members of Active Directory groups, including members of groups inside them.</summary>
public static class GroupAccess
{
    public sealed record Group(Guid Guid, string Name, string Description);
    // Distribution groups carry no rights in Windows, so they carry none here
    const string SecurityGroup = "(objectCategory=group)(groupType:1.2.840.113556.1.4.803:=2147483648)";

    /// <summary>
    /// What someone may do who is in several groups. Groups with the same limit add up. If the limits differ, only what every
    /// one of the groups allows is given, so that nobody can do more in a collection than some group says.
    /// </summary>
    public static (string[] Permissions, int[] Scope) Combine(IReadOnlyList<(string[] Permissions, int[] Scope)> groups)
    {
        if (groups.Count == 0) return ([], []);
        if (groups.All(g => g.Scope.ToHashSet().SetEquals(groups[0].Scope))) return (groups.SelectMany(g => g.Permissions).Distinct().ToArray(), groups[0].Scope);
        var shared = groups[0].Permissions;
        foreach (var g in groups.Skip(1))
            shared = g.Permissions.Contains(Permissions.All) ? shared : shared.Contains(Permissions.All) ? g.Permissions : shared.Intersect(g.Permissions).ToArray();
        return (shared, groups.Any(g => g.Scope.Length == 0) ? [] : groups.SelectMany(g => g.Scope).Distinct().ToArray());
    }

    public static async Task<List<Group>> Find(DirectoryLink link, string baseDn, string netbios, string text, CancellationToken ct)
    {
        var found = new List<Group>();
        await foreach (var e in link.Search(baseDn, $"(&{SecurityGroup}(sAMAccountName=*{DirectoryLink.Escape(text)}*))", ["objectGUID", "sAMAccountName", "description"], ct))
        {
            found.Add(new(DirectoryLink.Guid(e), Name(netbios, e), DirectoryLink.Get(e, "description")));
            if (found.Count == 100) break;
        }
        return found.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static async Task<string?> NameOf(DirectoryLink link, string baseDn, string netbios, Guid group, CancellationToken ct = default)
    {
        await foreach (var e in link.Search(baseDn, $"(&{SecurityGroup}(objectGUID={Bytes(group)}))", ["sAMAccountName"], ct)) return Name(netbios, e);
        return null;
    }

    static string Name(string netbios, LdapEntry e) => $"{netbios}\\{DirectoryLink.Get(e, "sAMAccountName")}";
    static string Bytes(Guid g) => string.Concat(g.ToByteArray().Select(b => $"\\{b:x2}"));

    /// <summary>The groups that have console access and contain this person, directly or through other groups. The domain controller works this out.</summary>
    static async Task<int[]> MemberOf(NpgsqlConnection db, DirectoryLink link, int directory, string baseDn, string dn, CancellationToken ct)
    {
        var groups = (await db.QueryAsync<(int Id, Guid Guid)>("select id, ad_guid from admin_group where directory_id = @directory", new { directory })).ToDictionary(g => g.Guid, g => g.Id);
        if (groups.Count == 0) return [];
        var member = new List<int>();
        await foreach (var e in link.Search(baseDn, $"(&{SecurityGroup}(|{string.Concat(groups.Keys.Select(g => $"(objectGUID={Bytes(g)})"))})(member:1.2.840.113556.1.4.1941:={DirectoryLink.Escape(dn)}))", ["objectGUID"], ct))
            if (groups.TryGetValue(DirectoryLink.Guid(e), out var id)) member.Add(id);
        return member.ToArray();
    }

    /// <summary>
    /// Looks up someone who has no access of their own. Returns their account if a group gives them access, otherwise null.
    /// This happens before the password is sent to the domain, so strangers cannot use this site to lock out other people's accounts.
    /// </summary>
    public static async Task<int?> Admit(NpgsqlConnection db, Pki pki, string name, CancellationToken ct = default)
    {
        var slash = name.IndexOf('\\');
        if (slash < 1 || slash == name.Length - 1) return null;
        if (await db.QuerySingleOrDefaultAsync<(int Id, string BaseDn, string Netbios)?>("select id, base_dn, netbios_name from directory d where lower(netbios_name) = lower(@domain) and sign_in and exists (select 1 from admin_group g where g.directory_id = d.id)", new { domain = name[..slash] }) is not { } d) return null;
        using var link = await DirectoryLink.Open((await DirectorySync.Settings(db, pki, d.Id))!, ct: ct);
        LdapEntry? person = null;
        await foreach (var e in link.Search(d.BaseDn, $"(&(objectCategory=person)(objectClass=user)(sAMAccountName={DirectoryLink.Escape(name[(slash + 1)..])}))", ["objectGUID", "sAMAccountName", "displayName", "userAccountControl"], ct)) { person = e; break; }
        if (person is null || !DirectoryLink.Enabled(person)) return null;
        var guid = DirectoryLink.Guid(person);
        // Someone who was renamed and has an entry of their own: that entry decides, also when it is disabled
        if (await db.ExecuteScalarAsync<int?>("select id from admin_user where ad_guid = @guid and not from_group", new { guid }) is { } own) return own;
        var groups = await MemberOf(db, link, d.Id, d.BaseDn, person.Dn, ct);
        if (groups.Length == 0) { await Leave(db, guid); return null; }
        var p = new { guid, directory = d.Id, groups, user = Name(d.Netbios, person), display = Inventory.Text(DirectoryLink.Get(person, "displayName")) is { Length: > 0 } x ? x : Name(d.Netbios, person) };
        await using var tx = await db.BeginTransactionAsync(ct);
        await db.ExecuteAsync("delete from admin_user where from_group and lower(user_name) = lower(@user) and ad_guid <> @guid", p, tx);
        var id = await db.ExecuteScalarAsync<int?>("update admin_user set user_name = @user, display_name = @display where ad_guid = @guid and from_group returning id", p, tx)
            ?? await db.ExecuteScalarAsync<int>("insert into admin_user (user_name, display_name, directory_id, ad_guid, from_group) values (@user, @display, @directory, @guid, true) returning id", p, tx);
        await SetGroups(db, tx, id, groups);
        await tx.CommitAsync(ct);
        return id;
    }

    static Task SetGroups(NpgsqlConnection db, NpgsqlTransaction? tx, int id, int[] groups) => db.ExecuteAsync("""
        delete from admin_user_group where user_id = @id and not (group_id = any(@groups));
        insert into admin_user_group select @id, g.id from admin_group g where g.id = any(@groups) on conflict do nothing;
        update admin_user set groups_checked = now() where id = @id;
        """, new { id, groups }, tx);
    static Task Leave(NpgsqlConnection db, Guid guid) => db.ExecuteAsync("""
        delete from session s using admin_user u where u.id = s.user_id and u.from_group and u.ad_guid = @guid;
        delete from admin_user_group g using admin_user u where u.id = g.user_id and u.from_group and u.ad_guid = @guid;
        """, new { guid });

    /// <summary>Checks again whether people who are signed in through a group are still in it.</summary>
    public static async Task Recheck(NpgsqlConnection db, Pki pki, int minutes, CancellationToken ct = default)
    {
        var due = (await db.QueryAsync<(int Id, Guid Guid, int Directory, string BaseDn)>("""
            select u.id, u.ad_guid, d.id, d.base_dn from admin_user u join directory d on d.id = u.directory_id
            where u.from_group and exists (select 1 from session s where s.user_id = u.id and s.expires_at > now()) and (u.groups_checked is null or u.groups_checked <= now() - make_interval(mins => @minutes))
            """, new { minutes })).ToList();
        foreach (var domain in due.GroupBy(u => (u.Directory, u.BaseDn)))
        {
            using var link = await DirectoryLink.Open((await DirectorySync.Settings(db, pki, domain.Key.Directory))!, ct: ct);
            foreach (var u in domain)
            {
                var person = await link.FindByGuid(domain.Key.BaseDn, u.Guid, ["userAccountControl"], ct);
                var groups = person is null || !DirectoryLink.Enabled(person) ? [] : await MemberOf(db, link, domain.Key.Directory, domain.Key.BaseDn, person.Dn, ct);
                if (groups.Length == 0) await Leave(db, u.Guid); else await SetGroups(db, null, u.Id, groups);
            }
        }
    }
}
