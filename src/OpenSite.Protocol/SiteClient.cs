using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace OpenSite.Protocol;

public sealed class SiteException(HttpStatusCode status, string message) : Exception(message) { public HttpStatusCode Status => status; }

/// <summary>
/// Client side of the management point. The fixed TLS server name tells the site server to ask for a client certificate
/// and to present its site-issued certificate, so browsers on the same port are never asked for one.
/// </summary>
public sealed class SiteClient : IDisposable
{
    public const string TlsName = "opensite-agent";
    readonly HttpClient _http;

    public SiteClient(string server, int port, X509Certificate2 ca, X509Certificate2? identity = null)
        : this(server, port, (cert, _) => cert.MatchesHostname(server) && Trust.IssuedBy(cert, ca, Trust.ServerAuth), identity) { }

    SiteClient(string server, int port, Func<X509Certificate2, SslPolicyErrors, bool> trusted, X509Certificate2? identity)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(30),
            ConnectCallback = async (_, ct) =>
            {
                var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await s.ConnectAsync(server, port, ct); return new NetworkStream(s, ownsSocket: true); }
                catch { s.Dispose(); throw; }
            },
            SslOptions = new()
            {
                RemoteCertificateValidationCallback = (_, cert, _, errors) => cert is X509Certificate2 c && trusted(c, errors),
                ClientCertificateContext = identity is null ? null : SslStreamCertificateContext.Create(identity, null, offline: true)
            }
        };
        _http = new(handler) { BaseAddress = new($"https://{TlsName}:{port}/mp/"), Timeout = TimeSpan.FromSeconds(100) };
    }

    /// <summary>Gets the site authority and accepts it only if it matches the fingerprint from the install command.</summary>
    public static async Task<X509Certificate2> FetchAuthority(string server, int port, string fingerprint, CancellationToken ct = default)
    {
        using var c = new SiteClient(server, port, (_, _) => true, null); // nothing secret is sent, and the answer is checked below
        var ca = X509CertificateLoader.LoadCertificate(await c._http.GetByteArrayAsync("authority", ct));
        if (string.Equals(Trust.Fingerprint(ca), fingerprint.Replace(":", ""), StringComparison.OrdinalIgnoreCase)) return ca;
        ca.Dispose();
        throw new CryptographicException("The server's site certificate does not match the install command. Another server may be answering at this address.");
    }

    public Task<EnrollResponse> Enroll(EnrollRequest r, CancellationToken ct = default) => Send("enroll", r, ProtocolJson.Default.EnrollRequest, ProtocolJson.Default.EnrollResponse, ct);
    public Task<RenewResponse> Renew(RenewRequest r, CancellationToken ct = default) => Send("renew", r, ProtocolJson.Default.RenewRequest, ProtocolJson.Default.RenewResponse, ct);
    public Task<SignedPolicy> CheckIn(CheckIn r, CancellationToken ct = default) => Send("check-in", r, ProtocolJson.Default.CheckIn, ProtocolJson.Default.SignedPolicy, ct);

    public async Task SendInventory(InventoryReport r, CancellationToken ct = default)
    {
        using var a = await _http.PostAsJsonAsync("inventory", r, ProtocolJson.Default.InventoryReport, ct);
        await Check(a, ct);
    }

    /// <summary>Waits up to a minute. True means the site has something for this device now.</summary>
    public async Task<bool> Wait(CancellationToken ct = default)
    {
        using var a = await _http.GetAsync("wait", ct);
        await Check(a, ct);
        return a.StatusCode == HttpStatusCode.OK;
    }

    async Task<TOut> Send<TIn, TOut>(string path, TIn body, JsonTypeInfo<TIn> input, JsonTypeInfo<TOut> output, CancellationToken ct)
    {
        using var a = await _http.PostAsJsonAsync(path, body, input, ct);
        await Check(a, ct);
        return await a.Content.ReadFromJsonAsync(output, ct) ?? throw new SiteException(a.StatusCode, "The site server sent an empty answer.");
    }

    static async Task Check(HttpResponseMessage a, CancellationToken ct)
    {
        if (a.IsSuccessStatusCode) return;
        string? message = null;
        try { message = (await a.Content.ReadFromJsonAsync(ProtocolJson.Default.ErrorResponse, ct))?.Error; } catch (Exception e) when (e is JsonException or NotSupportedException) { }
        throw new SiteException(a.StatusCode, message ?? $"The site server answered with error {(int)a.StatusCode}.");
    }

    public void Dispose() => _http.Dispose();
}
