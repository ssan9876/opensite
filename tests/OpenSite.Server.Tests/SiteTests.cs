using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Npgsql;
using Xunit;

namespace OpenSite.Server.Tests;

/// <summary>Runs the real server over HTTPS against a real PostgreSQL. Set OPENSITE_TEST_DB to host;port;user;password.</summary>
public sealed class SiteFixture : IAsyncLifetime
{
    public const string AdminPassword = "correct horse battery 9";
    static readonly string[] Pg = (Environment.GetEnvironmentVariable("OPENSITE_TEST_DB") ?? "localhost;5441;opensite_test;lab-only-password").Split(';');
    public DatabaseSettings Db { get; } = new(Pg[0], int.Parse(Pg[1]), "t_" + Guid.NewGuid().ToString("N"), Pg[2], Pg[3]);
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "opensite-test-" + Guid.NewGuid().ToString("N"));
    public DataDirectory Data { get; private set; } = null!;
    public int Port { get; private set; }
    public string Authority => OpenSite.Protocol.Trust.Fingerprint(new Pki(Data).CaPublic);
    WebApplication? _app;

    public SetupRequest Request(string? password = null) =>
        new("LAB", "Lab site", "localhost", Path.Combine(Root, "content"), Db, new("admin", password ?? AdminPassword));

    public HttpClient Client(string? setupToken = null)
    {
        var c = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true, CookieContainer = new() }) { BaseAddress = new($"https://localhost:{Port}") };
        c.DefaultRequestHeaders.Add("X-OpenSite", "1");
        if (setupToken is not null) c.DefaultRequestHeaders.Add("X-Setup-Token", setupToken);
        return c;
    }

    public async Task<HttpClient> SignIn(string user = "admin", string password = AdminPassword)
    {
        var c = Client();
        (await c.PostAsJsonAsync("/api/login", new { userName = user, password })).EnsureSuccessStatusCode();
        return c;
    }

    public async Task<NpgsqlConnection> Sql() { var c = new NpgsqlConnection(Db.ConnectionString()); await c.OpenAsync(); return c; }

    public async Task InitializeAsync()
    {
        using (var l = new TcpListener(IPAddress.Loopback, 0)) { l.Start(); Port = ((IPEndPoint)l.LocalEndpoint).Port; }
        Data = new DataDirectory(Root);
        _app = ServerApp.Build(Data, Port);
        await _app.StartAsync();
        await SetupIsProtected();
        var ok = await Client(Data.SetupToken()).PostAsJsonAsync("/api/setup/install", Request());
        if (!ok.IsSuccessStatusCode) throw new Exception(await ok.Content.ReadAsStringAsync());
        Assert.Equal("ok", await Client().GetStringAsync("/healthz"));
    }

    async Task SetupIsProtected()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client().GetAsync("/api/setup/begin")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Client("wrong").PostAsJsonAsync("/api/setup/install", Request())).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Client().GetAsync("/api/site")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Client().GetAsync("/healthz")).StatusCode);
        var weak = await Client(Data.SetupToken()).PostAsJsonAsync("/api/setup/install", Request("short"));
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        Assert.False(File.Exists(Data.ConfigFile));
    }

    public async Task DisposeAsync()
    {
        if (_app is not null) { await _app.StopAsync(); await _app.DisposeAsync(); }
        NpgsqlConnection.ClearAllPools();
        await using (var c = new NpgsqlConnection(Db.ConnectionString("postgres"))) { await c.OpenAsync(); await c.ExecuteAsync($"drop database if exists {Db.Name} with (force)"); }
        Directory.Delete(Root, true);
    }
}

public sealed class SiteTests(SiteFixture site) : IClassFixture<SiteFixture>
{
    static async Task<string> Error(HttpResponseMessage r) => (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
    static async Task<int> RoleId(HttpClient c, string name) =>
        (await c.GetFromJsonAsync<JsonElement>("/api/roles")).EnumerateArray().Single(r => r.GetProperty("name").GetString() == name).GetProperty("id").GetInt32();
    static async Task<int> UserId(HttpClient c, string name) =>
        (await c.GetFromJsonAsync<JsonElement>("/api/admin-users")).EnumerateArray().Single(r => r.GetProperty("userName").GetString() == name).GetProperty("id").GetInt32();

    async Task<HttpClient> NewUser(HttpClient admin, string name, string role)
    {
        const string temp = "temporary pass 12", final = "final passphrase 34";
        (await admin.PostAsJsonAsync("/api/admin-users", new { userName = name, enabled = true, roleIds = new[] { await RoleId(admin, role) }, password = temp })).EnsureSuccessStatusCode();
        var c = await site.SignIn(name, temp);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("/api/site")).StatusCode); // must change password first
        (await c.PostAsJsonAsync("/api/me/password", new { current = temp, @new = final })).EnsureSuccessStatusCode();
        return c;
    }

    [Fact]
    public async Task Setup_creates_site_and_cannot_run_twice()
    {
        using var c = await site.SignIn();
        var s = await c.GetFromJsonAsync<JsonElement>("/api/site");
        Assert.Equal("LAB", s.GetProperty("code").GetString());
        Assert.False(File.Exists(site.Data.TokenFile));
        Assert.Equal(HttpStatusCode.Conflict, (await site.Client("x").PostAsJsonAsync("/api/setup/install", site.Request())).StatusCode);
        Assert.Equal("Fail", (await SetupEngine.CheckDatabase(site.Db)).Status); // refuses a database that is in use
    }

    [Fact]
    public async Task Every_api_except_the_public_ones_needs_sign_in()
    {
        using var c = site.Client();
        foreach (var p in new[] { "/api/me", "/api/site", "/api/site-systems", "/api/audit", "/api/status-messages", "/api/roles", "/api/admin-users", "/api/permissions", "/api/devices", "/api/users", "/api/collections", "/api/install-commands", "/api/directories", "/api/client-settings" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync(p)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/ping")).StatusCode);
    }

    [Fact]
    public async Task Requests_without_the_custom_header_are_refused()
    {
        using var c = site.Client();
        c.DefaultRequestHeaders.Remove("X-OpenSite");
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/login", new { userName = "admin", password = SiteFixture.AdminPassword })).StatusCode);
    }

    [Fact]
    public async Task Failed_sign_ins_look_the_same_and_lock_the_account()
    {
        using var admin = await site.SignIn();
        (await NewUser(admin, "lockme", "Read-only Analyst")).Dispose();
        using var c = site.Client();
        var unknown = await Error(await c.PostAsJsonAsync("/api/login", new { userName = "nobody", password = "wrong wrong wrong" }));
        for (var i = 0; i < 10; i++)
            Assert.Equal(unknown, await Error(await c.PostAsJsonAsync("/api/login", new { userName = "lockme", password = "wrong wrong wrong" })));
        var right = await c.PostAsJsonAsync("/api/login", new { userName = "lockme", password = "final passphrase 34" });
        Assert.Equal(HttpStatusCode.Unauthorized, right.StatusCode);
        Assert.Equal(unknown, await Error(right));
    }

    [Fact]
    public async Task Read_only_role_can_view_but_not_change()
    {
        using var admin = await site.SignIn();
        using var c = await NewUser(admin, "viewer", "Read-only Analyst");
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/admin-users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PutAsJsonAsync("/api/site", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("/api/roles", new { name = "x", permissions = new[] { "site.read" } })).StatusCode);
    }

    [Fact]
    public async Task Security_administrator_cannot_escalate()
    {
        using var admin = await site.SignIn();
        using var sec = await NewUser(admin, "secadmin", "Security Administrator");
        var full = await RoleId(admin, "Full Administrator");
        var me = await UserId(admin, "secadmin");
        var boss = await UserId(admin, "admin");
        var give = new { displayName = "x", enabled = true, roleIds = new[] { full } };
        Assert.Equal(HttpStatusCode.BadRequest, (await sec.PutAsJsonAsync($"/api/admin-users/{me}", give)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await sec.PostAsJsonAsync("/api/admin-users", new { userName = "evil", enabled = true, roleIds = new[] { full }, password = "temporary pass 12" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await sec.PostAsJsonAsync("/api/roles", new { name = "evil", permissions = new[] { "osd.deploy" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sec.PostAsJsonAsync($"/api/admin-users/{boss}/password", new { password = "taken over 1234" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sec.DeleteAsync($"/api/admin-users/{boss}")).StatusCode);
    }

    [Fact]
    public async Task Last_full_administrator_is_protected()
    {
        using var admin = await site.SignIn();
        var id = await UserId(admin, "admin");
        var ro = await RoleId(admin, "Read-only Analyst");
        Assert.Contains("Full Administrator", await Error(await admin.PutAsJsonAsync($"/api/admin-users/{id}", new { displayName = "a", enabled = true, roleIds = new[] { ro } })));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.DeleteAsync($"/api/admin-users/{id}")).StatusCode);
    }

    [Fact]
    public async Task Disabling_a_user_ends_their_session_and_is_audited()
    {
        using var admin = await site.SignIn();
        using var c = await NewUser(admin, "leaver", "Read-only Analyst");
        var id = await UserId(admin, "leaver");
        var role = await RoleId(admin, "Read-only Analyst");
        (await admin.PutAsJsonAsync($"/api/admin-users/{id}", new { displayName = "L", enabled = false, roleIds = new[] { role } })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/me")).StatusCode);
        var log = await admin.GetFromJsonAsync<JsonElement>("/api/audit");
        Assert.Contains(log.EnumerateArray(), a => a.GetProperty("action").GetString() == "Change user" && a.GetProperty("objectName").GetString() == "leaver");
    }

    [Fact]
    public async Task Sign_out_ends_the_session()
    {
        using var c = await site.SignIn();
        (await c.PostAsync("/api/logout", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task Custom_role_lifecycle()
    {
        using var c = await site.SignIn();
        var made = await c.PostAsJsonAsync("/api/roles", new { name = "Helpdesk", description = "", permissions = new[] { "device.read" } });
        var id = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsJsonAsync("/api/roles", new { name = "HELPDESK", permissions = new[] { "device.read" } })).StatusCode);
        (await c.PutAsJsonAsync($"/api/roles/{id}", new { name = "Helpdesk", permissions = new[] { "device.read", "site.read" } })).EnsureSuccessStatusCode();
        (await c.DeleteAsync($"/api/roles/{id}")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.DeleteAsync($"/api/roles/{await RoleId(c, "Full Administrator")}")).StatusCode);
    }

    [Fact]
    public async Task Secrets_are_not_stored_in_plain_text()
    {
        using var c = await site.SignIn();
        await using var db = await site.Sql();
        Assert.DoesNotContain(SiteFixture.AdminPassword, await db.ExecuteScalarAsync<string>("select password_hash from admin_user where user_name = 'admin'") ?? "");
        Assert.DoesNotContain(site.Db.Password, await (await c.GetAsync("/api/site")).Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("AB", false)]
    [InlineData("ab1", false)]
    [InlineData("CON", false)]
    [InlineData("LA1", true)]
    public void Site_code_rules(string code, bool ok) =>
        Assert.Equal(ok, !SetupEngine.Validate(site.Request() with { SiteCode = code }).ContainsKey("siteCode"));
}
