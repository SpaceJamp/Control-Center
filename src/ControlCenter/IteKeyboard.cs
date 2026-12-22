using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ControlCenter;

/// <summary>Per-key RGB keyboards with an ITE 8291 (revision 3) USB lighting controller.</summary>
public sealed class IteKeyboard : IDisposable
{
    const ushort Vendor = 0x048D, Revision = 0x0003;
    static readonly ushort[] Products = [0x6004, 0x6006, 0x600B, 0xCE00];
    const int Rows = 6, Columns = 21, FeatureLength = 9;
    public const int MaxBrightness = 50;

    /// <summary>Effect codes the vendor's constants and the open-source ite8291r3 driver agree on.</summary>
    public static readonly (string Name, byte Code)[] Effects =
        [("Breathing", 2), ("Wave", 3), ("Reactive", 4), ("Rainbow", 5), ("Ripple", 6), ("Marquee", 9), ("Raindrop", 10), ("Aurora", 14), ("Spark", 17)];

    readonly SafeFileHandle _handle;
    readonly int _outputLength;
    public string Firmware { get; }

    IteKeyboard(SafeFileHandle handle, int outputLength)
    {
        (_handle, _outputLength) = (handle, outputLength);
        Send(0x80);
        var reply = new byte[FeatureLength];
        if (!HidD_GetFeature(_handle, reply, reply.Length)) throw new Win32Exception();
        Firmware = $"{reply[2]}.{reply[3]}.{reply[4]}.{reply[5]}";
    }

    /// <summary>Null when there is no supported keyboard.</summary>
    public static IteKeyboard? Find()
    {
        HidD_GetHidGuid(out var guid);
        var devices = SetupDiGetClassDevsW(ref guid, 0, 0, 0x12); // present device interfaces
        if (devices == -1) return null;
        try
        {
            var item = new InterfaceData { Size = Marshal.SizeOf<InterfaceData>() };
            for (var i = 0; SetupDiEnumDeviceInterfaces(devices, 0, ref guid, i, ref item); i++)
            {
                SetupDiGetDeviceInterfaceDetailW(devices, ref item, 0, 0, out var size, 0);
                if (size <= 0) continue;
                var detail = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.WriteInt32(detail, 8); // cbSize of the 64-bit SP_DEVICE_INTERFACE_DETAIL_DATA_W
                    if (!SetupDiGetDeviceInterfaceDetailW(devices, ref item, detail, size, out _, 0)) continue;
                    if (Open(Marshal.PtrToStringUni(detail + 4)!) is { } keyboard) return keyboard;
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
            return null;
        }
        finally { SetupDiDestroyDeviceInfoList(devices); }
    }

    static IteKeyboard? Open(string path)
    {
        // Checked on the path first, so no other USB device is ever opened.
        if (!path.Contains($"vid_{Vendor:x4}", StringComparison.OrdinalIgnoreCase)) return null;
        var handle = CreateFileW(path, 0xC0000000, 3, 0, 3, 0, 0);
        if (!handle.IsInvalid)
        {
            var attributes = new Attributes { Size = Marshal.SizeOf<Attributes>() };
            if (HidD_GetAttributes(handle, ref attributes) && Products.Contains(attributes.Product) && attributes.Version == Revision && HidD_GetPreparsedData(handle, out var data))
            {
                var status = HidP_GetCaps(data, out var caps);
                HidD_FreePreparsedData(data);
                if (status == 0x110000 && caps.FeatureLength == FeatureLength && caps.OutputLength >= 3 * Columns + 2) return new(handle, caps.OutputLength);
            }
        }
        handle.Dispose();
        return null;
    }

    public void SetEffect(byte code, int brightness, int speed) =>
        Send(0x08, 0x02, code, (byte)Math.Clamp(speed, 1, 10), Level(brightness), 8 /* random colours */);

    public void SetColor(byte red, byte green, byte blue, int brightness)
    {
        Send(0x08, 0x02, 0x33, 0, Level(brightness));
        // A row is a report ID, one unused byte, then all blue, all green and all red values.
        var row = new byte[_outputLength];
        Array.Fill(row, blue, 2, Columns);
        Array.Fill(row, green, 2 + Columns, Columns);
        Array.Fill(row, red, 2 + 2 * Columns, Columns);
        for (byte i = 0; i < Rows; i++)
        {
            Send(0x16, 0, i);
            if (!WriteFile(_handle, row, row.Length, out _, 0)) throw new Win32Exception();
        }
    }

    public void TurnOff() => Send(0x08, 0x01);
    static byte Level(int brightness) => (byte)Math.Clamp(brightness, 0, MaxBrightness);

    void Send(params ReadOnlySpan<byte> command)
    {
        var report = new byte[FeatureLength];
        command.CopyTo(report.AsSpan(1));
        if (!HidD_SetFeature(_handle, report, report.Length)) throw new Win32Exception();
    }

    public void Dispose() => _handle.Dispose();

    [StructLayout(LayoutKind.Sequential)] struct InterfaceData { public int Size; public Guid Class; public int Flags; public nint Reserved; }
    [StructLayout(LayoutKind.Sequential)] struct Attributes { public int Size; public ushort Vendor, Product, Version; }
    [StructLayout(LayoutKind.Sequential)] unsafe struct Caps { public ushort Usage, UsagePage, InputLength, OutputLength, FeatureLength; public fixed ushort Rest[27]; }

    [DllImport("hid")] static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("hid")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetAttributes(SafeFileHandle device, ref Attributes attributes);
    [DllImport("hid")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetPreparsedData(SafeFileHandle device, out nint data);
    [DllImport("hid")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_FreePreparsedData(nint data);
    [DllImport("hid")] static extern int HidP_GetCaps(nint data, out Caps caps);
    [DllImport("hid", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_SetFeature(SafeFileHandle device, byte[] report, int length);
    [DllImport("hid", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetFeature(SafeFileHandle device, byte[] report, int length);
    [DllImport("setupapi")] static extern nint SetupDiGetClassDevsW(ref Guid guid, nint enumerator, nint window, int flags);
    [DllImport("setupapi")] static extern bool SetupDiEnumDeviceInterfaces(nint devices, nint device, ref Guid guid, int index, ref InterfaceData data);
    [DllImport("setupapi")] static extern bool SetupDiGetDeviceInterfaceDetailW(nint devices, ref InterfaceData item, nint detail, int size, out int needed, nint device);
    [DllImport("setupapi")] static extern bool SetupDiDestroyDeviceInfoList(nint devices);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true)] static extern bool WriteFile(SafeFileHandle file, byte[] data, int length, out int written, nint overlapped);
}
