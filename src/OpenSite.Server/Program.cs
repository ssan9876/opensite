using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.FileProviders;
using Npgsql;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using OpenSite.Protocol;
using OpenSite.Server;
using OpenSite.Server.Api;

var command = args.FirstOrDefault() ?? (OperatingSystem.IsWindows() && Path.GetFileNameWithoutExtension(Environment.ProcessPath)!.Contains("setup", StringComparison.OrdinalIgnoreCase) ? "install" : "run");
try
{
    switch (command)
    {
        case "run":
            await ServerApp.Build(new DataDirectory(), int.TryParse(Environment.GetEnvironmentVariable("OPENSITE_PORT"), out var p) ? p : DataDirectory.DefaultPort).RunAsync();
            return 0;
        case "install" when OperatingSystem.IsWindows(): return WindowsInstaller.Install(!args.Contains("--quiet"), args.Contains("--confirmed"));
        case "uninstall" when OperatingSystem.IsWindows(): return WindowsInstaller.Uninstall();
        case "setup":
        {
            var i = Array.IndexOf(args, "--answer-file");
            if (i < 0 || i + 1 >= args.Length) { Console.Error.WriteLine("Usage: opensite-server setup --answer-file <file.json, or - for standard input>"); return 2; }
            var request = JsonSerializer.Deserialize<SetupRequest>(args[i + 1] == "-" ? Console.OpenStandardInput() : File.OpenRead(args[i + 1]), DataDirectory.Json) ?? throw new SetupException("The answer file is empty.");
            var data = new DataDirectory();
            var engine = new SetupEngine(data, new Pki(data));
            foreach (var c in engine.Prerequisites()) Console.WriteLine($"[{c.Status}] {c.Name}: {c.Detail} {c.Fix}");
            await engine.Install(request, s => Console.WriteLine(s + "..."));
            Console.WriteLine($"Site {request.SiteCode} is ready at https://{request.HostName}:{DataDirectory.DefaultPort}/");
            return 0;
        }
        case "reset-password":
        {
            if (args.Length < 2) { Console.Error.WriteLine("Usage: opensite-server reset-password <user>"); return 2; }
            await using var data = new Database(new DataDirectory());
            await using var db = await data.Open();
            var temporary = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(10)).ToLowerInvariant();
            var n = await db.ExecuteAsync("update admin_user set password_hash = @hash, must_change_password = true, enabled = true, failed_count = 0, locked_until = null where lower(user_name) = lower(@user) and directory_id is null", new { hash = Passwords.Hash(temporary), user = args[1] });
            if (n == 0) { Console.Error.WriteLine("No local user has this name."); return 1; }
            await db.ExecuteAsync("delete from session where user_id = (select id from admin_user where lower(user_name) = lower(@user))", new { user = args[1] });
            await db.ExecuteAsync("insert into audit_log (user_name, action, object_type, object_name) values ('command line', 'Reset password', 'User', @user)", new { user = args[1] });
            Console.WriteLine($"Temporary password: {temporary}");
            return 0;
        }
        case "reset-console-access":
        {
            await using var data = new Database(new DataDirectory());
            await using var db = await data.Open();
            await db.ExecuteAsync("update site set approved_consoles_only = false, console_networks = '{}'; insert into audit_log (user_name, action, object_type) values ('command line', 'Reset console access', 'Site')");
            Console.WriteLine("The console can be used from web browsers and from any address again.");
            return 0;
        }
        case "fingerprint":
        {
            var print = new Pki(new DataDirectory()).ServerCertificate.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);
            foreach (var row in print.Chunk(16)) Console.WriteLine(string.Join(":", row.Chunk(2).Select(x => new string(x))));
            return 0;
        }
        case "backup" or "check-backup" or "restore":
        {
            if (args.Length < 2 || args[1].StartsWith("--")) { Console.Error.WriteLine(command == "restore" ? "Usage: opensite-server restore <file> [--database <host;port;name;user>] [--content <folder>]" : $"Usage: opensite-server {command} <file>"); return 2; }
            string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
            var file = args[1];
            if (command == "backup" && File.Exists(file)) throw new BackupException("This file exists already.");
            var password = Secret("OPENSITE_BACKUP_PASSWORD", command == "backup" ? $"Choose a password for the backup (at least {Backup.MinPassword} characters): " : "Password of the backup: ");
            var folder = new DataDirectory();
            if (command == "backup")
            {
                if (password.Length < Backup.MinPassword) throw new BackupException($"The password needs at least {Backup.MinPassword} characters.");
                await using var data = new Database(folder);
                await using var db = await data.Open();
                await using (var to = Backup.NewFile(file)) await Backup.Write(db, folder, password, to, default);
            }
            BackupInfo info;
            if (command == "restore")
            {
                DatabaseSettings? target = null;
                if (Option("--database") is { } d) target = d.Split(';') is [var host, var port, var name, var user] && int.TryParse(port, out var number) ? new(host, number, name, user, Secret("OPENSITE_DB_PASSWORD", $"Password of the database login {user}: ")) : throw new BackupException("Give the database as host;port;name;user.");
                info = await Backup.Restore(folder, password, () => File.OpenRead(file), target, Option("--content"), s => Console.WriteLine(s + "..."));
                Console.WriteLine("Restored. Start the service now. If the content folder was not copied as well, use Update Content on each application, package and image.");
            }
            else using (var from = File.OpenRead(file)) info = Backup.Check(password, from);
            Console.WriteLine($"Site {info.SiteCode} on {info.HostName}, version {info.Version}, {info.At.ToLocalTime():yyyy-MM-dd HH:mm}, {info.Tables.Count} tables. The backup is complete.");
            return 0;
        }
        case "version": Console.WriteLine(Info.Version); return 0;
        default:
            Console.Error.WriteLine("Commands: run, setup --answer-file <file>, reset-password <user>, reset-console-access, fingerprint, backup <file>, check-backup <file>, restore <file>, version" + (OperatingSystem.IsWindows() ? ", install [--quiet], uninstall" : ""));
            return 2;
    }
}
catch (Exception e) when (command != "run" && e is SetupException or BackupException or InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or Npgsql.NpgsqlException)
{
    Console.Error.WriteLine("Error: " + e.Message);
    return 1;
}

static string Secret(string variable, string question)
{
    if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } set) return set;
    Console.Write(question);
    if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
    var text = new System.Text.StringBuilder();
    for (ConsoleKeyInfo k; (k = Console.ReadKey(true)).Key != ConsoleKey.Enter;)
        if (k.Key == ConsoleKey.Backspace) { if (text.Length > 0) text.Length--; }
        else if (!char.IsControl(k.KeyChar)) text.Append(k.KeyChar);
    Console.WriteLine();
    return text.ToString();
}

public static class ServerApp
{
    public static WebApplication Build(DataDirectory data, int port)
    {
        var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        b.Services.AddWindowsService(o => o.ServiceName = "OpenSiteServer");
        b.Services.AddSystemd();
        b.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        var pki = new Pki(data);
        b.Services.AddSingleton(data).AddSingleton(pki).AddSingleton<Database>().AddSingleton<SetupEngine>().AddSingleton<Notifier>().AddSingleton<DpNotifier>().AddSingleton<RemoteInstaller>().AddSingleton(new Listener(port));
        b.Services.AddSingleton<CollectionEvaluator>().AddHostedService(s => s.GetRequiredService<CollectionEvaluator>());
        b.Services.AddSingleton<DirectorySync>().AddHostedService(s => s.GetRequiredService<DirectorySync>());
        b.Services.AddSingleton<ContentLibrary>().AddHostedService(s => s.GetRequiredService<ContentLibrary>());
        b.Services.AddSingleton<OsdService>().AddSingleton<MediaBuilder>().AddHostedService<SiteBoot>();
        b.Services.AddHostedService<Maintenance>().AddSingleton<BackupService>().AddHostedService(s => s.GetRequiredService<BackupService>());
        b.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 1024 * 1024;
            k.ListenAnyIP(port, l => l.UseHttps(new TlsHandshakeCallbackOptions { OnConnection = c => ValueTask.FromResult(Tls(pki, c.ClientHelloInfo.ServerName)) }));
        });
        var app = b.Build();
        var log = app.Logger;

        app.UseExceptionHandler(e => e.Run(async c =>
        {
            // Details go to the log only
            log.LogError(c.Features.Get<IExceptionHandlerFeature>()?.Error, "Request failed: {Path}", c.Request.Path);
            c.Response.StatusCode = 500;
            await c.Response.WriteAsJsonAsync(new { error = "The server could not complete the request. See the server log." });
        }));
        app.Use((c, next) =>
        {
            var h = c.Response.Headers;
            h["X-Content-Type-Options"] = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            h["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            if (c.Request.Path.StartsWithSegments("/api")) h.CacheControl = "no-store";
            return next();
        });
        app.UseRouting();
        app.Use(async (c, next) =>
        {
            if (c.Request.Path.StartsWithSegments("/mp") || c.Request.Path.StartsWithSegments("/content")) { await ClientApi.Gate(c, next); return; }
            if (c.Request.Path.StartsWithSegments("/dp")) { await DpApi.Gate(c, next); return; }
            if (!c.Request.Path.StartsWithSegments("/api")) { await next(); return; }
            var ep = c.GetEndpoint();
            // Browsers cannot add this header from another site, which blocks forged requests
            if (!HttpMethods.IsGet(c.Request.Method) && c.Request.Headers["X-OpenSite"] != "1") { await Deny(c, 400, "Missing X-OpenSite header."); return; }
            var db = c.RequestServices.GetRequiredService<Database>();
            var setup = c.Request.Path.StartsWithSegments("/api/setup");
            if (!setup && !db.IsConfigured) { await Deny(c, 409, "This server has not been set up yet."); return; }
            if (db.IsConfigured)
            {
                await using var link = await db.Open(c.RequestAborted);
                if (!await ConsoleAccess.AddressAllowed(link, c.Connection.RemoteIpAddress)) { await Deny(c, 403, "The console may not be used from this address."); return; }
            }
            if (ep is null || ep.Metadata.GetMetadata<AnonymousApi>() is not null) { await next(); return; }
            if (await Auth.Load(c, db) is not { } user) { await Deny(c, 401, "Sign in to continue."); return; }
            c.Items["user"] = user;
            var expiredOk = ep.Metadata.GetMetadata<AllowPasswordExpired>() is not null;
            if (user.MustChangePassword && !expiredOk) { await Deny(c, 403, "Change your password first."); return; }
            // Fail closed: an endpoint that declares no permission is refused rather than left open
            var needs = ep.Metadata.GetMetadata<Requires>();
            if (needs is null ? !expiredOk : !Permissions.Has(user.Permissions, needs.Permission)) { await Deny(c, 403, "You do not have permission to do this."); return; }
            if (user.Scope is { } scope && !expiredOk && !await Limits.Allows(c, db, scope, ep.Metadata.GetMetadata<LimitRule>())) { await Deny(c, 403, "Your account is limited to certain collections, so you cannot do this here."); return; }
            await next();
        });
        var api = app.MapGroup("/api");
        SetupApi.Map(api);
        Auth.Map(api);
        AdminApi.Map(api);
        DeviceApi.Map(api);
        DirectoryApi.Map(api);
        ContentApi.Map(api);
        UploadApi.Map(api);
        DistributionApi.Map(api);
        SoftwareApi.Map(api);
        OsdApi.Map(api);
        UpdateApi.Map(api);
        DriverApi.Map(api);
        VariableApi.Map(api);
        BackupApi.Map(api);
        OsdApi.MapComputers(app);
        ClientApi.Map(app);
        DpApi.Map(app);
        app.Map("/api/{**rest}", () => Auth.Problem(404, "Not found.")).WithMetadata(new AnonymousApi());

        // For monitoring tools. Says only whether the site works, so it needs no sign-in.
        app.MapGet("/healthz", async (Database db, CancellationToken stop) =>
        {
            if (!db.IsConfigured) return Results.Text("not set up", statusCode: 503);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(5000);
            try { await using var link = await db.Open(limit.Token); await link.ExecuteScalarAsync<int>(new CommandDefinition("select 1", cancellationToken: limit.Token)); return Results.Text("ok"); }
            catch (Exception e) when (e is NpgsqlException or OperationCanceledException) { return Results.Text("database unavailable", statusCode: 503); }
        });

        var files = new ManifestEmbeddedFileProvider(typeof(ServerApp).Assembly, "wwwroot");
        app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
        app.MapFallback(async c =>
        {
            var index = files.GetFileInfo("index.html");
            if (!index.Exists) { c.Response.StatusCode = 404; await c.Response.WriteAsync("The web console was not included in this build."); return; }
            c.Response.ContentType = "text/html; charset=utf-8";
            c.Response.Headers.CacheControl = "no-cache";
            await using var s = index.CreateReadStream();
            await s.CopyToAsync(c.Response.Body);
        });

        if (data.LoadConfig() is null)
        {
            data.SetupToken();
            log.LogWarning("This server is not set up yet. Open https://{Host}:{Port}/ and enter the setup code from {File}", System.Net.Dns.GetHostName(), port, data.TokenFile);
        }
        return app;
    }

    /// <summary>Agents ask for a fixed server name, and only they are asked for a certificate. Browsers never see a certificate prompt.</summary>
    static SslServerAuthenticationOptions Tls(Pki pki, string name)
    {
        if (name != SiteClient.TlsName) return new() { ServerCertificate = pki.ServerCertificate };
        return new()
        {
            ServerCertificate = pki.SiteCertificate, ClientCertificateRequired = true,
            // No certificate is allowed here for enrolment; ClientApi.Gate refuses it everywhere else
            RemoteCertificateValidationCallback = (_, cert, _, _) => cert is null || cert is X509Certificate2 c && Trust.IssuedBy(c, pki.CaPublic, Trust.ClientAuth)
        };
    }

    static Task Deny(HttpContext c, int status, string message)
    {
        c.Response.StatusCode = status;
        return c.Response.WriteAsJsonAsync(new { error = message });
    }
}
