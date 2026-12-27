using Dapper;
using OpenSite.Protocol;

namespace OpenSite.Server.Api;

/// <summary>A null value of a hidden variable keeps the stored one.</summary>
public sealed record VariableInput(string? Name, string? Value, bool Hidden);
public sealed record VariablesInput(VariableInput[]? Items);

/// <summary>Variables that devices and collections bring into task sequences.</summary>
public static class VariableApi
{
    public static void Map(RouteGroupBuilder api)
    {
        foreach (var (path, column) in new[] { ("devices", "device_id"), ("collections", "collection_id") })
        {
            var (table, type) = column == "device_id" ? ("device", "Device") : ("collection", "Collection");
            api.MapGet($"/{path}/{{id:int}}/variables", async (int id, Database data) =>
            {
                await using var db = await data.Open();
                return await db.QueryAsync($"select name, value, box is not null as hidden from variable where {column} = @id order by lower(name)", new { id });
            }).Needs(Permissions.OsdRead).Limited(column == "device_id" ? Limit.Device : Limit.Collection);

            api.MapPut($"/{path}/{{id:int}}/variables", async (int id, VariablesInput r, HttpContext c, Database data, Pki pki) =>
            {
                var items = r.Items ?? [];
                if (items.Length > 200) return Auth.Problem(400, "Up to 200 variables are possible.");
                foreach (var i in items)
                {
                    if (SequenceRules.VariableProblem(i.Name) is { } bad) return Auth.Problem(400, bad);
                    if (i.Value?.Length > 4000 || i.Value is not null && i.Value.Any(ch => char.IsControl(ch))) return Auth.Problem(400, $"The value of {i.Name} is too long or has more than one line.");
                }
                if (items.DistinctBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Count() != items.Length) return Auth.Problem(400, "Two variables have the same name.");
                await using var db = await data.Open();
                await using var tx = await db.BeginTransactionAsync();
                if (await db.ExecuteScalarAsync<string?>($"select name from {table} where id = @id {(table == "collection" ? "and not users " : "")}for update", new { id }, tx) is not { } name) return Auth.Problem(404, $"The {table} no longer exists.");
                var old = (await db.QueryAsync<(string Name, byte[] Box)>($"select name, box from variable where {column} = @id and box is not null", new { id }, tx)).ToDictionary(v => v.Name, v => v.Box, StringComparer.OrdinalIgnoreCase);
                await db.ExecuteAsync($"delete from variable where {column} = @id", new { id }, tx);
                foreach (var i in items)
                {
                    byte[]? box = null;
                    if (i.Hidden && i.Value is null && !old.TryGetValue(i.Name!, out box)) return Auth.Problem(400, $"Enter a value for {i.Name}.");
                    if (i.Hidden) box ??= pki.Protect(i.Value!);
                    else if (i.Value is null) return Auth.Problem(400, $"Enter a value for {i.Name}."); // showing a hidden value again needs the value
                    await db.ExecuteAsync($"insert into variable ({column}, name, value, box) values (@id, @Name, @value, @box)", new { id, i.Name, value = i.Hidden ? null : i.Value, box }, tx);
                }
                await c.Audit(db, "Change variables", type, name, detail: items.Length == 0 ? "None" : string.Join(", ", items.Select(i => i.Name)), tx: tx);
                await tx.CommitAsync();
                return Results.NoContent();
            }).Needs(Permissions.OsdManage);
        }
    }
}
