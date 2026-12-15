# APZZ ULTIMATE — Final Release Cleanup, Size Reduction & Verification Report

**Date**: 2026-12-14  
**Target Framework**: `.NET 10 LTS` (`10.0`), `win-x64` + Node.js `v22.23.1` (`node:sqlite` + Express)

## 1. Automated Build & Test Suite (`Release`)

- **Clean Release Build**: `dotnet clean -c Release` + `dotnet build APZZUltimate.sln -c Release --no-restore -p:UseSharedCompilation=false -m:1`
  - **Result**: `Build succeeded. 0 Warning(s), 0 Error(s)` (all 11 projects).
- **Central Licensing API (`server/`, `npm test`)**:
  - **Result**: **2 passed, 0 failed, 0 skipped**.
- **Unit Tests (`APZZ.UnitTests`)**:
  - **Result**: **29 passed, 0 failed, 0 skipped**.
- **Integration & STA WPF Verification Tests (`APZZ.IntegrationTests`)**:
  - **Result**: **24 passed, 0 failed, 0 skipped**.
  - Includes `CrossLaptopCentralLicensingTests` (Laptop A Admin key generation as `UNUSED`, Laptop B 5-letter key activation & DPAPI persistence, Laptop C `DEVICE_ALREADY_BOUND` rejection, invalid/tampered/revoked diagnostics, bounded offline grace) and `WpfBamlAndWindowVerificationTests`.

## 2. Customer Size Optimization & Package Contents

- **Publishing Mode**: Framework-dependent single-file (`-r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=false -p:DebugType=none -p:DebugSymbols=false -p:SatelliteResourceLanguages=en`) paired with solid WinRAR `-m5 -s`.
- **Size Reduction**: Reduced `APZZUltimate.rar` from **55.69 MB (`58,397,310` bytes)** down to **3.02 MB (`3,169,079` bytes)** (**94.6% smaller**), while keeping every customer feature intact and zero console windows (`PE_Subsystem=2` Windows GUI + `CreateNoWindow=true` on all child tools).
- **Required Runtime on Customer PC**: **Microsoft .NET 10 Desktop Runtime (x64)**.
- **Verified RAR Contents** (`release\APZZUltimate.rar`, 4 files total, uncompressed `8,552,555` bytes):
  - `APZZUltimate.exe` (**`8,550,853` bytes**)
  - `apzz-client.json` (**`104` bytes**)
  - `trusted-authority.pub.pem` (**`178` bytes**)
  - `README.txt` (**`1,420` bytes**)
- **Confirmed Excluded from RAR**: `APZZAdminConsole.exe`, SQLite `.db` files, private signing keys, admin API tokens, `.pdb` symbols, XML docs, test binaries, non-English satellite resource DLLs, and build caches.

## 3. Extracted Launch & Subsystem Verification

- Extracted `release\APZZUltimate.rar` to a temporary directory (`4` files):
  - Verified `PE_Subsystem=2` (Windows GUI application, zero console allocation).
  - Launched extracted `APZZUltimate.exe` -> `Running=True HasWindow=True Title=APZZ ULTIMATE`.
- Updated Admin Console remains separate at `release\AdminConsoleCentral\APZZAdminConsole.exe` (`63,162,162` bytes).

## 4. Cloud Deployment Note

- End-to-end cross-laptop testing ran locally against `node src/server.js` (`127.0.0.1`). Before sending `APZZUltimate.rar` to customers across external networks, deploy `server/` using `docs/SERVER_DEPLOYMENT_GUIDE.md` and run `scripts/package-customer-rar.ps1 -ServerUrl https://your-live-domain.com`.
