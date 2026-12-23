using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ControlCenter;

/// <summary>Per-key RGB keyboards with an ITE 8291 (revision 3) USB lighting controller.</summary>
public sealed class IteKeyboard : IDisposable
{
    const ushort Vendor = 0x048D, Revision = 0x0003;
    static readonly ushort[] Products = [0x6004, 0x6006, 0x600B, 0xCE00];
    public const int Rows = 6, Columns = 21;
    const int FeatureLength = 9;

    /// <summary>Which settings an effect takes. The codes come from the vendor's constants and the open-source ite8291r3 driver, which agree.</summary>
    public sealed record Effect(string Name, byte Code, bool Speed = true, bool Color = true, bool Direction = false, bool Reactive = false);
    public static readonly Effect[] Effects =
    [
        new("Breathing", 2), new("Wave", 3, Color: false, Direction: true), new("Random keys", 4), new("React to typing", 4, Reactive: true),
        new("Rainbow", 5, Speed: false, Color: false), new("Ripple", 6), new("Ripple from typing", 6, Reactive: true), new("Marquee", 9, Color: false),
        new("Raindrop", 10), new("Aurora", 14), new("Fireworks", 17),
    ];
    /// <summary>In the order of the keyboard's own palette, from 1.</summary>
    public static readonly string[] EffectColors = ["Red", "Orange", "Yellow", "Green", "Blue", "Teal", "Purple", "All colours"];
    public static readonly string[] Directions = ["Right", "Left", "Up", "Down"];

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
    public static IteKeyboard? Find() => Paths().Select(Open).FirstOrDefault(k => k is not null);

    /// <summary>USB IDs of ITE lighting devices, supported or not. Nothing is opened.</summary>
    public static string[] Seen() => [.. Paths().Select(p => p.ToLowerInvariant()).Where(p => p.Contains($"vid_{Vendor:x4}&pid_"))
        .Select(p => $"{Vendor:X4}:{p.Substring(p.IndexOf("&pid_") + 5, 4).ToUpperInvariant()}").Distinct()];

    static IEnumerable<string> Paths()
    {
        HidD_GetHidGuid(out var guid);
        var devices = SetupDiGetClassDevsW(ref guid, 0, 0, 0x12); // present device interfaces
        if (devices == -1) yield break;
        try
        {
            var item = new InterfaceData { Size = Marshal.SizeOf<InterfaceData>() };
            for (var i = 0; SetupDiEnumDeviceInterfaces(devices, 0, ref guid, i, ref item); i++)
            {
                SetupDiGetDeviceInterfaceDetailW(devices, ref item, 0, 0, out var size, 0);
                if (size <= 0) continue;
                var detail = Marshal.AllocHGlobal(size);
                string? path = null;
                try
                {
                    Marshal.WriteInt32(detail, 8); // cbSize of the 64-bit SP_DEVICE_INTERFACE_DETAIL_DATA_W
                    if (SetupDiGetDeviceInterfaceDetailW(devices, ref item, detail, size, out _, 0)) path = Marshal.PtrToStringUni(detail + 4);
                }
                finally { Marshal.FreeHGlobal(detail); }
                if (path is not null) yield return path;
            }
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

    /// <param name="store">Also asks the keyboard to keep the light in its own memory. That memory wears out, so only when the user asks.</param>
    public void Set(KeyboardLight light, bool store = false)
    {
        Send(Command(light, store));
        if (light.Mode is not (KeyboardLight.OneColor or KeyboardLight.Paint)) return;
        for (byte i = 0; i < Rows; i++)
        {
            Send(0x16, 0, i);
            if (!WriteFile(_handle, Row(light, i, _outputLength), _outputLength, out _, 0)) throw new Win32Exception();
        }
    }

    public static byte[] Command(KeyboardLight light, bool store = false)
    {
        if (store)
        {
            if (light.Mode == KeyboardLight.Off) throw new InvalidOperationException("Choose a light to save first.");
            var command = new byte[8];
            Command(light).CopyTo(command, 0);
            command[7] = 1; // The vendor's NV_SAVE, and "save" in the open-source ite8291r3 driver.
            return command;
        }
        var level = (byte)(Math.Clamp(light.Brightness, 0, 100) / 2); // The hardware's range is 0 to 50.
        if (light.Mode == KeyboardLight.Off) return [0x08, 0x01];
        if (light.Mode is KeyboardLight.OneColor or KeyboardLight.Paint) return [0x08, 0x02, 0x33, 0, level];
        var effect = Effects.FirstOrDefault(e => e.Name == light.Mode) ?? throw new InvalidOperationException($"Unknown keyboard effect \"{light.Mode}\".");
        return [0x08, 0x02, effect.Code,
            (byte)(effect.Speed ? 10 - Math.Clamp(light.Speed, 1, 10) : 0), // The hardware counts down: 0 is fastest.
            level, (byte)(effect.Color ? Math.Clamp(light.EffectColor, 1, 8) : 0),
            (byte)(effect.Direction ? Math.Clamp(light.Direction, 1, 4) : effect.Reactive ? 1 : 0)];
    }

    /// <summary>A report ID, one unused byte, then all blue, all green and all red values.</summary>
    public static byte[] Row(KeyboardLight light, int row, int length)
    {
        var data = new byte[length];
        for (var i = 0; i < Columns; i++)
        {
            var color = light.Mode == KeyboardLight.Paint ? light.Keys?.ElementAtOrDefault(row * Columns + i) ?? 0 : light.Color;
            (data[2 + i], data[2 + Columns + i], data[2 + 2 * Columns + i]) = ((byte)color, (byte)(color >> 8), (byte)(color >> 16));
        }
        return data;
    }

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
