APZZ ULTIMATE v1.0.0 — Windows x64 Release
===========================================

OVERVIEW
--------
APZZ ULTIMATE is a Windows x64 (.NET 10 LTS, WPF) hardware telemetry,
Intel PresentMon FPS monitoring, non-invasive MSI App Player companion, and
safe system optimization suite.

REQUIREMENTS & RUNTIME
----------------------
- Windows 10 (1809+) or Windows 11 (x64)
- Microsoft .NET 10 Windows Desktop Runtime (x64):
  * APZZUltimate-Setup.exe automatically checks if .NET 10 Desktop Runtime
    is installed and downloads/installs the official Microsoft runtime
    (https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe) if missing.
- Optional: Intel PresentMon Console (presentmon.exe) for live FPS capture.
- Optional: Administrator privileges for ACPI CPU thermal zones & ETW capture.

INSTALLATION
------------
Option A (Recommended):
  Run APZZUltimate-Setup.exe. It installs APZZUltimate.exe, ensures .NET 10
  Desktop Runtime is present, creates Desktop & Start Menu shortcuts, and
  preserves your existing data in %LocalAppData%\APZZUltimate\.

Option B (Portable / Direct EXE):
  Ensure Microsoft .NET 10 Desktop Runtime (x64) is installed, then run
  APZZUltimate.exe directly.

DATA & LOGS
-----------
Local SQLite database, backups, exports, and logs are stored in:
  %LocalAppData%\APZZUltimate\

Uninstalling the application preserves your %LocalAppData%\APZZUltimate\ data.
