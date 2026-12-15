# APZZ ULTIMATE

Standalone Windows desktop performance, Intel PresentMon FPS telemetry, MSI App Player companion, and offline five-admin licensing suite built on **.NET 10 LTS**, **C#**, **WPF + XAML**, **MVVM**, **Dependency Injection**, and **SQLite**.

## Project Layout

```
APZZUltimate/
├── APZZUltimate.sln
├── Directory.Build.props
├── src/
│   ├── APZZ.Core/            # Domain models, enums, interfaces, MVVM primitives
│   ├── APZZ.Data/            # SQLite schema, migrations, repositories
│   ├── APZZ.Infrastructure/  # Paths, file logging, Win32 system info, power plans, ACLs
│   ├── APZZ.Licensing/       # 5-Admin PBKDF2 auth, DPAPI ECDSA signing, public-key verifier
│   ├── APZZ.Monitoring/      # Real hardware sensors, Intel PresentMon FPS, MSI detection
│   ├── APZZ.Optimization/    # 3 modes, 10-step boost workflow, backup/restore, safety checks
│   └── APZZ.Desktop/         # WPF application (APZZUltimate.exe)
├── tests/
│   ├── APZZ.UnitTests/
│   └── APZZ.IntegrationTests/
├── release/                  # Standalone APZZUltimate.exe, APZZUltimate-Setup.exe, README, LICENSE, ReleaseNotes
├── docs/                     # Architecture & operational guides
└── scripts/                  # Build, test, release, and Inno Setup installer scripts
```

## Documentation

- [Architecture Overview](docs/ARCHITECTURE.md)
- [Five-Admin Setup Guide](docs/FIVE_ADMIN_SETUP_GUIDE.md)
- [Offline License Generation Guide](docs/OFFLINE_LICENSE_GUIDE.md)
- [Customer Activation Guide](docs/CUSTOMER_ACTIVATION_GUIDE.md)
- [MSI App Player Integration Guide](docs/MSI_INTEGRATION_GUIDE.md)
- [Backup & Restore Guide](docs/BACKUP_RESTORE_GUIDE.md)
- [Testing Report](docs/TESTING_REPORT.md)
- [Third-Party Licenses](docs/LICENSES.md)

## Build, Test & Release

```powershell
.\scripts\build.ps1
.\scripts\test.ps1
.\scripts\release.ps1
```
