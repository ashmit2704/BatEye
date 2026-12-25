@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "framework=%windir%\Microsoft.NET\Framework64\v4.0.30319"
set "metadata=%windir%\System32\WinMetadata"
set "runtimeFacade=%windir%\Microsoft.NET\assembly\GAC_MSIL\System.Runtime\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Runtime.dll"
set "output=bin\BatEye.exe"
if /i "%~1"=="--preview" set "output=bin\BatEye.Preview.exe"
if not exist "bin" mkdir "bin"
"%framework%\csc.exe" /nologo /optimize+ /target:winexe /out:"%output%" /win32manifest:BatEye.manifest /win32icon:BatEye.ico /r:"%runtimeFacade%" /r:"%framework%\System.Runtime.InteropServices.WindowsRuntime.dll" /r:System.Management.dll /r:"%metadata%\Windows.Foundation.winmd" /r:"%metadata%\Windows.Devices.winmd" /r:"%metadata%\Windows.Storage.winmd" Program.cs Devices.cs BatteryEstimates.cs SurgeUltra.cs SurgeBatteryLink.cs NordBudsBattery.cs VolumeShortcut.cs AudioOutputs.cs AudioOutputPanel.cs SystemBrightness.cs ShortcutsPopover.cs FpsOverlay.cs ElevatedFrameTrace.cs DesktopFrameRate.cs
set "buildResult=%errorlevel%"
popd
exit /b %buildResult%
