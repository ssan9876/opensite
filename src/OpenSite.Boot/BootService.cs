using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using OpenSite.Protocol;

namespace OpenSite.Boot;

/// <summary>What the boot service needs from the server it runs in.</summary>
public interface IBootSite
{
    /// <summary>Null means that this computer should start from its own disk.</summary>
    Task<PxeAnswer?> Ask(PxeQuestion q, CancellationToken ct);
    byte[]? ReadFile(string name);
    ChunkStore Store { get; }
    /// <summary>Addresses at which the site server can be reached if its name is not in DNS.</summary>
    Task<string[]> SiteAddresses(IPAddress local, CancellationToken ct);
}

/// <summary>Only tests use other ports, because firmware always uses these.</summary>
public sealed record BootPorts(int Dhcp = 67, int Pxe = 4011, int Tftp = 69, int Http = 8646, bool Loopback = false);

/// <summary>
/// Starts computers from the network: a proxy DHCP answer names the signed iPXE loader, TFTP hands it out, and iPXE loads the unchanged
/// Windows PE image plus our agent over HTTP. This part cannot be encrypted. The agent then checks the site's certificate and signature.
/// </summary>
public sealed partial class BootService(IBootSite site, ILogger log, BootPorts? ports = null)
{
    public const string Agent = "opensite-agent-x64.exe", Shim = "ipxe-shim.efi", Loader = "ipxe.efi", Wimboot = "wimboot";
    public static readonly string[] FileNames = [Agent, Shim, Loader, Wimboot];
    const string Shell = "[LaunchApps]\r\nwpeinit.exe\r\n%SYSTEMROOT%\\System32\\opensite-agent.exe, osd\r\n";
    public static byte[] ShellFile => Encoding.ASCII.GetBytes(Shell);
    readonly BootPorts _ports = ports ?? new();
    readonly SemaphoreSlim _changed = new(0);
    readonly ConcurrentDictionary<string, (DateTime At, Task<PxeAnswer?> Answer)> _asked = new();
    readonly SemaphoreSlim _transfers = new(100);
    volatile PxeSettings? _settings;
    volatile string? _status;

    /// <summary>Null while switched off; otherwise a sentence for the administrator.</summary>
    public string? Status => _status;

    public void Apply(PxeSettings? settings)
    {
        var same = settings is null == _settings is null;
        _settings = settings;
        if (!same) _changed.Release();
    }

    sealed record Card(IPAddress Address, int Index);
    List<Card> Cards()
    {
        var list = new List<Card>();
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            try
            {
                if (n.OperationalStatus != OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback || n.NetworkInterfaceType == NetworkInterfaceType.Loopback != _ports.Loopback) continue;
                var p = n.GetIPProperties();
                if (p.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork) is { } a) list.Add(new(a.Address, p.GetIPv4Properties().Index));
            }
            catch (NetworkInformationException) { }
        return list;
    }

    public async Task Run(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (_settings is null) { _status = null; await _changed.WaitAsync(stop); continue; }
                await Serve(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) when (e is SocketException or IOException or AggregateException)
            {
                var text = e.GetBaseException() is SocketException { SocketErrorCode: SocketError.AccessDenied } ? "The service may not use the network boot ports. Install it again to update its rights."
                    : e.GetBaseException() is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } || e is IOException ? "Another program on this server already uses a network boot port, for example a DHCP or TFTP service: " + e.GetBaseException().Message : e.GetBaseException().Message;
                if (_status != text) log.LogWarning("Network boot is not working: {Message}", text);
                _status = text;
                try { await _changed.WaitAsync(TimeSpan.FromSeconds(30), stop); } catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Returns when it was switched off or the network cards changed.</summary>
    async Task Serve(CancellationToken stop)
    {
        var cards = Cards();
        if (cards.Count == 0) { _status = "This server has no network connection."; await _changed.WaitAsync(TimeSpan.FromSeconds(10), stop); return; }
        using var end = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var sockets = new List<Socket>();
        var work = new List<Task>();
        Socket Open(IPAddress address, int port)
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
            sockets.Add(s);
            if (OperatingSystem.IsWindows()) s.IOControl(unchecked((int)0x9800000C), [0], null); // an unreachable client must not break the next receive
            else s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            s.Bind(new IPEndPoint(address, port));
            return s;
        }
        await using var http = Http();
        try
        {
            var reply = new Dictionary<int, (Card Card, Socket Socket)>();
            foreach (var card in cards)
            {
                var dhcp = Open(card.Address, _ports.Dhcp);
                reply[card.Index] = (card, dhcp);
                work.Add(Listen(dhcp, (b, from) => Dhcp(b, from, card, dhcp, false, end.Token), end.Token));
                var pxe = Open(card.Address, _ports.Pxe);
                work.Add(Listen(pxe, (b, from) => Dhcp(b, from, card, pxe, true, end.Token), end.Token));
                work.Add(Listen(Open(card.Address, _ports.Tftp), (b, from) => Files(b, from, card, end.Token), end.Token));
            }
            if (!OperatingSystem.IsWindows())
            {
                // On Linux a socket bound to one address does not see broadcasts, so one more socket listens for those and tells which card they came from
                var any = Open(IPAddress.Any, _ports.Dhcp);
                any.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
                work.Add(ListenAny(any, reply, end.Token));
            }
            await http.StartAsync(stop);
            _status = "Ready on " + string.Join(", ", cards.Select(c => c.Address));
            log.LogInformation("Network boot: {Status}", _status);
            while (_settings is not null && Cards().SequenceEqual(cards)) await _changed.WaitAsync(TimeSpan.FromSeconds(20), stop);
            log.LogInformation("Network boot: {Status}", _settings is null ? "switched off" : "the network cards changed");
        }
        finally
        {
            end.Cancel();
            foreach (var s in sockets) s.Dispose();
            await Task.WhenAll(work);
            using var limit = new CancellationTokenSource(3000);
            try { await http.StopAsync(limit.Token); } catch (OperationCanceledException) { }
        }
    }

    async Task Listen(Socket s, Func<byte[], IPEndPoint, Task> handle, CancellationToken stop)
    {
        var b = new byte[2048];
        while (!stop.IsCancellationRequested)
            try
            {
                var r = await s.ReceiveFromAsync(b, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop);
                Start(handle(b[..r.ReceivedBytes], (IPEndPoint)r.RemoteEndPoint));
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException e) { if (stop.IsCancellationRequested) return; log.LogDebug("Receiving failed: {Message}", e.Message); await Pause(stop); }
    }

    async Task ListenAny(Socket s, Dictionary<int, (Card Card, Socket Socket)> reply, CancellationToken stop)
    {
        var b = new byte[2048];
        while (!stop.IsCancellationRequested)
            try
            {
                var r = await s.ReceiveMessageFromAsync(b, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop);
                if (reply.TryGetValue(r.PacketInformation.Interface, out var x)) Start(Dhcp(b[..r.ReceivedBytes], (IPEndPoint)r.RemoteEndPoint, x.Card, x.Socket, false, stop));
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException e) { if (stop.IsCancellationRequested) return; log.LogDebug("Receiving failed: {Message}", e.Message); await Pause(stop); }
    }
    static async Task Pause(CancellationToken stop) { try { await Task.Delay(200, stop); } catch (OperationCanceledException) { } }

    async void Start(Task t) { try { await t; } catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { } catch (Exception e) { log.LogWarning("A network boot request failed: {Message}", e.GetBaseException().Message); } }

    /// <summary>Firmware asks several times within seconds; the site is asked once.</summary>
    async Task<PxeAnswer?> Ask(string mac, string[] ids, CancellationToken stop)
    {
        if (_asked.Count > 5000) _asked.Clear();
        var key = mac + "|" + string.Join("|", ids);
        if (!_asked.TryGetValue(key, out var x) || DateTime.UtcNow - x.At > TimeSpan.FromSeconds(5) || x.Answer.IsFaulted) _asked[key] = x = (DateTime.UtcNow, site.Ask(new(mac, ids), CancellationToken.None));
        var a = await x.Answer.WaitAsync(TimeSpan.FromSeconds(20), stop);
        return a is not null && _settings?.Images.Any(i => i.Id == a.Image) == true ? a : null;
    }

    async Task Dhcp(byte[] data, IPEndPoint from, Card card, Socket socket, bool second, CancellationToken stop)
    {
        if (DhcpRequest.Parse(data) is not { } q || (second ? q.Type is not (DhcpRequest.Request or DhcpRequest.Inform) : q.Type != DhcpRequest.Discover)) return;
        if (_settings is not { } s || await Ask(q.Mac, q.Ids, stop) is not { } answer) return;
        if (s.DelaySeconds > 0 && !second) await Task.Delay(TimeSpan.FromSeconds(s.DelaySeconds), stop);
        if (!second) log.LogInformation("Network boot: {Mac} is offered {Name}", q.Mac, answer.Name);
        var to = second ? from : !q.Relay.Equals(IPAddress.Any) ? new(q.Relay, _ports.Dhcp) : _ports.Loopback ? from : new IPEndPoint(IPAddress.Broadcast, 68);
        await socket.SendToAsync(q.Answer(second ? DhcpRequest.Ack : DhcpRequest.Offer, card.Address, Shim), SocketFlags.None, to, stop);
    }

    async Task Files(byte[] data, IPEndPoint from, Card card, CancellationToken stop)
    {
        if (Tftp.Parse(data) is not { } q || !await _transfers.WaitAsync(0, stop)) return;
        try
        {
            var file = q.File switch { Shim or Loader => site.ReadFile(q.File), "autoexec.ipxe" => Encoding.ASCII.GetBytes(Script(card.Address)), _ => null };
            await Tftp.Send(card.Address, from, file, q.Options, stop);
        }
        finally { _transfers.Release(); }
    }

    string Script(IPAddress own) => $$"""
        #!ipxe
        dhcp || goto failed
        chain --replace http://{{own}}:{{_ports.Http}}/boot/script?mac=${netX/mac:hexhyp}&id=${uuid} || goto failed
        :failed
        echo The OpenSite boot server did not answer. Starting from the disk.
        sleep 5
        exit 1

        """.ReplaceLineEndings("\n");

    [GeneratedRegex(@"[^A-Za-z0-9 .,_()\-]")] private static partial Regex Unsafe();

    // wimboot names the files after the last part of their address, whatever else iPXE is told
    string Menu(PxeAnswer a, BootImage image, string own)
    {
        var url = $"http://{own}:{_ports.Http}/boot";
        var name = Unsafe().Replace(a.Name, "_");
        return $"""
            #!ipxe
            echo
            echo OpenSite: {name}
            {(a.Required ? "" : "prompt --timeout 10000 Press any key within 10 seconds to install an operating system. || exit 1")}
            kernel {url}/wimboot index={image.Index} || goto failed
            initrd {url}/opensite-agent.exe || goto failed
            initrd {url}/winpeshl.ini || goto failed
            initrd {url}/opensite.json || goto failed
            {(image.Drivers is { Length: > 0 } ? $"initrd {url}/image/{a.Image}/{DriverZip.Name} || goto failed" : "")}
            initrd {url}/image/{a.Image}/boot.wim || goto failed
            boot
            :failed
            echo Windows PE could not be loaded. Starting from the disk.
            sleep 10
            exit 1

            """.ReplaceLineEndings("\n");
    }

    WebApplication Http()
    {
        var b = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k => { k.AddServerHeader = false; k.Limits.MaxRequestBodySize = 0; k.Listen(_ports.Loopback ? IPAddress.Loopback : IPAddress.Any, _ports.Http); });
        var app = b.Build();
        app.Run(async c =>
        {
            var own = c.Connection.LocalIpAddress!.MapToIPv4();
            var path = c.Request.Path.Value!;
            if (!HttpMethods.IsGet(c.Request.Method) && !HttpMethods.IsHead(c.Request.Method) || _settings is not { } s) { c.Response.StatusCode = 404; return; }
            async Task Send(byte[]? data)
            {
                if (data is null) { c.Response.StatusCode = 404; return; }
                c.Response.ContentLength = data.Length;
                if (HttpMethods.IsGet(c.Request.Method)) await c.Response.Body.WriteAsync(data, c.RequestAborted);
            }
            switch (path)
            {
                case "/boot/script":
                    var mac = c.Request.Query["mac"].ToString().Replace('-', ':').ToUpperInvariant();
                    var ids = Guid.TryParse(c.Request.Query["id"], out var id) ? new[] { id.ToString().ToUpperInvariant(), new Guid(id.ToByteArray(), true).ToString().ToUpperInvariant() } : [];
                    if (mac.Length != 17 || await Ask(mac, ids, c.RequestAborted) is not { } a || s.Images.FirstOrDefault(i => i.Id == a.Image) is not { } image) { await Send("#!ipxe\necho Nothing to install. Starting from the disk.\nsleep 3\nexit 1\n"u8.ToArray()); return; }
                    log.LogInformation("Network boot: {Mac} at {Address} loads Windows PE for {Name}", mac, c.Connection.RemoteIpAddress?.MapToIPv4(), a.Name);
                    await Send(Encoding.ASCII.GetBytes(Menu(a, image, own.ToString())));
                    return;
                case "/boot/wimboot": await Send(site.ReadFile(Wimboot)); return;
                case "/boot/opensite-agent.exe": await Send(site.ReadFile(Agent)); return;
                case "/boot/winpeshl.ini": await Send(ShellFile); return;
                case "/boot/opensite.json": await Send(JsonSerializer.SerializeToUtf8Bytes(s.Config with { Addresses = [.. s.Config.Addresses, .. await site.SiteAddresses(own, c.RequestAborted)] }, ProtocolJson.Default.BootConfig)); return;
                default:
                    if (path.Split('/') is ["", "boot", "image", var withDrivers, DriverZip.Name] && int.TryParse(withDrivers, out var k) && s.Images.FirstOrDefault(i => i.Id == k)?.Drivers is { Length: > 0 } drivers)
                    {
                        // Most computers can start without extra drivers, so a problem with them must not stop everything
                        try { await Send(DriverZip.Build(site.Store, drivers)); } catch (InvalidDataException e) { log.LogWarning("Network boot: Windows PE starts without its extra drivers. {Message}", e.Message); await Send([0x50, 0x4B, 5, 6, .. new byte[18]]); }
                        return;
                    }
                    if (path.Split('/') is ["", "boot", "image", var number, "boot.wim"] && int.TryParse(number, out var n) && s.Images.FirstOrDefault(i => i.Id == n) is { } wanted && site.Store.ReadManifest(wanted.Manifest)?.Files is [var file])
                    {
                        c.Response.ContentLength = file.Size;
                        if (HttpMethods.IsHead(c.Request.Method)) return;
                        foreach (var part in file.Chunks) await c.Response.SendFileAsync(site.Store.PathOf(part.Hash), c.RequestAborted);
                        return;
                    }
                    c.Response.StatusCode = 404;
                    return;
            }
        });
        return app;
    }
}
