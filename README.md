# BatEye

BatEye is a portable Windows tray app that shows battery levels for your laptop and supported peripherals in one panel. The tray capsule changes color with the lowest current battery level, so you can spot a device that needs charging without opening the app.

## Build and run

On 64-bit Windows 10 or 11, open PowerShell in the project folder and run:

```powershell
.\Build.cmd
if ($LASTEXITCODE -eq 0) { .\bin\BatEye.exe }
```

The build uses the .NET Framework C# compiler and Windows Runtime metadata included with Windows. BatEye runs without installation or administrator privileges. To run an existing build, double-click `bin\BatEye.exe` in File Explorer.

Press **Ctrl + Shift + X** while BatEye is running, or click the capsule in the Windows notification area, to open the panel. If it’s tucked under the taskbar’s up arrow, you can drag it into the notification area. Press **Esc** to hide the panel. Right-click the capsule and choose **Exit** before rebuilding the tray app.

To try the interface with sample data, run:

```powershell
.\Preview.cmd
```

The preview can run alongside the tray app. Close the preview window before rebuilding it.

## Wheel shortcuts

Select **?** in the battery panel to see the wheel shortcuts. Press **Esc** to close the list and return focus to **?**.

| Hold while scrolling | Action |
| --- | --- |
| Left Shift | Adjust the default output volume by two percentage points per wheel notch |
| Alt | Adjust brightness on the built-in display |
| Alt + Shift | Open Audio output and scroll through the connected playback devices. Release either modifier to select the highlighted device and dismiss the window |

BatEye requests the native Windows indicators for volume and brightness. Brightness requires a display that exposes Windows brightness controls. The Audio output footer shows the current Windows playback device while you browse.

## FPS overlay

Click the speedometer in the panel or press **Ctrl + Shift + F** to toggle the FPS counter. It follows the active display and sits in the upper-left corner without taking focus or intercepting clicks. Use borderless or windowed mode for games. True exclusive fullscreen can cover Windows overlays.

On the Windows desktop the counter measures desktop updates. In a game or app it measures the foreground process’s frame presentations, including frames submitted between display refreshes. The counter shows `0 FPS` when a reading is unavailable or the foreground process changes.

Keep [Intel PresentMon Console 2.6.1](https://github.com/GameTechDev/PresentMon/releases/tag/v2.6.1) beside `BatEye.exe` as `PresentMon-2.6.1-x64.exe` or `PresentMon.exe`. Windows requests FPS helper permission once at startup. FPS toggles never request permission again during that session. Turning off FPS stops PresentMon and leaves the helper idle until you turn it back on. Exiting BatEye closes the helper. Declining the prompt leaves desktop measurements available.

## Supported devices

| Device | What BatEye shows |
| --- | --- |
| Laptop battery | The battery percentage reported by Windows |
| Bluetooth peripherals | Battery percentages that Windows exposes for connected devices, or that paired, connected Bluetooth LE devices report through the standard Battery Service |
| Kreo Chimera V2 | Battery level over the 2.4 GHz USB receiver (`3554:F512`). Hover over the card for the active DPI and polling rate |
| Aula F75 | Battery level and charging status read directly from the 2.4 GHz USB receiver (`3554:FA09`) |
| OnePlus Nord Buds 3r | Separate left and right levels when the earbuds report them, with the Windows battery level shown until the first individual reading |
| Kreo Surge Ultra | Battery level in USB and Bluetooth modes. Keep Windows Bluetooth enabled in both modes so BatEye can read the controller’s companion connection |

The Chimera V2 reports voltage. BatEye uses the model’s calibration to convert it to a percentage. The Kreo desktop app smooths its readings over time, so the two displays can temporarily differ. The Surge Ultra reports battery in steps of 25%, 50%, 75%, and 100%. It may buzz when the companion connection opens.

## Battery colors and alerts

Each device percentage is colored by its own level, including separate left and right earbud readings. The tray capsule uses the lowest current level.

Hover over the tray capsule to see the single lowest battery percentage and the device reporting it. A cached minimum is marked “last known.”

| Battery level | Color |
| --- | --- |
| Above 50% | Blue |
| 30–50% | Yellow |
| Below 30% | Red |

The tray capsule is gray when there are no current readings.

A current reading below 30% also adds a red button to the Windows taskbar. Click it to open the panel. The button disappears when no current reading is below 30%.

BatEye scans every 60 seconds while it’s running and checks newly connected supported devices sooner. If a device temporarily misses a read, its card keeps the last known value and animates the bar while waiting for a fresh reading. Last known values are excluded from alerts. A dash means a level has yet to be reported.

Hover over a device card to see its estimated time remaining. A glowing bolt in the card color indicates charging. Estimates marked `~` use a starting assumption, and BatEye replaces them once it has measured the charge or discharge rate. Each earbud learns its own rates, and hovering over the earbuds card shows both times. BatEye keeps learned rates while the tray app is running.

When a battery reading is missed, the card keeps showing the previous time estimate. The estimate area stays blank until the first estimate is available.

## Project structure

- [Program.cs](Program.cs) contains the WinForms tray app, battery panel, and polling schedule.
- [BatteryEstimates.cs](BatteryEstimates.cs) tracks per-device battery changes and estimates discharge and charging times.
- [Devices.cs](Devices.cs) discovers devices and reads battery data through Windows APIs and the Chimera V2 USB receiver.
- [NordBudsBattery.cs](NordBudsBattery.cs) reads individual earbud levels.
- [SurgeUltra.cs](SurgeUltra.cs) and [SurgeBatteryLink.cs](SurgeBatteryLink.cs) handle controller detection and the Bluetooth companion connection.

### Inspect a battery scan

Run a one-time scan from PowerShell to see the device names, connections, levels, and statuses that BatEye detects:

```powershell
$scan = Join-Path $env:TEMP ('BatEyeScan-' + [guid]::NewGuid() + '.txt')
$exe = (Resolve-Path -LiteralPath '.\bin\BatEye.exe').Path
Start-Process -FilePath $exe -ArgumentList '--scan' -RedirectStandardOutput $scan -Wait -ErrorAction Stop
Get-Content -LiteralPath $scan
```
