using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ControlCenter;

public enum GpuMode { Hybrid, DGpu }

public sealed record FirmwareValue(byte[] Data, uint Attributes);

/// <summary>Uniwill's variables in the laptop's UEFI firmware. They survive a power cycle.</summary>
public interface IFirmware
{
    FirmwareValue? Read(string name);
    void Write(string name, FirmwareValue value);
}

/// <summary>
/// Switches the built-in screen between hybrid graphics and the NVIDIA GPU. The mode is one byte of UniWillVariable: the
/// vendor's NVRAM_STRUCT calls it OemDisplayMode, and the firmware copies it into the BIOS settings at the next start.
/// </summary>
public sealed partial class Controller
{
    const string Variable = "UniWillVariable", GuardedVariable = "OemMagicVariable";
    const int VariableSize = 180, ModeOffset = 0x62;
    const uint NormalAttributes = 7; // Non-volatile, visible to the BIOS and to Windows.

    readonly IFirmware _firmware;
    readonly bool _amd;

    byte Code(GpuMode mode) => (mode, _amd) switch
    {
        (GpuMode.Hybrid, true) => 0, (GpuMode.DGpu, true) => 1,
        (GpuMode.Hybrid, false) => 4, _ => 2,
    };

    static bool CpuIsAmd() => Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "VendorIdentifier", null) is "AuthenticAMD";

    FirmwareValue ReadGpuVariable()
    {
        if (_firmware.Read(GuardedVariable) is not null)
            throw new InvalidOperationException("This laptop's firmware guards the graphics mode against changes from Windows. Use the BIOS or the original Control Center.");
        if (_firmware.Read(Variable) is not { } value) throw new InvalidOperationException("This laptop's firmware has no graphics mode setting this app knows.");
        if (value.Data.Length != VariableSize || value.Attributes != NormalAttributes)
            throw new InvalidOperationException($"The firmware's settings have an unfamiliar layout ({value.Data.Length} bytes), so this app won't touch them.");
        return value;
    }

    /// <summary>The mode set for the next start, and why each mode can't be chosen (null when it can).</summary>
    public (GpuMode? Current, string? HybridLocked, string? DGpuLocked) GpuState()
    {
        lock (_gate)
        {
            var code = ReadGpuVariable().Data[ModeOffset];
            GpuMode? current = Enum.GetValues<GpuMode>().Where(m => Code(m) == code).Select(m => (GpuMode?)m).FirstOrDefault();
            if (current is not null && _state.GpuModesSeen.Add(code)) Save();
            string? Locked(GpuMode mode) =>
                ProjectName is null ? $"This laptop model (0x{ProjectId:X2}) isn't recognised."
                : current is null ? $"The current mode (0x{code:X2}) isn't one this app knows."
                : _state.GpuModesSeen.Contains(Code(mode)) ? null
                : "This laptop hasn't been seen in this mode yet. Switch to it once in the BIOS or the original Control Center, then press Check again.";
            return (current, Locked(GpuMode.Hybrid), Locked(GpuMode.DGpu));
        }
    }

    /// <summary>The lights the firmware shows at startup, saved there by the original app. For the report, to learn their format.</summary>
    public string FirmwareLights()
    {
        var data = ReadGpuVariable().Data;
        // Offsets from the vendor's NVRAM_STRUCT: RGBLightbarMode and its colour, then four 8-byte lighting commands.
        return $"Lightbar {Convert.ToHexString(data, 9, 4)}, keyboard {Convert.ToHexString(data, 15, 8)} {Convert.ToHexString(data, 23, 8)}, smart lightbar {Convert.ToHexString(data, 31, 8)} {Convert.ToHexString(data, 39, 8)}";
    }

    public void SetGpuMode(GpuMode mode)
    {
        lock (_gate)
        {
            StopIfVendorRunning();
            var (current, hybridLocked, dgpuLocked) = GpuState();
            if ((mode == GpuMode.Hybrid ? hybridLocked : dgpuLocked) is { } reason) throw new InvalidOperationException(reason);
            if (current == mode) return;
            var before = ReadGpuVariable();
            var backup = Path.Combine(_folder, $"{Variable}-{_ec.Name}-original.bin");
            if (!File.Exists(backup)) File.WriteAllBytes(backup, before.Data);
            var data = (byte[])before.Data.Clone();
            data[ModeOffset] = Code(mode);
            AddLog($"Firmware {Variable}[0x{ModeOffset:X2}] graphics mode: {before.Data[ModeOffset]:X2} -> {data[ModeOffset]:X2}");
            _firmware.Write(Variable, before with { Data = data });
            if (!ReadGpuVariable().Data.AsSpan().SequenceEqual(data)) throw new EcException("The firmware didn't keep the new graphics mode. Check it in the BIOS before restarting.");
        }
    }
}

public sealed class WindowsFirmware : IFirmware
{
    const string Guid = "{9f33f85c-13ca-4fd1-9c4a-96217722c593}";
    const int InvalidFunction = 1, NotFound = 203, NotAllAssigned = 1300;

    public FirmwareValue? Read(string name)
    {
        EnablePrivilege();
        var buffer = new byte[4096];
        var size = GetFirmwareEnvironmentVariableExW(name, Guid, buffer, buffer.Length, out var attributes);
        if (size > 0) return new(buffer[..size], attributes);
        var error = Marshal.GetLastWin32Error();
        // InvalidFunction means Windows was started without UEFI.
        return error is NotFound or InvalidFunction ? null : throw new Win32Exception(error);
    }

    public void Write(string name, FirmwareValue value)
    {
        EnablePrivilege();
        if (!SetFirmwareEnvironmentVariableExW(name, Guid, value.Data, value.Data.Length, value.Attributes)) throw new Win32Exception();
    }

    static void EnablePrivilege()
    {
        const uint adjustAndQuery = 0x28, enabled = 2;
        if (!OpenProcessToken(GetCurrentProcess(), adjustAndQuery, out var token)) throw new Win32Exception();
        try
        {
            if (!LookupPrivilegeValueW(null, "SeSystemEnvironmentPrivilege", out var id)) throw new Win32Exception();
            var privilege = new Privilege { Count = 1, Id = id, Attributes = enabled };
            if (!AdjustTokenPrivileges(token, false, ref privilege, 0, 0, 0) || Marshal.GetLastWin32Error() == NotAllAssigned) throw new Win32Exception();
        }
        finally { CloseHandle(token); }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct Privilege { public uint Count; public long Id; public uint Attributes; }
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern int GetFirmwareEnvironmentVariableExW(string name, string guid, byte[] buffer, int size, out uint attributes);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool SetFirmwareEnvironmentVariableExW(string name, string guid, byte[] value, int size, uint attributes);
    [DllImport("kernel32")] static extern nint GetCurrentProcess();
    [DllImport("kernel32")] static extern bool CloseHandle(nint handle);
    [DllImport("advapi32", SetLastError = true)] static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool LookupPrivilegeValueW(string? system, string name, out long id);
    [DllImport("advapi32", SetLastError = true)] static extern bool AdjustTokenPrivileges(nint token, bool disableAll, ref Privilege state, int length, nint previous, nint returned);
}

/// <summary>Pretend firmware for demo mode and tests. Starts as an AMD laptop in hybrid mode.</summary>
public sealed class SimulatedFirmware : IFirmware
{
    public Dictionary<string, FirmwareValue> Variables { get; } = new() { ["UniWillVariable"] = new(new byte[180], 7) };
    public FirmwareValue? Read(string name) => Variables.GetValueOrDefault(name);
    public void Write(string name, FirmwareValue value) => Variables[name] = value;
}
