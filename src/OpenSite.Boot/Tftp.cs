using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OpenSite.Boot;

/// <summary>Hands out three small files, read-only, by name. Everything large goes over HTTP.</summary>
static class Tftp
{
    public static (string File, Dictionary<string, string> Options)? Parse(ReadOnlySpan<byte> b)
    {
        if (b.Length < 6 || BinaryPrimitives.ReadUInt16BigEndian(b) != 1) return null;
        var t = Encoding.ASCII.GetString(b[2..]).Split('\0');
        if (t.Length < 3 || !t[1].Equals("octet", StringComparison.OrdinalIgnoreCase)) return null;
        var o = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 2; i + 1 < t.Length && t[i].Length > 0; i += 2) o[t[i]] = t[i + 1];
        return (t[0][(t[0].LastIndexOfAny(['/', '\\']) + 1)..], o);
    }

    static byte[] Error(ushort code, string text) => [0, 5, (byte)(code >> 8), (byte)code, .. Encoding.ASCII.GetBytes(text), 0];

    public static async Task Send(IPAddress local, IPEndPoint client, byte[]? data, Dictionary<string, string> options, CancellationToken stop)
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Bind(new IPEndPoint(local, 0));
        await s.ConnectAsync(client, stop); // takes packets from this client only
        if (data is null) { await s.SendAsync(Error(1, "File not found"), stop); return; }
        var size = options.TryGetValue("blksize", out var t) && int.TryParse(t, out var wanted) && wanted >= 8 ? Math.Min(wanted, 1428) : 512;
        var agreed = new StringBuilder();
        if (options.ContainsKey("blksize")) agreed.Append("blksize\0").Append(size).Append('\0');
        if (options.ContainsKey("tsize")) agreed.Append("tsize\0").Append(data.Length).Append('\0');
        if (agreed.Length > 0 && !await Exchange([0, 6, .. Encoding.ASCII.GetBytes(agreed.ToString())], 0)) return;
        for (var (at, block) = (0, 1); ; at += size, block++)
        {
            var n = Math.Min(size, data.Length - at);
            var packet = new byte[4 + n];
            packet[1] = 3;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)block);
            data.AsSpan(at, n).CopyTo(packet.AsSpan(4));
            if (!await Exchange(packet, (ushort)block) || n < size) return;
        }

        async Task<bool> Exchange(byte[] packet, ushort block)
        {
            var b = new byte[600];
            for (var attempt = 0; attempt < 6; attempt++)
            {
                await s.SendAsync(packet, stop);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                limit.CancelAfter(1000 << Math.Min(attempt, 2));
                try
                {
                    while (true)
                    {
                        var n = await s.ReceiveAsync(b, limit.Token);
                        if (n >= 4 && b[1] == 4 && BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(2)) == block) return true;
                        if (n >= 2 && b[1] == 5) return false; // clients often ask for the size first and then stop
                    }
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
                catch (SocketException) { return false; }
            }
            return false;
        }
    }
}
