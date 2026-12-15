# APZZ ULTIMATE — Foundation Architecture (Prompt 1)

## Solution Layout

- **APZZ.Core**: Pure .NET 10 domain models, enums, interfaces, and MVVM primitives (`ObservableObject`, `RelayCommand`, `AsyncRelayCommand`).
- **APZZ.Data**: `Microsoft.Data.Sqlite` persistence with WAL mode, schema initialization, default optimization profiles, and seeded workstation administrator.
- **APZZ.Infrastructure**: Local filesystem paths (`%LocalAppData%\APZZUltimate`), rolling file logger (`FileLoggerProvider`), Win32 memory/system info, Windows power plan service, startup registry helper, session & navigation state.
- **APZZ.Licensing**: Offline SHA-256 checksum product key validation, 14-day offline evaluation support, and local PBKDF2-SHA256 user authentication.
- **APZZ.Monitoring**:
  - `WindowsHardwareTelemetryService`: Real CPU (`GetSystemTimes`), RAM (`GlobalMemoryStatusEx`), GPU Engine counters + optional `nvml.dll` GPU temperature/utilization, optional WMI `MSAcpi_ThermalZoneTemperature` CPU temperature, top process telemetry.
  - `FpsTelemetryProvider`: Strict honest provider returning `null` ("Unavailable") unless an active frame telemetry hook is attached.
  - `MsiDetectionService`: Non-invasive dynamic enumeration of MSI App Player processes, executable paths, visible window titles, registry/folder discovery, and Free Fire activity checks.
- **APZZ.Optimization**: Safe pre-boost snapshot capture, reversible baseline boost & restore engine, and Safety Center diagnostics.
- **APZZ.Desktop**: .NET 10 WPF shell with Dark Emerald theme, custom chrome, navigation rail, and 11 operational MVVM views.
