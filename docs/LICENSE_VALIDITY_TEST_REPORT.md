# APZZ ULTIMATE — License Validity & Build Verification Report

**Build Configuration**: `Release` (`net10.0` / `net10.0-windows`, `.NET 10.0.405`)  
**Build Result**: `Build succeeded. 0 Error(s)` across all 11 solution projects.

## Automated Test Suite Results (`Release`)

- **`APZZ.UnitTests`**: **15 passed, 0 failed, 0 skipped**
  - `SubscriptionValidityCalculator_CalculatesExactUtcDays` (`Days30`, `Days90`, `Days180`, `Days365`) — verified strict UTC boundary (`1s` before expiry = valid, exact `ExpiresAtUtc` = expired, `1s` after = expired).
  - `SubscriptionValidityCalculator_HandlesLifetimeAndCustomExpiry` — verified `Lifetime` (`ExpiresAtUtc = null`) never expires (+50 years check) and `Custom` rejects past timestamps.
  - `Pbkdf2PasswordHashing_HashesAndVerifies_Correctly`, `PresentMonProvider` CSV & 1% low FPS tests, `SafeSystemHygiene` path exclusion tests, `TelemetryMetric` `N/A` tests, `MsiDetectionService` tests, and MVVM tests.
- **`APZZ.IntegrationTests`**: **12 passed, 0 failed, 0 skipped**
  - `OfflineSignedLicenseWorkflow_ValidatesValid_AndRejectsMismatchExpiredTamperedRevokedRollback`:
    - Valid `Days365` offline signed activation (`APZZ-ADMIN-01` ECDSA P-256 -> `CustomerLicenseVerifier` public key).
    - **Clock rollback detection**: rolling system UTC back by 2 hours fails with `LicenseStatus.ClockRollbackDetected`.
    - **Tampered license**: altering customer identifier fails with `LicenseStatus.InvalidSignature`.
    - **Device mismatch**: license bound to another device fails with `LicenseStatus.DeviceMismatch` and enables Controlled Recovery.
    - **Expired license**: past `ExpiresAtUtc` fails with `LicenseStatus.Expired`.
    - **Lifetime license**: verified valid +25 years into the future.
    - **Revoked license**: updated revocation status fails with `LicenseStatus.Revoked`.
  - `FiveAdminsProvisioning_RejectsSharedPasswords_AndLogsFailedAndUnauthorizedAttempts`:
    - Verified `APZZ-ADMIN-01`..`05`, shared password rejection, wrong password rejection + `FailedLoginCount`, and `APZZ-ADMIN-05` unauthorized license/password block + audit log.
  - `LegacyDatabaseMigration_MigratesAllTablesAndRows_AndPassesSchemaValidation`:
    - Verified legacy v1 tables (`Users`, `AppSettings`, `OptimizationRuns`, `RestoreBackups`) migrate transactionally to `Administrators`, `ApplicationSettings`, `OptimizationHistory`, `BackupHistory` and pass `ValidateSchemaAsync()`.
  - `CustomerVerifier_DefaultEmbeddedKey_IsValidAsn1Spki_WithoutAdminVault`:
    - Verified clean offline startup without internet or `AdminVault` using embedded SPKI public key.
  - `CustomerDesktopProject_DoesNotExposeLicenseManagementOrMoreNav_AndHasNoAdminSigningReference`:
    - Verified `MainWindow.xaml` contains only the 6 required customer pages and `APZZ.Desktop` has zero references to `APZZ.Licensing.Admin` or signing services.

## Live Published Executable Verification

- **Customer EXE**: `C:\Users\acer\Desktop\FPS BOOSTER\APZZUltimate\release\APZZUltimate.exe` (`68,538,835` bytes) — `CustomerEXE_Alive: True | PID: 13676 | HasWindow: True`.
- **Isolated Admin Console EXE**: `C:\Users\acer\Desktop\FPS BOOSTER\APZZUltimate\release\APZZAdminConsole.exe` (`66,391,812` bytes) — `AdminConsoleEXE_Alive: True | PID: 18396 | HasWindow: True`.
- **Customer Windows Installer**: `C:\Users\acer\Desktop\FPS BOOSTER\APZZUltimate\release\APZZUltimate-Setup.exe` (`63,144,329` bytes) — `InstallerExitCode: 0`, Desktop shortcut verified, installed `APZZUltimate.exe` launched (`PID: 14132 | HasWindow: True`).
