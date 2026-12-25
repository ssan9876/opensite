using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace OpenSite.Server.Api;

public static class SetupApi
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/setup/state", (Database data) => new { configured = data.IsConfigured, version = Info.Version }).WithMetadata(new AnonymousApi());

        var g = api.MapGroup("/setup").WithMetadata(new AnonymousApi());
        g.AddEndpointFilter(async (ctx, next) =>
        {
            var c = ctx.HttpContext;
            if (c.RequestServices.GetRequiredService<Database>().IsConfigured) return Auth.Problem(409, "This server is already configured.");
            var expected = Encoding.UTF8.GetBytes(c.RequestServices.GetRequiredService<DataDirectory>().SetupToken());
            var given = Encoding.UTF8.GetBytes(c.Request.Headers["X-Setup-Token"].ToString().Trim());
            return CryptographicOperations.FixedTimeEquals(expected, given) ? await next(ctx) : Auth.Problem(401, "The setup code is not correct.");
        });
        g.MapGet("/begin", (SetupEngine s, DataDirectory d) => new
        {
            checks = s.Prerequisites(), hostName = Dns.GetHostName(), contentPath = SetupEngine.DefaultContentPath, platform = Info.Platform
        });
        g.MapPost("/check-content", (PathRequest r) => SetupEngine.CheckContentPath(r.Path ?? ""));
        g.MapPost("/check-database", (DatabaseSettings s) => SetupEngine.CheckDatabase(s));
        g.MapPost("/validate", (SetupRequest r) => SetupEngine.Validate(r));
        g.MapPost("/install", async (SetupRequest r, SetupEngine s) =>
        {
            var steps = new List<string>();
            try { await s.Install(r, steps.Add); return Results.Ok(new { steps }); }
            catch (SetupException e) { return Results.Json(new { error = e.Message, steps }, statusCode: 400); }
        });
    }
    public sealed record PathRequest(string? Path);
}
