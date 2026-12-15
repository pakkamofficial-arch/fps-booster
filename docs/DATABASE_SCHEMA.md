# APZZ ULTIMATE — SQLite Database Schema

Location: `%LocalAppData%\APZZUltimate\apzz.db` (WAL mode, user-only NTFS ACL protected).  
Managed by versioned transactional migrations in [SqliteDatabaseInitializer.cs](file:///c:/Users/acer/Desktop/FPS%20BOOSTER/APZZUltimate/src/APZZ.Data/SqliteDatabaseInitializer.cs).

## Tables

1. **`SchemaMigrations`**: `Version INTEGER PRIMARY KEY`, `Name TEXT`, `AppliedAtUtc TEXT`
2. **`Administrators`**: `Id`, `Username` (UNIQUE NOCASE), `PasswordHash` (PBKDF2-SHA256 310k), `Salt` (32-byte), `Role`, `Permissions`, `IsActive`, `FailedLoginCount`, `CreatedAtUtc`, `LastLoginAtUtc`
3. **`Licenses`**: `Id`, `LicenseId`, `LicenseKey`, `Status`, `SubscriptionType`, `Edition`, `MachineFingerprint`, `LicenseeName`, `IssuedByAdminId`, `SignedDocumentJson`, `ActivatedAtUtc`, `ExpiresAtUtc`
4. **`DeviceActivations`**: `Id`, `LicenseId`, `DeviceFingerprint`, `ActivatedAtUtc`, `LastValidatedUtc`, `LastObservedUtc`, `Status`, `ValidationMessage`
5. **`IssuedLicenses`**: `Id`, `LicenseId` (UNIQUE), `LicenseKey`, `CustomerIdentifier`, `DeviceFingerprint`, `IssuedAtUtc`, `ExpiresAtUtc`, `SubscriptionType`, `Status`, `IssuedByAdminId`, `SignedDocumentJson`, `UpdatedAtUtc`
6. **`RevocationList`**: `LicenseId PRIMARY KEY`, `Reason`, `RevokedBy`, `RevokedAtUtc`
7. **`AuditLogs`**: `Id`, `Category`, `Actor`, `Action`, `Severity`, `Details`, `TimestampUtc`
8. **`OptimizationHistory`**: `Id`, `Mode`, `ActionType`, `Status`, `Summary`, `DetailsJson`, `StartedAtUtc`, `CompletedAtUtc`
9. **`BackupHistory`**: `Id`, `Name`, `TriggerType`, `SnapshotJson`, `FilePath`, `CreatedAtUtc`, `IsRestored`, `RestoredAtUtc`
10. **`ApplicationSettings`**: `Key PRIMARY KEY`, `Value`, `UpdatedAtUtc` (also stores monotonic `__SystemClockWatermarkUtc` for rollback detection)
11. **`OptimizationProfiles`**: `Mode PRIMARY KEY`, `PrioritizeMsiProcess`, `SetHighPerformancePowerPlan`, `TrimBackgroundWorkingSets`, `DisableBackgroundThrottling`, `OptimizeNetworkLatency`, `PowerPlanPreference`, `UpdatedAtUtc`
