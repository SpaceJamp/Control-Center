# Control Center design

**Goal:** a native Windows replacement for Uniwill/XMG Control Center 4.9.47.13, with deep diagnostics, for an XMG/Uniwill laptop.

## Approaches considered

| Approach | Trade-off |
|---|---|
| **C# with WPF (chosen)** | One small tray app, no extra libraries. Needs .NET, which the package carries. |
| Rust with Win32 | Smallest program, but every control and graph is built by hand. |
| WinUI 3 | Most modern look, but heavier to install and awkward for an administrator app. |

## How it reaches the hardware

- **Controller registers:** the vendor's installed `UWACPIDriver.sys`, using only its two EC calls (read `0x9C40A488`, write `0x9C40A48C`). The driver also exposes raw memory and port access, which this app never uses. It reports success even when a call failed, so every write is read back.
- **Graphics mode:** one byte of a UEFI variable, `UniWillVariable[0x62]`. The offset comes from the vendor's own `NVRAM_STRUCT` metadata. The values are 0 hybrid and 1 dGPU on AMD, 4 and 2 on Intel. Two public projects (HydroControl, open-revo) found the same offset and values.
- **Per-key keyboard:** ITE 8291 USB controller, directly.
- **Colour profiles:** the Windows gamma ramp.

Register meanings come from constants in the vendor's service and are cross-checked against Linux's Uniwill drivers. The vendor's encrypted code was not decrypted. No vendor file is in this repository.

## Safety rules

1. Every controller setting starts locked. It unlocks after the automatic check, or after its own register is seen changing on that laptop. The automatic check needs the fans to respond for fan boost and fan curves; for the rest, the laptop must keep the new value. It puts every value back.
2. A feature can write only its own register bits.
3. Nothing is written while the original Control Center is running.
4. Original values are saved to disk before the first write, and can be restored.
5. Fan curves must reach 25% by 75 °C and 60% by 85 °C, and always run at 100% from 95 °C.
6. Power limits can't go above the controller's own gaming defaults.
7. The graphics mode can only be set to one the laptop has already been seen using. Unfamiliar or guarded firmware is refused.
8. On exit and at Windows shutdown, the fans go back to automatic.

The USB keyboard is matched by its exact ID instead of rule 1. Colour profiles don't touch the controller.

## Left out

iGPU-only mode, AI camera features, water-cooler Bluetooth, game overlay, overclocking.

## Known limits

- Readings checked on an Eluktronics MECH-15 G3 (board GM5ZxxO, project `0x10`). Writes tested only on a simulated controller and firmware.
- Custom settings are not reapplied after a restart.
- The second fan's low speed byte differs between sources (`0x46B` or `0x46D`). On the GM5ZxxO, `0x46D` is right: it follows the fan and `0x46B` does not.
