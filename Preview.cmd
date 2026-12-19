@echo off
setlocal
call "%~dp0Build.cmd" --preview
if errorlevel 1 (
    echo Close any open BatEye Preview window before rebuilding.
    exit /b 1
)
start "" "%~dp0bin\BatEye.Preview.exe" --preview
