using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ControlCenter;

/// <summary>The laptop's embedded controller, addressed as 8-bit registers.</summary>
public interface IEc : IDisposable
{
    string Name { get; }
    byte Read(ushort address);
    void Write(ushort address, byte value);
}

public sealed class EcException(string message) : Exception(message);

/// <summary>Talks to the vendor's UWACPIDriver.sys, which must already be installed.</summary>
public sealed class DriverEc : IEc
{
    const uint IoctlEcRead = 0x9C40A488, IoctlEcWrite = 0x9C40A48C;
    const int ErrorFileNotFound = 2;
    readonly SafeFileHandle _handle;
    readonly Lock _lock = new();

    DriverEc(SafeFileHandle handle) => _handle = handle;
    public string Name => "driver";

    /// <summary>Null when the driver is not installed. Any other failure throws.</summary>
    public static DriverEc? TryOpen()
    {
        var handle = CreateFileW(@"\\.\ACPIDriver", 0xC0000000, 3, 0, 3, 0, 0);
        if (!handle.IsInvalid) return new DriverEc(handle);
        var error = Marshal.GetLastWin32Error();
        return error == ErrorFileNotFound ? null : throw new Win32Exception(error);
    }

    public byte Read(ushort address)
    {
        var result = Call(IoctlEcRead, address, 0);
        // The driver reports success even when the ACPI call failed, leaving the address in the buffer.
        if (result == address) throw new EcException($"The controller did not answer a read of 0x{address:X3}.");
        return (byte)result;
    }

    // A failed write is not reported either, so callers must read the value back.
    public void Write(ushort address, byte value) => Call(IoctlEcWrite, address, value);

    unsafe uint Call(uint ioctl, ushort address, uint value)
    {
        if (address <= 0xFF) throw new ArgumentOutOfRangeException(nameof(address));
        var buffer = stackalloc uint[4] { address, value, 0, 0 };
        lock (_lock)
            if (!DeviceIoControl(_handle, ioctl, buffer, 16, buffer, 16, out _, 0)) throw new Win32Exception();
        return buffer[0];
    }

    public void Dispose() => _handle.Dispose();

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true)]
    static extern unsafe bool DeviceIoControl(SafeFileHandle device, uint code, void* input, int inputSize, void* output, int outputSize, out int returned, nint overlapped);
}

/// <summary>A pretend laptop, for demo mode and tests.</summary>
public sealed class SimulatedEc : IEc
{
    readonly byte[] _ram = new byte[0x10000];
    readonly long _start = Environment.TickCount64;
    public string Name => "simulated";
    public bool FanStalled, IgnoreWrites;
    public int? FixedTemperature;

    public SimulatedEc()
    {
        _ram[Reg.ProjectId] = 0x17;
        _ram[Reg.Support1] = 0xC0;
        _ram[Reg.Support2] = 0x04;
        _ram[Reg.Support6] = 0x48;
        _ram[Reg.Pl1Default] = 45; _ram[Reg.Pl2Default] = 60;
        _ram[Reg.Pl1] = 35; _ram[Reg.Pl2] = 55;
        _ram[Reg.ChargeLimit] = 100;
        _ram[Reg.LightbarRed] = 10; _ram[Reg.KeyboardRed] = 20;
        _ram[Reg.KeyboardStatus] = 0x40;
    }

    public byte Read(ushort address)
    {
        var temperature = FixedTemperature ?? 58 + (int)(14 * Math.Sin((Environment.TickCount64 - _start) / 9000.0));
        var duty = Duty(temperature);
        var rpm = FanStalled ? 0 : duty * 26;
        return address switch
        {
            Reg.CpuTemp => (byte)temperature,
            Reg.GpuTemp => (byte)(temperature - 8),
            Reg.Fan1Duty or Reg.Fan2Duty => (byte)duty,
            Reg.Fan1RpmHigh or Reg.Fan2RpmHigh => (byte)(rpm >> 8),
            Reg.Fan1RpmLow or Reg.Fan2RpmLowLinux => (byte)rpm,
            _ => _ram[address],
        };
    }

    int Duty(int temperature)
    {
        if ((_ram[Reg.FanMode] & 0x40) != 0) return 200;
        if ((_ram[Reg.FanTableEnable] & 4) == 0) return Math.Clamp(temperature * 2 - 40, 0, 200);
        for (var i = 0; i < 16; i++)
            if (temperature < _ram[Reg.CpuTable + i]) return _ram[Reg.CpuTable + 0x20 + i];
        return 200;
    }

    public void Write(ushort address, byte value) { if (!IgnoreWrites) _ram[address] = value; }
    public void Dispose() { }
}
