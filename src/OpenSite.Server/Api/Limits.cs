using Dapper;
using Npgsql;

namespace OpenSite.Server.Api;

/// <summary>What an endpoint means for an administrator who is limited to some collections.</summary>
public enum Limit
{
    /// <summary>Shows or changes nothing that belongs to certain computers.</summary>
    Open,
    /// <summary>The endpoint filters or checks by itself.</summary>
    Self,
    /// <summary>The ID in the address must be a device in one of the administrator's collections.</summary>
    Device,
    /// <summary>The ID must be one of the administrator's collections, or one that is limited by them.</summary>
    Collection,
    /// <summary>As Collection, but not one that defines the limit itself, and not a protected one.</summary>
    Below,
    Deployment, Run
}
public sealed record LimitRule(Limit Limit);

public static class Limits
{
    /// <summary>All that a limited administrator can ever do. The rest concerns the whole site.</summary>
    static readonly string[] Possible = [Permissions.DeviceRead, Permissions.DeviceManage, Permissions.AppRead, Permissions.AppDeploy, Permissions.UpdateRead, Permissions.OsdRead, Permissions.OsdDeploy, Permissions.MonitoringRead, Permissions.SiteRead];
    public static string[] Reduce(string[] held) => Possible.Where(p => Permissions.Has(held, p)).ToArray();

    public static RouteHandlerBuilder Limited(this RouteHandlerBuilder b, Limit limit) => b.WithMetadata(new LimitRule(limit));

    /// <summary>Whether a limited administrator may call this. An endpoint that says nothing about limits is refused.</summary>
    public static async Task<bool> Allows(HttpContext c, Database data, int[] scope, LimitRule? rule)
    {
        if (rule is null) return false;
        if (rule.Limit is Limit.Open or Limit.Self) return true;
        var value = c.Request.RouteValues.GetValueOrDefault("id") ?? c.Request.RouteValues.GetValueOrDefault("collectionId");
        await using var db = await data.Open(c.RequestAborted);
        if (rule.Limit == Limit.Run) return Guid.TryParse(value?.ToString(), out var run) && await db.ExecuteScalarAsync<bool>("select exists (select 1 from osd_run where id = @run and device_in_scope(device_id, @scope))", new { run, scope });
        return int.TryParse(value?.ToString(), out var id) && await db.ExecuteScalarAsync<bool>(rule.Limit switch
        {
            Limit.Device => "select device_in_scope(@id, @scope)",
            Limit.Collection => "select collection_in_scope(@id, @scope)",
            Limit.Below => "select collection_in_scope(@id, @scope) and @id <> all(@scope) and not exists (select 1 from collection where id = @id and protected)",
            Limit.Deployment => "select exists (select 1 from deployment where id = @id and collection_in_scope(collection_id, @scope))",
            _ => "select false"
        }, new { id, scope });
    }

    /// <summary>For endpoints that take IDs in the request. Null means that everything is within the administrator's limit.</summary>
    public static async Task<IResult?> Outside(this HttpContext c, NpgsqlConnection db, IEnumerable<int>? devices = null, IEnumerable<int>? collections = null, NpgsqlTransaction? tx = null)
    {
        if (c.User().Scope is not { } scope) return null;
        return await db.ExecuteScalarAsync<bool>("select exists (select 1 from unnest(@devices) x where not device_in_scope(x, @scope)) or exists (select 1 from unnest(@collections) x where not collection_in_scope(x, @scope))",
            new { devices = devices?.ToArray() ?? [], collections = collections?.ToArray() ?? [], scope }, tx) ? Auth.Problem(403, "Your account is limited to certain collections. This is not in them.") : null;
    }
}
