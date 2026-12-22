# Control Center

A native Windows control center for Uniwill-based laptops such as XMG: temperatures, fans, performance modes, battery limits, lighting, hybrid/dGPU switching and diagnostics.

Its readings have been checked on one laptop (Eluktronics MECH-15 G3). Changing settings has not been tested on real hardware yet. Every hardware control stays locked until you confirm it on yours.

## On the laptop

1. Keep the original Control Center installed. It provides the driver, and you need it to confirm each control.
2. Unzip `ControlCenter.zip` anywhere and run `ControlCenter.exe`. Windows may warn that it isn't signed.
3. Check that the Dashboard readings look right. An orange "Demo mode" bar means the driver wasn't found.
4. Open **Diagnostics > Health**, press **Run checks**, then **Save report**.
5. Close the original app, then press **Check automatically** in **Diagnostics > Confirm controls**. It changes each control for a moment and puts the old value back. Then press **Save report**. **Record instead** only watches while you make the changes in the original app.
6. For hybrid/dGPU, switch once in the original app or the BIOS, then press **Check again** on the Performance page.
7. To change settings from this app, stop the original one first. This app tells you while it is still running.

The first run on a laptop copies the app to `C:\Program Files\Control Center Native` and starts it with Windows, in the tray. You can turn that off on the Dashboard.

## Build

```powershell
dotnet run --project tests
powershell -ExecutionPolicy Bypass -File package.ps1
```

`package.ps1` raises the build number, shown at the bottom left of the app and in reports, and writes `dist\ControlCenter.zip`. Run `ControlCenter.exe --demo` to try the app without a laptop.

GPL-3.0. Not affiliated with Uniwill or XMG.
