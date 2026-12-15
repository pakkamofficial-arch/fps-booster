# APZZ ULTIMATE — Complete Pre-Cleanup Project Audit Report

**Audit Timestamp**: 2026-12-14 21:35 (+05:30)  
**Target Root**: `C:\Users\acer\Desktop\FPS BOOSTER\APZZUltimate`

## 1. Baseline Totals (Before Cleanup)

| Metric | Value |
|---|---|
| Total Project Size | **556.51 MB** (`583,544,313` bytes) |
| Total Folders | **647** |
| Total Files | **2,258** |

## 2. Folder Breakdown

| Folder | Files | Size (MB) | Primary Contents & Recommendation |
|---|---:|---:|---|
| `src/` | 1,323 | 253.55 | Source code is ~0.68 MB; ~252.8 MB is `bin/` and `obj/` build caches (`win-x64` self-contained single-file intermediates such as `singlefilehost.exe`, `coreclr.dll`, `PresentationFramework.dll`). **Clean `bin/` and `obj/`**. |
| `release/` | 10 | 196.05 | Contains stale duplicate releases: `CustomerPackage\APZZUltimate\APZZUltimate.exe` (62.32 MB), `CustomerPackage\APZZUltimate\APZZUltimate.rar` (55.70 MB), `AdminConsoleCentral\APZZAdminConsole.exe` (60.24 MB), stale `AdminConsole\APZZAdminConsole.exe` (3.59 MB), alongside `APZZUltimate.rar` (3.02 MB). **Restructure to clean `release\Admin\`, `release\Customer\`, and `release\APZZUltimate.rar`**. |
| `tests/` | 274 | 104.15 | Unit & Integration test projects (~0.11 MB source); ~104.0 MB is `bin/` & `obj/` outputs. **Clean `bin/` and `obj/`, run final tests before stripping build caches if requested, or keep clean Release outputs**. |
| `server/` | 623 | 2.70 | Express + `node:sqlite` Central Licensing API (`node_modules/` accounts for ~2.63 MB). **Preserve intact**. |
| `docs/` | 12 | 0.03 | Markdown guides/reports (`26.6 KB`). Trim obsolete intermediate docs if superseded while retaining key setup, deployment, schema & testing reports. |
| `scripts/` | 9 | 0.01 | PowerShell build/test/packaging scripts + Inno Setup script (`15.1 KB`). Keep essential build/release/packaging scripts; remove redundant/obsolete `release-docs/` duplicates. |
| `assets/` | 2 | <0.01 | `assets\apzz.ico` (`1,693` B — exact duplicate of `src\APZZ.Desktop\Assets\apzz.ico`) and `assets\apzz-logo.png` (`1,671` B, unused). **Safe to remove after verifying zero references**. |

## 3. Largest & Duplicate Files Identified

- `release\CustomerPackage\APZZUltimate\APZZUltimate.exe` (`65,345,232` bytes) — old self-contained customer binary (duplicate/obsolete)
- `release\AdminConsoleCentral\APZZAdminConsole.exe` (`63,162,162` bytes) — self-contained Admin Console (can publish framework-dependent to ~4 MB or keep standalone under `release\Admin\`)
- `release\CustomerPackage\APZZUltimate\APZZUltimate.rar` (`58,408,942` bytes) — old self-contained RAR
- `src\APZZ.AdminConsole\bin\...\*.dll` & `src\APZZ.Desktop\obj\...\singlefilehost.exe` — transient build caches
- `assets\apzz.ico` — exact byte-for-byte duplicate of embedded `src\APZZ.Desktop\Assets\apzz.ico`

## 4. Dependency & Unused File Verification Plan

1. Verify zero references to root `assets\`.
2. Verify offline NuGet restore (`dotnet restore --source C:\Users\acer\.nuget\packages`) so `bin/` and `obj/` can be wiped safely before clean Release rebuild.
3. Restructure `release\` strictly into `release\Admin\`, `release\Customer\`, and `release\APZZUltimate.rar` (< 20 MB target, actual ~3.02 MB framework-dependent).
4. Keep ALL 9 `src/` modules and `tests/` + `server/` source files working and tested.
