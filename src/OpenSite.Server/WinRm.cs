using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace OpenSite.Server;

public sealed class RemoteException(string message) : Exception(message);

/// <summary>
/// Runs commands on Windows over WinRM (WS-Management, port 5985) from any operating system. Signs in with NTLM; every message
/// after that is encrypted with the session key, which is what Windows requires on this port by default.
/// </summary>
public sealed class WinRmShell : IRemoteShell
{
    static readonly XNamespace S = "http://www.w3.org/2003/05/soap-envelope", A = "http://schemas.xmlsoap.org/ws/2004/08/addressing", W = "http://schemas.dmtf.org/wbem/wsman/1/wsman.xsd",
        P = "http://schemas.microsoft.com/wbem/wsman/1/wsman.xsd", R = "http://schemas.microsoft.com/wbem/wsman/1/windows/shell";
    const string Cmd = "http://schemas.microsoft.com/wbem/wsman/1/windows/shell/cmd", Boundary = "Encrypted Boundary", Protocol = "application/HTTP-SPNEGO-session-encrypted";
    static readonly string TimedOut = "2150858793";
    readonly HttpClient _http;
    readonly NegotiateAuthentication _auth;
    readonly string _url;
    readonly string _session = "uuid:" + Guid.NewGuid();

    WinRmShell(string host, int port, NetworkCredential login)
    {
        // The sign-in belongs to one TCP connection, so there must only ever be one
        _http = new(new SocketsHttpHandler { MaxConnectionsPerServer = 1, UseProxy = false, UseCookies = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = Timeout.InfiniteTimeSpan, PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(90) };
        _url = $"http://{host}:{port}/wsman";
        _auth = new(new NegotiateAuthenticationClientOptions { Package = "NTLM", Credential = login, TargetName = "HTTP/" + host, RequiredProtectionLevel = ProtectionLevel.EncryptAndSign });
    }

    public static async Task<WinRmShell> Connect(string host, int port, string user, string password, CancellationToken ct)
    {
        var slash = user.IndexOf('\\');
        var domain = slash > 0 ? user[..slash] : "";
        var shell = new WinRmShell(host, port, new(slash > 0 ? user[(slash + 1)..] : user, password, domain == "." ? "" : domain));
        try { await shell.SignIn(ct); return shell; }
        catch (HttpRequestException e) { shell.Dispose(); throw new RemoteException($"Cannot connect to Windows Remote Management on {host}:{port}. {e.GetBaseException().Message.TrimEnd('.')}. It is on by default on Windows Server; elsewhere run Enable-PSRemoting as administrator."); }
        catch { shell.Dispose(); throw; }
    }

    async Task SignIn(CancellationToken ct)
    {
        byte[]? challenge = null;
        for (var round = 0; round < 4; round++)
        {
            var token = _auth.GetOutgoingBlob(challenge, out var status);
            if (token is null || status is not (NegotiateAuthenticationStatusCode.ContinueNeeded or NegotiateAuthenticationStatusCode.Completed)) throw new RemoteException($"The sign-in failed ({status}).");
            using var m = new HttpRequestMessage(HttpMethod.Post, _url) { Content = new ByteArrayContent([]) };
            m.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/soap+xml;charset=UTF-8");
            m.Headers.TryAddWithoutValidation("Authorization", "Negotiate " + Convert.ToBase64String(token));
            using var a = await _http.SendAsync(m, ct);
            await a.Content.ReadAsByteArrayAsync(ct); // must be read to the end to keep the connection
            if (a.IsSuccessStatusCode && _auth.IsAuthenticated)
            {
                if (!_auth.IsEncrypted) throw new RemoteException("The computer does not allow an encrypted session.");
                return;
            }
            if (a.StatusCode != HttpStatusCode.Unauthorized) throw new RemoteException($"Windows Remote Management answered with error {(int)a.StatusCode}.");
            var offered = a.Headers.WwwAuthenticate.FirstOrDefault(h => h.Scheme.Equals("Negotiate", StringComparison.OrdinalIgnoreCase));
            if (offered?.Parameter is not { Length: > 0 } next || _auth.IsAuthenticated) throw new RemoteException("The user name or password was not accepted, or this account may not sign in remotely.");
            challenge = Convert.FromBase64String(next);
        }
        throw new RemoteException("The sign-in did not finish.");
    }

    async Task<XElement> Send(string action, XElement? body, string? shell, CancellationToken ct, params (string Name, string Value)[] options)
    {
        XElement Must(XName n, object v) => new(n, new XAttribute(S + "mustUnderstand", "true"), v);
        var header = new XElement(S + "Header", new XElement(A + "To", _url), new XElement(A + "ReplyTo", Must(A + "Address", "http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous")),
            Must(W + "MaxEnvelopeSize", "153600"), new XElement(A + "MessageID", "uuid:" + Guid.NewGuid()), new XElement(P + "SessionId", new XAttribute(S + "mustUnderstand", "false"), _session),
            new XElement(W + "Locale", new XAttribute(S + "mustUnderstand", "false"), new XAttribute(XNamespace.Xml + "lang", "en-US")), new XElement(P + "DataLocale", new XAttribute(S + "mustUnderstand", "false"), new XAttribute(XNamespace.Xml + "lang", "en-US")),
            new XElement(W + "OperationTimeout", "PT20S"), Must(W + "ResourceURI", Cmd), Must(A + "Action", action));
        if (shell is not null) header.Add(new XElement(W + "SelectorSet", new XElement(W + "Selector", new XAttribute("Name", "ShellId"), shell)));
        if (options.Length > 0) header.Add(new XElement(W + "OptionSet", options.Select(o => new XElement(W + "Option", new XAttribute("Name", o.Name), o.Value))));
        var envelope = new XElement(S + "Envelope", new XAttribute(XNamespace.Xmlns + "s", S), new XAttribute(XNamespace.Xmlns + "a", A), new XAttribute(XNamespace.Xmlns + "w", W), new XAttribute(XNamespace.Xmlns + "p", P), new XAttribute(XNamespace.Xmlns + "rsp", R),
            header, new XElement(S + "Body", body));
        var plain = Encoding.UTF8.GetBytes(envelope.ToString(SaveOptions.DisableFormatting));

        var sealedText = new ArrayBufferWriter<byte>();
        if (_auth.Wrap(plain, sealedText, true, out var encrypted) != NegotiateAuthenticationStatusCode.Completed || !encrypted) throw new RemoteException("A message could not be encrypted.");
        var length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, sealedText.WrittenCount - plain.Length); // the signature comes first
        using var m = new HttpRequestMessage(HttpMethod.Post, _url)
        {
            Content = new ByteArrayContent([.. Encoding.ASCII.GetBytes($"--{Boundary}\r\n\tContent-Type: {Protocol}\r\n\tOriginalContent: type=application/soap+xml;charset=UTF-8;Length={plain.Length}\r\n--{Boundary}\r\n\tContent-Type: application/octet-stream\r\n"),
                .. length, .. sealedText.WrittenSpan, .. Encoding.ASCII.GetBytes($"--{Boundary}--\r\n")])
        };
        m.Content.Headers.TryAddWithoutValidation("Content-Type", $"multipart/encrypted;protocol=\"{Protocol}\";boundary=\"{Boundary}\"");
        using var a = await _http.SendAsync(m, ct);
        var data = await a.Content.ReadAsByteArrayAsync(ct);
        if (a.StatusCode == HttpStatusCode.Unauthorized) throw new RemoteException("The computer ended the session.");
        if (a.Content.Headers.TryGetValues("Content-Type", out var type) is false || !type.First().StartsWith("multipart/encrypted", StringComparison.OrdinalIgnoreCase)) throw new RemoteException($"The computer sent an answer that is not encrypted (code {(int)a.StatusCode}).");
        var answer = Parse(Open(data));
        if (answer.Element(S + "Body")?.Element(S + "Fault") is { } fault)
        {
            var code = fault.Descendants().Select(d => (string?)d.Attribute("Code")).FirstOrDefault(c => c is not null);
            throw new WinRmFault(code ?? "", string.Join(" ", (fault.Descendants().FirstOrDefault(d => d.Name.LocalName == "Message") ?? fault.Descendants(S + "Text").FirstOrDefault())?.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? []));
        }
        return answer.Element(S + "Body") ?? throw new RemoteException("The computer sent an empty answer.");
    }

    byte[] Open(byte[] data)
    {
        var start = data.AsSpan().IndexOf("application/octet-stream\r\n"u8);
        var end = data.AsSpan().LastIndexOf("--Encrypted Boundary--"u8);
        if (start < 0 || end < 0 || (start += "application/octet-stream\r\n"u8.Length + 4) > end) throw new RemoteException("The computer sent an answer that cannot be read.");
        var plain = new ArrayBufferWriter<byte>();
        if (_auth.Unwrap(data.AsSpan(start, end - start), plain, out _) != NegotiateAuthenticationStatusCode.Completed) throw new RemoteException("An answer could not be decrypted, or was altered.");
        return plain.WrittenSpan.ToArray();
    }

    static XElement Parse(byte[] xml)
    {
        using var r = XmlReader.Create(new MemoryStream(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        try { return XElement.Load(r); } catch (XmlException) { throw new RemoteException("The computer sent an answer that cannot be read."); }
    }

    /// <summary>Runs a PowerShell script and returns its exit code and output.</summary>
    public async Task<(int Code, string Output)> Run(string script, CancellationToken ct)
    {
        const string Transfer = "http://schemas.xmlsoap.org/ws/2004/09/transfer/";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("$ProgressPreference='SilentlyContinue';$ErrorActionPreference='Stop';try{[Console]::OutputEncoding=[Text.Encoding]::UTF8}catch{};try{" + script + "}catch{[Console]::Out.WriteLine($_.Exception.Message);exit 1}"));
        var created = await Send(Transfer + "Create", new(R + "Shell", new XElement(R + "InputStreams", "stdin"), new XElement(R + "OutputStreams", "stdout stderr")), null, ct, ("WINRS_NOPROFILE", "TRUE"), ("WINRS_CODEPAGE", "65001"));
        var shell = (created.Descendants(R + "ShellId").FirstOrDefault() ?? created.Descendants(W + "Selector").FirstOrDefault())?.Value ?? throw new RemoteException("The computer did not open a session.");
        try
        {
            var command = (await Send($"{R}/Command", new(R + "CommandLine", new XElement(R + "Command", "powershell.exe"), new XElement(R + "Arguments", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -OutputFormat Text -EncodedCommand " + encoded)), shell, ct, ("WINRS_CONSOLEMODE_STDIN", "TRUE"), ("WINRS_SKIP_CMD_SHELL", "FALSE")))
                .Descendants(R + "CommandId").FirstOrDefault()?.Value ?? throw new RemoteException("The computer did not start the command.");
            using var output = new MemoryStream();
            while (true)
            {
                XElement part;
                try { part = await Send($"{R}/Receive", new(R + "Receive", new XElement(R + "DesiredStream", new XAttribute("CommandId", command), "stdout stderr")), shell, ct); }
                catch (WinRmFault e) when (e.Code == TimedOut) { continue; } // nothing new yet
                foreach (var s in part.Descendants(R + "Stream")) if (output.Length < 1 << 20) output.Write(Convert.FromBase64String(s.Value));
                if (part.Descendants(R + "CommandState").FirstOrDefault() is { } state && ((string?)state.Attribute("State"))?.EndsWith("/Done") == true)
                    return (int.TryParse(state.Element(R + "ExitCode")?.Value, out var code) ? code : -1, Encoding.UTF8.GetString(output.ToArray()).Replace("#< CLIXML", "").Trim());
            }
        }
        catch (WinRmFault e) { throw new RemoteException(e.Message); }
        finally
        {
            using var brief = new CancellationTokenSource(10000);
            try { await Send(Transfer + "Delete", null, shell, brief.Token); } catch (Exception e) when (e is RemoteException or WinRmFault or HttpRequestException or OperationCanceledException) { }
        }
    }

    sealed class WinRmFault(string code, string message) : Exception(message.Length > 0 ? message : $"Windows Remote Management reported error {code}.") { public string Code => code; }

    public void Dispose() { _http.Dispose(); _auth.Dispose(); }
}
