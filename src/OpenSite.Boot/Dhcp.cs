using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace OpenSite.Boot;

/// <summary>
/// The part of DHCP that a "proxy" needs. The network's own DHCP server gives out addresses; this one only adds where to boot from,
/// so nothing has to be changed in the DHCP server.
/// </summary>
sealed class DhcpRequest
{
    const uint Cookie = 0x63825363;
    public const byte Discover = 1, Offer = 2, Request = 3, Ack = 5, Inform = 8;
    byte[] _head = [];
    readonly Dictionary<byte, byte[]> _options = [];
    public byte Type { get; private set; }
    public IPAddress Relay { get; private set; } = IPAddress.Any;
    public string Mac { get; private set; } = "";
    /// <summary>Both ways of reading the ID, because firmware does not agree on the byte order.</summary>
    public string[] Ids { get; private set; } = [];

    /// <summary>Null unless this is a 64-bit UEFI computer that wants to start from the network.</summary>
    public static DhcpRequest? Parse(ReadOnlySpan<byte> b)
    {
        if (b.Length < 241 || b[0] != 1 || b[1] != 1 || b[2] != 6 || BinaryPrimitives.ReadUInt32BigEndian(b[236..]) != Cookie) return null;
        var r = new DhcpRequest { _head = b[..44].ToArray(), Relay = new(b.Slice(24, 4)), Mac = string.Join(":", b.Slice(28, 6).ToArray().Select(x => x.ToString("X2"))) };
        for (var i = 240; i < b.Length && b[i] != 255;)
        {
            if (b[i] == 0) { i++; continue; }
            if (i + 1 >= b.Length || i + 2 + b[i + 1] > b.Length) return null;
            r._options[b[i]] = b.Slice(i + 2, b[i + 1]).ToArray();
            i += 2 + b[i + 1];
        }
        if (r._options.GetValueOrDefault((byte)53) is not [var type]) return null;
        r.Type = type;
        if (!Text(r, 60).StartsWith("PXEClient") || Text(r, 77).Contains("iPXE")) return null; // iPXE has already been told what to do
        if (r._options.GetValueOrDefault((byte)93) is not { Length: >= 2 } arch || BinaryPrimitives.ReadUInt16BigEndian(arch) is not (7 or 9)) return null;
        if (r._options.GetValueOrDefault((byte)97) is { Length: 17 } id && id[0] == 0 && id.AsSpan(1).ContainsAnyExcept((byte)0) && id.AsSpan(1).ContainsAnyExcept((byte)255))
            r.Ids = [Id(new(id.AsSpan(1))), Id(new(id.AsSpan(1), true))];
        return r;
        static string Text(DhcpRequest r, byte option) => Encoding.ASCII.GetString(r._options.GetValueOrDefault(option) ?? []);
        static string Id(Guid g) => g.ToString().ToUpperInvariant();
    }

    public byte[] Answer(byte type, IPAddress server, string file)
    {
        var b = new byte[548];
        _head.CopyTo(b, 0);
        b[0] = 2; b[3] = 0;
        b.AsSpan(12, 12).Clear();                                   // no addresses: those come from the real DHCP server
        server.TryWriteBytes(b.AsSpan(20), out _);                  // next server
        Encoding.ASCII.GetBytes(server.ToString(), b.AsSpan(44, 63));
        Encoding.ASCII.GetBytes(file, b.AsSpan(108, 127));
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(236), Cookie);
        var i = 240;
        void Add(byte option, ReadOnlySpan<byte> value) { b[i] = option; b[i + 1] = (byte)value.Length; value.CopyTo(b.AsSpan(i + 2)); i += 2 + value.Length; }
        Add(53, [type]);
        Add(54, server.GetAddressBytes());
        Add(60, "PXEClient"u8);
        if (_options.GetValueOrDefault((byte)97) is { Length: 17 } id) Add(97, id);
        Add(43, [6, 1, 8, 255]);                                    // PXE: no menu and no further search, just use the file named here
        b[i] = 255;
        return b;
    }
}
