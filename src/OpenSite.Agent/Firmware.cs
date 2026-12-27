using System.Buffers.Binary;
using System.Text;

namespace OpenSite.Agent;

/// <summary>
/// Asks the firmware to start Windows from the disk at the next start, once. Otherwise a computer whose boot order begins with
/// the network or with the USB stick that is still in it would start the installation again instead of going on.
/// </summary>
static class Firmware
{
    const string Efi = "{8be4df61-93ca-11d2-aa0d-00e098032b8c}";

    /// <summary>Our own entry, always the same one. It is not in the boot order.</summary>
    const ushort Own = 0x4F53;

    /// <summary>The entry that this Windows started with, or else the first one of Windows in the boot order. Entries of an erased Windows may still be there.</summary>
    /// <param name="read">Gets a firmware variable, or null.</param>
    internal static ushort? WindowsEntry(Func<string, byte[]?> read)
    {
        byte[] order = [.. read("BootCurrent") ?? [], .. read("BootOrder") ?? []];
        for (var i = 0; i + 1 < order.Length; i += 2)
        {
            var id = BinaryPrimitives.ReadUInt16LittleEndian(order.AsSpan(i));
            // Attributes, length of the path, name with a zero at the end, path
            if (read($"Boot{id:X4}") is not { Length: > 8 } e || (e[0] & 1) == 0) continue;
            if (Encoding.Unicode.GetString(e.AsSpan(6, (e.Length - 6) & ~1)).Split('\0')[0] == "Windows Boot Manager") return id;
        }
        return read($"Boot{Own:X4}") is { Length: > 8 } ? Own : null; // from when this Windows was installed
    }

    /// <summary>An entry (EFI_LOAD_OPTION) that starts Windows from a GPT partition.</summary>
    internal static byte[] Entry(uint number, ulong start, ulong size, Guid partition)
    {
        var file = Encoding.Unicode.GetBytes(@"\EFI\Microsoft\Boot\bootmgfw.efi" + "\0");
        var path = new MemoryStream();
        using (var w = new BinaryWriter(path))
        {
            w.Write([4, 1, 42, 0]); w.Write(number); w.Write(start); w.Write(size); w.Write(partition.ToByteArray()); w.Write([2, 2]); // a GPT partition, named by its GUID
            w.Write([4, 4]); w.Write((ushort)(4 + file.Length)); w.Write(file);
            w.Write([0x7f, 0xff, 4, 0]);
        }
        var p = path.ToArray();
        return [1, 0, 0, 0, (byte)p.Length, (byte)(p.Length >> 8), .. Encoding.Unicode.GetBytes("Windows Boot Manager\0"), .. p];
    }

    static byte[]? EntryFor(string drive)
    {
        using var h = Native.CreateFile($@"\\.\{drive}", 0, 3, 0, 3, 0, 0);
        var (info, disk) = (new byte[144], new byte[24]);
        if (h.IsInvalid || !Native.DeviceIoControl(h, 0x70048, null, 0, info, info.Length, out _, 0) || !Native.DeviceIoControl(h, 0x70000, null, 0, disk, disk.Length, out _, 0) || info[0] != 1) return null; // partition, geometry
        var sector = BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(20));
        return Entry(BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(24)), BinaryPrimitives.ReadUInt64LittleEndian(info.AsSpan(8)) / sector, BinaryPrimitives.ReadUInt64LittleEndian(info.AsSpan(16)) / sector, new(info.AsSpan(48, 16)));
    }

    /// <summary>Returns false if it did not work. The computer then follows its normal boot order.</summary>
    /// <param name="efiDrive">The EFI partition of a Windows that was just put on the disk, which the firmware does not know yet.</param>
    public static bool StartWindowsNext(string? efiDrive = null)
    {
        Native.GetFirmwareType(out var type);
        if (type != 2 || !Allow()) return false;
        var buffer = new byte[4096];
        var id = efiDrive is { Length: 2 } ? EntryFor(efiDrive) is { } made && Native.SetFirmwareVariable($"Boot{Own:X4}", Efi, made, (uint)made.Length) ? Own : (ushort?)null
            : WindowsEntry(name => Native.GetFirmwareVariable(name, Efi, buffer, (uint)buffer.Length) is > 0 and var n ? buffer[..(int)n] : null);
        if (id is not { } entry) return false;
        var value = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(value, entry);
        return Native.SetFirmwareVariable("BootNext", Efi, value, 2);
    }

    static bool Allow()
    {
        if (!Native.OpenProcessToken(-1, 0x28, out var token)) return false; // adjust privileges, query
        using (token) return Native.LookupPrivilegeValue(null, "SeSystemEnvironmentPrivilege", out var id) && Native.AdjustTokenPrivileges(token, false, new() { Count = 1, Id = id, Attributes = 2 }, 0, 0, 0) && System.Runtime.InteropServices.Marshal.GetLastPInvokeError() == 0;
    }
}
