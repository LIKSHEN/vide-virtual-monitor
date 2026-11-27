# Vide – Virtual Desktop Extend

Make Windows believe an external monitor is plugged in, so you can **Extend** your desktop (Win+P)
and share a *whole screen* in Teams / Zoom / Meet while travelling — while your private stuff stays
on the laptop screen.

## How it works

Windows only offers *Extend* when a display driver reports a second monitor. Vide manages the free,
MIT-licensed and properly signed **[Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver)**
(an IddCx indirect display driver, hardware ID `Root\MttVDD`). No Secure Boot or test-signing changes
are needed.

| Piece | What Vide does |
|---|---|
| Driver | Installs it from the signed release (winget or an extracted zip), shows who signed it first |
| Monitor | Turns the virtual monitor ON/OFF (enables/disables the device) |
| Resolution | 720p, 1366×768, 900p, **1080p**, 1920×1200, 1440p, 2560×1600, 4K, **your laptop's own resolution**, and **Custom...** (saved in `%APPDATA%\Vide\custom-resolutions.txt`). All are written to `C:\VirtualDisplayDriver\vdd_settings.xml`; picking one the driver hasn't loaded yet offers a one-click reload |
| Projection | Extend / Duplicate / PC screen only — same as Win+P (and Win+P itself now works) |
| Preview | Live mirror of the invisible screen at 30 fps, or 60 fps with the preview's "60 fps" box (GPU Desktop Duplication, GDI fallback). Frames are shrunk on the GPU before reading back, and capture stops while the preview is minimized. Click-through sends clicks and scrolling to it |

Vide runs as a normal user. Only driver steps (install / on / off / uninstall) ask for administrator
permission via the usual UAC prompt.

## Build

Uses the C# compiler that ships with Windows — no Visual Studio needed.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Output: `bin\Vide.exe` (single file). If Windows Security's *Controlled folder access* blocks writing
inside Documents, the script builds to `%LOCALAPPDATA%\Vide\Vide.exe` instead and tells you so.
If Vide is running, the script asks it to exit, rebuilds, and starts the new build (the virtual monitor
stays on throughout). Run `Vide.exe --tray` to start minimised to the tray
(handy in the Startup folder).

## First-time setup

1. Start `Vide.exe`.
2. Install the driver, either:
   - **Install with winget** (runs `winget install --id=VirtualDrivers.Virtual-Display-Driver -e`).
     That package only *downloads* the signed driver (a portable zip of the "VDD Control" app), so when
     winget finishes, Vide installs the driver from the package's `SignedDrivers` folder itself. If it was
     downloaded earlier, the button reads **Install driver (downloaded)**. Or:
   - **Download page** → download the signed driver zip for your CPU (x64 or ARM64) → extract →
     **Install from folder...**
3. Approve the UAC prompt. Vide plugs in the virtual monitor and extends the desktop onto it.

## Every meeting

1. Tray icon → **Turn virtual monitor ON** (or press Win+P → Extend if it is already on).
2. Move what you want to show: **Win+Shift+Left/Right** or drag it off the screen edge.
3. **Preview virtual screen** to see exactly what viewers see; click in the preview to interact.
4. In the meeting app, share **Screen 2** (the virtual display).
5. Afterwards: **Turn virtual monitor OFF** — windows come back to the laptop screen.

## Troubleshooting

- **Lost windows / black screen**: press Win+P, then choose *PC screen only*. Vide never offers
  "Second screen only" because the virtual screen cannot be seen.
- **Code 52** in Vide's status: Windows rejected the driver signature — use the official signed release.
- **Resolution not offered**: Turn OFF then ON so the driver reloads `vdd_settings.xml`.
- **Before big GPU driver updates**: uninstall the virtual driver first (driver author's advice).
- **Uninstall**: Vide → *Uninstall* removes the device. The driver package itself can be removed with
  `pnputil /enum-drivers` → `pnputil /delete-driver oemNN.inf`.

## Project layout

```
src/Program.cs        entry point, single instance, elevated helper commands
src/MainForm.cs       main window + tray icon
src/PreviewForm.cs    live preview with click-through (capture + scaling on a background thread)
src/DesktopDuplication.cs  GPU capture of one monitor (DXGI Desktop Duplication via raw COM)
src/FrameBuffer.cs    native GDI bitmap the captured frame lives in
src/VirtualDisplay.cs driver install / enable / disable / settings XML (SetupAPI + pnputil)
src/Displays.cs       find the virtual monitor, resolutions, Win+P topology (SetDisplayConfig)
src/CustomResolutionDialog.cs  "Custom..." width x height dialog
src/Native.cs         Win32 P/Invoke declarations
src/app.manifest      asInvoker + per-monitor DPI awareness
build.ps1             build script
```

## License

[MIT](LICENSE) © 2026 LIKSHEN

Vide does not include or redistribute the virtual display driver. The
[Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver) is a separate
project under its own MIT license; you download it from its official release (directly or via winget).
