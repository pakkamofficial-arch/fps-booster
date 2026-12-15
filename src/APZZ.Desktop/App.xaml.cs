using System.Windows;
using APZZ.Core.Interfaces;
using APZZ.Data;
using APZZ.Data.Repositories;
using APZZ.Desktop.Services;
using APZZ.Desktop.ViewModels;
using APZZ.Infrastructure.Logging;
using APZZ.Infrastructure.Services;
using APZZ.Licensing;
using APZZ.Monitoring;
using APZZ.Optimization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace APZZ.Desktop;

public partial class App : Application
{
    private ServiceProvider? _serviceProvider;
    private ICentralErrorHandler? _errorHandler;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider();
        _errorHandler = _serviceProvider.GetRequiredService<ICentralErrorHandler>();

        RegisterCentralExceptionHandlers();

        var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        var mainVm = _serviceProvider.GetRequiredService<MainViewModel>();
        mainWindow.DataContext = mainVm;
        mainWindow.Show();

        await mainVm.InitializeAsync();
    }

    private void RegisterCentralExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            _errorHandler?.HandleException(
                args.Exception,
                "APZZ.Desktop.Dispatcher",
                isFatal: false,
                notifyUser: (title, msg) => MessageBox.Show(msg, title, MessageBoxButton.OK, MessageBoxImage.Warning));
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                if (args.IsTerminating)
                {
                    try { _serviceProvider?.GetService<MainViewModel>()?.RestoreTemporarySettingsOnShutdown(); } catch { }
                }

                _errorHandler?.HandleException(
                    ex,
                    "APZZ.Desktop.AppDomain",
                    isFatal: args.IsTerminating,
                    notifyUser: args.IsTerminating
                        ? (title, msg) => MessageBox.Show(msg, title, MessageBoxButton.OK, MessageBoxImage.Error)
                        : null);
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            args.SetObserved();
            _errorHandler?.HandleException(args.Exception, "APZZ.Desktop.TaskScheduler", isFatal: false);
        };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_serviceProvider is not null)
        {
            var mainVm = _serviceProvider.GetService<MainViewModel>();
            mainVm?.RestoreTemporarySettingsOnShutdown();
            mainVm?.Dispose();
            _serviceProvider.Dispose();
        }
        base.OnExit(e);
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        var pathProvider = new AppPathProvider();
        services.AddSingleton<IAppPathProvider>(pathProvider);

        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.SetMinimumLevel(LogLevel.Information);
            builder.AddProvider(new FileLoggerProvider(pathProvider, LogLevel.Information));
        });

        // Data layer (local JSON persistence + DPAPI sealed cache; central licensing via PostgreSQL API)
        services.AddSingleton<LocalJsonStore>();
        services.AddSingleton<IDatabaseInitializer, LocalDataInitializer>();
        services.AddSingleton<ISettingsRepository, SettingsRepository>();
        services.AddSingleton<ILicenseRepository, LicenseRepository>();
        services.AddSingleton<IIssuedLicenseRepository, IssuedLicenseRepository>();
        services.AddSingleton<IDeviceActivationRepository, DeviceActivationRepository>();
        services.AddSingleton<IUserRepository, UserRepository>();
        services.AddSingleton<IOptimizationRepository, OptimizationRepository>();
        services.AddSingleton<IBackupRepository, BackupRepository>();
        services.AddSingleton<IAuditRepository, AuditRepository>();

        // Infrastructure
        services.AddSingleton<ISystemInfoService, SystemInfoService>();
        services.AddSingleton<ICentralErrorHandler, CentralErrorNotificationService>();
        services.AddSingleton<IPowerPlanService, PowerPlanService>();
        services.AddSingleton<IStartupService, StartupService>();
        services.AddSingleton<IAppSessionService, AppSessionService>();
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<ISoundNotificationService, SoundNotificationService>();

        // Customer Public-Key Verification + Central HTTPS API client (zero admin signing/private-key/admin-token in customer EXE)
        services.AddSingleton<ISecureLicenseKeyStore, DpapiLicenseKeyStore>();
        services.AddSingleton<ICustomerLicenseVerifier, CustomerLicenseVerifier>();
        services.AddSingleton<ILicenseService, CentralCustomerLicenseService>();

        // Hardware Monitoring & Safe Optimization
        services.AddSingleton<IFpsTelemetryProvider, FpsTelemetryProvider>();
        services.AddSingleton<IHardwareTelemetryService, WindowsHardwareTelemetryService>();
        services.AddSingleton<IMsiDetectionService, MsiDetectionService>();
        services.AddSingleton<IBackupRestoreService, BackupRestoreService>();
        services.AddSingleton<IOptimizationService, OptimizationService>();
        services.AddSingleton<ISafetyDiagnosticsService, SafetyDiagnosticsService>();

        // Customer ViewModels
        services.AddSingleton<LicenseActivationViewModel>();
        services.AddSingleton<HomeDashboardViewModel>();
        services.AddSingleton<OptimizationCenterViewModel>();
        services.AddSingleton<PerformanceMonitorViewModel>();
        services.AddSingleton<MsiIntegrationViewModel>();
        services.AddSingleton<SafetyCenterViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<MainViewModel>();

        // Shell Window
        services.AddSingleton<MainWindow>();
    }
}
