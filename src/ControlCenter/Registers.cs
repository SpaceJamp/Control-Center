namespace ControlCenter;

/// <summary>
/// Register addresses, from the constants in the vendor's GCUService 1.0.2.70 and cross-checked against
/// Linux's uniwill-acpi driver. CpuTemp, GpuTemp and Fan2RpmLowLinux come from Linux only.
/// </summary>
public static class Reg
{
    public const ushort
        CpuTemp = 0x43E, GpuTemp = 0x44F, Fan1RpmHigh = 0x464, Fan1RpmLow = 0x465,
        Fan2RpmHigh = 0x46C, Fan2RpmLowLinux = 0x46D, Fan2RpmLowVendor = 0x46B, BatteryAlert = 0x494,
        Pl1Default = 0x730, Pl2Default = 0x731, ProjectId = 0x740, ApOem = 0x741,
        LightbarControl = 0x748, LightbarRed = 0x749, LightbarGreen = 0x74A, LightbarBlue = 0x74B,
        FanMode = 0x751, Fan1Duty = 0x75B, Fan2Duty = 0x75C, Support1 = 0x765, Support2 = 0x766, Trigger = 0x767,
        KeyboardRed = 0x769, KeyboardGreen = 0x76A, KeyboardBlue = 0x76B, Pl1 = 0x783, Pl2 = 0x784,
        KeyboardStatus = 0x78C, Support6 = 0x78E, ChargeProfile = 0x7A6, ChargeLimit = 0x7B9,
        FanTableSplit = 0x7C5, FanTableEnable = 0x7C6, CpuTable = 0xF00, GpuTable = 0xF30, TableEnd = 0xF5F, TableWritableEnd = 0xF5C;

    public static readonly Dictionary<ushort, string> Names = new()
    {
        [0x402] = "Battery design capacity 1", [0x403] = "Battery design capacity 2",
        [0x408] = "Battery design voltage 1", [0x409] = "Battery design voltage 2",
        [0x434] = "Battery current 1", [0x435] = "Battery current 2",
        [0x436] = "Battery remaining 1", [0x437] = "Battery remaining 2",
        [0x438] = "Battery voltage 1", [0x439] = "Battery voltage 2",
        [CpuTemp] = "CPU temperature", [GpuTemp] = "GPU temperature", [0x456] = "System ID", [0x45B] = "Silent mode status",
        [Fan1RpmHigh] = "Fan 1 speed, high", [Fan1RpmLow] = "Fan 1 speed, low", [0x466] = "BIOS info 5",
        [Fan2RpmLowVendor] = "Fan 2 speed, low (vendor's address)", [Fan2RpmHigh] = "Fan 2 speed, high",
        [Fan2RpmLowLinux] = "Fan 2 speed, low (Linux's address)", [0x476] = "BIOS function", [0x490] = "Power source",
        [BatteryAlert] = "Battery alert", [0x49F] = "BIOS info 3", [0x4A2] = "Battery temperature",
        [0x4A6] = "Battery cycles 1", [0x4A7] = "Battery cycles 2", [0x4AB] = "Battery charge",
        [0x727] = "Custom profile / doubled PL4 (Linux)", [Pl1Default] = "Gaming PL1 default", [Pl2Default] = "Gaming PL2 default",
        [0x732] = "Gaming PL4 default", [0x734] = "Office PL1 default", [0x735] = "Office PL2 default", [0x736] = "Office PL4 default",
        [0x738] = "CPU turbo time", [ProjectId] = "Project ID", [ApOem] = "App control / fan fault", [0x742] = "Support 5",
        [0x743] = "GPU power control / fan level 1", [0x744] = "GPU power / fan level 2", [0x745] = "Dynamic Boost target / fan level 3",
        [0x746] = "Dynamic Boost max / fan level 4", [0x747] = "Fan level 5",
        [LightbarControl] = "Lightbar control", [LightbarRed] = "Lightbar red", [LightbarGreen] = "Lightbar green", [LightbarBlue] = "Lightbar blue",
        [0x74C] = "OEM project ID", [0x74E] = "BIOS OEM", [FanMode] = "Performance and fan mode",
        [Fan1Duty] = "Fan 1 duty", [Fan2Duty] = "Fan 2 duty", [0x75D] = "Trigger 2",
        [Support1] = "Support 1", [Support2] = "Support 2", [Trigger] = "Trigger", [0x768] = "Switch status",
        [KeyboardRed] = "Keyboard red", [KeyboardGreen] = "Keyboard green", [KeyboardBlue] = "Keyboard blue",
        [0x782] = "BIOS OEM 2", [Pl1] = "PL1 setting", [Pl2] = "PL2 setting", [0x785] = "PL4 setting",
        [0x786] = "TCC offset / fan default", [0x787] = "Fan switch speed", [KeyboardStatus] = "Keyboard status and brightness",
        [Support6] = "Support 6", [0x7A3] = "BIOS OEM 3", [0x7A4] = "BIOS byte", [0x7A5] = "OEM 3", [ChargeProfile] = "Charging profile",
        [ChargeLimit] = "Charge limit", [FanTableSplit] = "Separate fan tables", [FanTableEnable] = "Custom fan table enable",
        [0x7CC] = "USB-C power priority", [0x7D0] = "Charge limit, lower", [0x7D3] = "Module ID",
        [0x7D8] = "Gaming TCC offset", [0x7D9] = "Office TCC offset", [0x7DA] = "Turbo TCC offset",
    };

    static readonly string[] TableParts = ["CPU step-up temp", "CPU step-down temp", "CPU fan duty", "GPU step-up temp", "GPU step-down temp", "GPU fan duty"];

    public static string NameOf(ushort address) =>
        address is >= CpuTable and <= TableEnd ? $"{TableParts[(address - CpuTable) / 16]} {(address & 15) + 1}" : Names.GetValueOrDefault(address, "");

    /// <summary>Areas the recorder and the viewer read.</summary>
    public static IEnumerable<ushort> Scannable =>
        Enumerable.Range(0x400, 0x400).Concat(Enumerable.Range(CpuTable, 0x60)).Select(a => (ushort)a);

    static readonly Dictionary<byte, string> Projects = new()
    {
        [1] = "GI", [2] = "GJ", [3] = "GK", [4] = "GICN", [5] = "GJCN", [6] = "GK5CN_X", [7] = "GK7CN_S", [8] = "GK7CPCS/GK5CQ7Z",
        [9] = "PF", [0xA] = "GK5CP", [0xB] = "IDP", [0xC] = "IDY_6Y", [0xD] = "IDY_7Y", [0xE] = "PF4MU/PF4MN/PF5MU", [0xF] = "CML_Gaming",
        [0x10] = "GK7NXXR", [0x11] = "GM5MU1Y", [0x12] = "PH4TRX1", [0x13] = "PH4TUX1", [0x14] = "PH4TQx1", [0x15] = "PH6TRX1",
        [0x16] = "PH6TQxx", [0x17] = "PH4A/PH6A", [0x18] = "PH4PQxx",
    };
    public static string? ProjectName(byte id) => Projects.GetValueOrDefault(id);
}
