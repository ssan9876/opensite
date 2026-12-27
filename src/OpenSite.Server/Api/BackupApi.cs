using Dapper;

namespace OpenSite.Server.Api;

/// <summary>A null password keeps the stored one. An empty folder switches the daily backup off.</summary>
public sealed record BackupInput(string? Folder, int Hour, int Keep, string? Password);

/// <summary>A backup holds every secret of the site, so only a Full Administrator can set it up.</summary>
public static class BackupApi
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/backup", async (Database data, BackupService service) =>
        {
            await using var db = await data.Open();
            var s = await db.QuerySingleAsync<(string Folder, int Hour, int Keep, bool HasPassword, DateTime? LastAttempt, DateTime? LastSuccess, string LastFile, string LastError)>("select folder, hour, keep, password is not null, last_attempt, last_success, last_file, last_error from backup_settings");
            return new { s.Folder, s.Hour, s.Keep, s.HasPassword, s.LastAttempt, s.LastSuccess, s.LastFile, s.LastError, status = service.Running ? "Running" : s.LastError.Length > 0 ? "Error" : s.Folder.Length == 0 ? "Off" : "OK" };
        }).Needs(Permissions.SiteRead);

        api.MapPut("/backup", async (BackupInput r, HttpContext c, Database data, Pki pki) =>
        {
            var folder = r.Folder?.Trim() ?? "";
            if (r.Hour is < 0 or > 23 || r.Keep is < 1 or > 365) return Auth.Problem(400, "Choose an hour, and keep 1 to 365 backups.");
            if (r.Password is { Length: < Backup.MinPassword or > 200 }) return Auth.Problem(400, $"The password needs {Backup.MinPassword} to 200 characters.");
            await using var db = await data.Open();
            if (folder.Length > 0)
            {
                if (r.Password is null && !await db.ExecuteScalarAsync<bool>("select password is not null from backup_settings")) return Auth.Problem(400, "Enter a password. Without it, nobody can restore the backup.");
                if (SetupEngine.CheckContentPath(folder) is { Status: "Fail" } bad) return Auth.Problem(400, bad.Detail);
            }
            await db.ExecuteAsync("update backup_settings set folder = @folder, hour = @Hour, keep = @Keep, password = coalesce(@box, password), last_error = ''", new { folder, r.Hour, r.Keep, box = r.Password is null ? null : pki.Protect(r.Password) });
            await c.Audit(db, "Change backup settings", "Site", data.Config!.SiteCode, detail: folder.Length == 0 ? "Off" : $"{folder}, daily at {r.Hour}:00, keeps {r.Keep}{(r.Password is null ? "" : ", new password")}");
            return Results.NoContent();
        }).Needs(Permissions.All);

        api.MapPost("/backup/run", async (HttpContext c, Database data, BackupService service) =>
        {
            await using (var db = await data.Open()) await c.Audit(db, "Back up site", "Site", data.Config!.SiteCode);
            return await service.Run(CancellationToken.None) is { } problem ? Auth.Problem(400, problem) : Results.NoContent();
        }).Needs(Permissions.All);
    }
}
