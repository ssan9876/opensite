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
public sealed class SiteClient : IDisposable, IContentSource
{
    public const string TlsName = "opensite-agent";
    readonly HttpClient _http;

    /// <param name="address">Where to connect if the name cannot be looked up. The certificate must still be for the name.</param>
    public SiteClient(string server, int port, X509Certificate2 ca, X509Certificate2? identity = null, string? address = null)
        : this(address ?? server, port, (cert, _) => cert.MatchesHostname(server) && Trust.IssuedBy(cert, ca, Trust.ServerAuth), identity) { }

    /// <summary>For a computer that is being installed. Until it is enrolled, the secret of its run takes the place of a certificate.</summary>
    public static SiteClient ForRun(string server, int port, X509Certificate2 ca, string secret, string? address)
    {
        var c = new SiteClient(server, port, ca, null, address) { _run = true };
        c._http.DefaultRequestHeaders.Add(RunHeader, secret);
        return c;
    }
    public const string RunHeader = "X-OpenSite-Run";
    bool _run;

    /// <summary>Connects to a place that hands out content: a distribution point, or the site server itself.</summary>
    public static SiteClient ForContent(ContentLocation at, X509Certificate2 ca, X509Certificate2? identity, SignedPolicy ticket, string? address = null)
    {
        var name = at.DpId is { } id ? Trust.DpHost(id) : at.Host;
        var c = new SiteClient(address ?? at.Host, at.Port, (cert, _) => cert.MatchesHostname(name) && Trust.IssuedBy(cert, ca, Trust.ServerAuth), identity) { _content = "../content/" };
        c._http.DefaultRequestHeaders.Add(TicketGate.Header, Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(ticket, ProtocolJson.Default.SignedPolicy)));
        return c;
    }

    /// <summary>Connects and checks the certificate, without asking for anything.</summary>
    public static async Task Probe(ContentLocation at, X509Certificate2 ca, CancellationToken ct)
    {
        using var s = new TcpClient();
        await s.ConnectAsync(at.Host, at.Port, ct);
        await using var tls = new SslStream(s.GetStream());
        await tls.AuthenticateAsClientAsync(new() { TargetHost = TlsName, RemoteCertificateValidationCallback = (_, cert, _, _) => cert is X509Certificate2 c && c.MatchesHostname(at.DpId is { } id ? Trust.DpHost(id) : at.Host) && Trust.IssuedBy(c, ca, Trust.ServerAuth) }, ct);
    }

    string _content = "../dp/content/";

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

    public Task<EnrollResponse> EnrollDp(DpEnrollRequest r, CancellationToken ct = default) => Send("../dp/enroll", r, ProtocolJson.Default.DpEnrollRequest, ProtocolJson.Default.EnrollResponse, ct);
    public Task<RenewResponse> RenewDp(RenewRequest r, CancellationToken ct = default) => Send("../dp/renew", r, ProtocolJson.Default.RenewRequest, ProtocolJson.Default.RenewResponse, ct);
    public Task<SignedPolicy> CheckInDp(DpCheckIn r, CancellationToken ct = default) => Send("../dp/check-in", r, ProtocolJson.Default.DpCheckIn, ProtocolJson.Default.SignedPolicy, ct);
    public Task<Stream> OpenManifest(string manifest, CancellationToken ct) => Open(manifest, ct);
    public Task<Stream> OpenChunk(string manifest, string chunk, CancellationToken ct) => Open(manifest + "/" + chunk, ct);

    async Task<Stream> Open(string path, CancellationToken ct)
    {
        var a = await _http.GetAsync(_content + path, HttpCompletionOption.ResponseHeadersRead, ct);
        try { await Check(a, ct); return await a.Content.ReadAsStreamAsync(ct); } catch { a.Dispose(); throw; }
    }

    public async Task SendInventory(InventoryReport r, CancellationToken ct = default)
    {
        using var a = await _http.PostAsJsonAsync("inventory", r, ProtocolJson.Default.InventoryReport, ct);
        await Check(a, ct);
    }

    /// <summary>Asks where to download one content version, and for permission to do so.</summary>
    public Task<ContentAccess> Locate(string manifest, CancellationToken ct = default) => Send(_run ? "osd/locate" : "locate", new(manifest), ProtocolJson.Default.ContentRequest, ProtocolJson.Default.ContentAccess, ct);
    public async Task Report(SoftwareReport r, CancellationToken ct = default)
    {
        if (_run) return; // the task sequence reports for itself
        using var a = await _http.PostAsJsonAsync("software", r, ProtocolJson.Default.SoftwareReport, ct);
        await Check(a, ct);
    }

    public async Task ReportUpdates(UpdateReport r, CancellationToken ct = default)
    {
        using var a = await _http.PostAsJsonAsync("updates", r, ProtocolJson.Default.UpdateReport, ct);
        await Check(a, ct);
    }

    public Task<OsdOffers> Offers(OsdAsk r, CancellationToken ct = default) => Send("osd/offers", r, ProtocolJson.Default.OsdAsk, ProtocolJson.Default.OsdOffers, ct);
    public Task<OsdStart> StartRun(OsdAsk r, CancellationToken ct = default) => Send("osd/start", r, ProtocolJson.Default.OsdAsk, ProtocolJson.Default.OsdStart, ct);
    public async Task<string> Secret(string step, string setting, CancellationToken ct = default) => (await Send("osd/secret", new(step, setting), ProtocolJson.Default.OsdSecretRequest, ProtocolJson.Default.OsdSecret, ct)).Value;
    /// <summary>For an enrolled computer that starts a task sequence from Windows.</summary>
    public Task<OsdBegin> BeginRun(OsdAsk r, CancellationToken ct = default) => Send("osd-begin", r, ProtocolJson.Default.OsdAsk, ProtocolJson.Default.OsdBegin, ct);
    /// <summary>Sends a part of a captured image. Returns how much the site has, which may differ from what this computer thinks. An empty part only asks.</summary>
    public async Task<long> Upload(long offset, ReadOnlyMemory<byte> part, CancellationToken ct = default)
    {
        using var body = new ReadOnlyMemoryContent(part);
        using var a = await _http.PostAsync("osd/upload?offset=" + offset, body, ct);
        await Check(a, ct);
        return (await a.Content.ReadFromJsonAsync(ProtocolJson.Default.OsdUpload, ct))!.Offset;
    }
    public async Task Captured(OsdCaptured r, CancellationToken ct = default)
    {
        _http.Timeout = TimeSpan.FromMinutes(30); // the site reads the whole file once more. Only possible on a client that has not been used yet.
        using var a = await _http.PostAsJsonAsync("osd/captured", r, ProtocolJson.Default.OsdCaptured, ct);
        await Check(a, ct);
    }
    public Task<OsdDrivers> Drivers(OsdDevices r, CancellationToken ct = default) => Send("osd/drivers", r, ProtocolJson.Default.OsdDevices, ProtocolJson.Default.OsdDrivers, ct);
    /// <summary>A one-time token with which this computer enrols as the device that the run belongs to.</summary>
    public async Task<string> EnrollToken(CancellationToken ct = default) => (await Send("osd/enroll-token", new("", ""), ProtocolJson.Default.OsdSecretRequest, ProtocolJson.Default.OsdSecret, ct)).Value;
    public async Task SaveRecoveryKey(RecoveryKey r, CancellationToken ct = default)
    {
        using var a = await _http.PostAsJsonAsync("osd/recovery-key", r, ProtocolJson.Default.RecoveryKey, ct);
        await Check(a, ct);
    }
    public async Task Progress(OsdProgress r, CancellationToken ct = default)
    {
        using var a = await _http.PostAsJsonAsync("osd/progress", r, ProtocolJson.Default.OsdProgress, ct);
        await Check(a, ct);
    }
    public Task<PxeAnswer> AskPxe(PxeQuestion q, CancellationToken ct = default) => Send("../dp/pxe", q, ProtocolJson.Default.PxeQuestion, ProtocolJson.Default.PxeAnswer, ct);

    /// <summary>One of the programs that the site hands out. The caller checks the hash.</summary>
    public async Task<byte[]> Download(string name, CancellationToken ct = default)
    {
        using var a = await _http.GetAsync("../download/" + name, ct);
        await Check(a, ct);
        return await a.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task DownloadTo(string name, Stream to, CancellationToken ct = default)
    {
        using var a = await _http.GetAsync("../download/" + name, HttpCompletionOption.ResponseHeadersRead, ct);
        await Check(a, ct);
        await a.Content.CopyToAsync(to, ct);
    }

    /// <summary>The site's clock, read without any check. Certificates cannot be checked while the computer's own clock is wrong.</summary>
    public static async Task<DateTimeOffset?> Clock(string server, int port, CancellationToken ct)
    {
        using var c = new SiteClient(server, port, (_, _) => true, null);
        using var a = await c._http.GetAsync("authority", ct);
        return a.Headers.Date;
    }

    /// <summary>Waits up to a minute. True means the site has something for this device now.</summary>
    public Task<bool> Wait(CancellationToken ct = default) => Wait("wait", ct);
    public Task<bool> WaitDp(CancellationToken ct = default) => Wait("../dp/wait", ct);
    async Task<bool> Wait(string path, CancellationToken ct)
    {
        using var a = await _http.GetAsync(path, ct);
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
