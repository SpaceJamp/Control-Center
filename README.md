# Control Center

A native Windows control center for Uniwill-based laptops such as XMG: temperatures, fans, performance modes, battery limits, lighting, hybrid/dGPU switching and diagnostics.

Tried on one laptop so far (Eluktronics MECH-15 G3): its readings, performance mode, fan boost, power limits, charging and lightbar registers. Every hardware control stays locked until you confirm it on yours.

## On the laptop

1. Keep the original Control Center installed, because it provides the driver, but close it before changing settings here. This app tells you while it is still running.
2. Download `ControlCenter-Setup.exe` from [Releases](https://github.com/SpaceJamp/Control-Center/releases/latest) and run it. Windows may warn that the publisher is unknown.
3. Check that the Dashboard readings look right. An orange "Demo mode" bar means the driver wasn't found.
4. Press **Check automatically** in **Diagnostics > Confirm controls**. It changes each control for a moment and puts the old value back. **Record instead** only watches while you make the changes in the original app.
5. For hybrid/dGPU, switch once in the original app or the BIOS, then press **Check again** on the Performance page.

The installed app starts with Windows, in the tray. You can turn that off on the Dashboard. Remove it from Windows Settings > Apps; your saved settings stay in `%LOCALAPPDATA%\ControlCenterNative`.

## Fans

The Performance page has a fan curve editor for each fan. Drag the points, start from Quiet, Balanced or Cool, or save your own profiles. A setting keeps the fans from speeding up and slowing down over and over. Curves that would let the laptop overheat are refused, and fans always run flat out from 95 °C.

**Learning auto** adjusts the curve for you. Choose a temperature to aim for. After each minute it slows the fans where there is room to spare, speeds them up where the laptop runs hot, and widens the slow-down gap if the fans keep changing speed. It always stays between Quiet and Cool. The graph follows the curve as it learns, and the page says what it decided. Everything it learns stays on the laptop.

When the CPU or GPU suddenly heats up, the fans go to full speed at once instead of speeding up gradually, and stay there until it has cooled down. This works in every fan mode, needs fan boost to be confirmed, and can be turned off under **Fan boost**.

Your fan curves, power limits and lighting come back after a restart or sleep. The curves need the app running, in its window or the tray. When it exits, the laptop controls the fans again.

## Lighting

**Save in the keyboard** asks an RGB keyboard to keep its light itself, so it can show before Windows starts. The original app's **Save to BIOS** also covers the lightbar. This app can't do that yet; its reports show what the original saved, to work out the format.

## Updates

The app looks for a new build when it starts and once a day, and asks before installing it. The only thing it contacts is GitHub.

Each build is signed with a key that stays on the developer's PC. Before running an installer, the app checks that the signature is valid, the build is newer, and the file is exactly the one that was signed. It downloads to a folder that only administrators can change.

## Build

```powershell
dotnet run --project tests
powershell -ExecutionPolicy Bypass -File package.ps1
powershell -ExecutionPolicy Bypass -File publish.ps1
```

`package.ps1` raises the build number, shown at the bottom left of the app and in reports, then builds and signs `dist\ControlCenter-Setup.exe`. `publish.ps1` puts that build on GitHub Releases once the source is committed and pushed. Run `ControlCenter.exe --demo` to try the app without a laptop.

GPL-3.0. Not affiliated with Uniwill or XMG.
