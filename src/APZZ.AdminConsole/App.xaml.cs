using System.Windows;
using APZZ.Core.Interfaces;
using APZZ.Data;
using APZZ.Data.Repositories;
using APZZ.Infrastructure.Logging;
using APZZ.Infrastructure.Services;
using APZZ.Licensing;
using APZZ.Licensing.Admin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace APZZ.AdminConsole;

public partial class App : Application
{
    private ServiceProvider? _sp;
    private ICentralErrorHandler? _errorHandler;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var services = new ServiceCollection();
        var pathProvider = new AppPathProvider();
        services.AddSingleton<IAppPathProvider>(pathProvider);
        services.AddLogging(b =>
        {
            b.ClearProviders();
            b.AddProvider(new FileLoggerProvider(pathProvider, LogLevel.Information));
        });

        services.AddSingleton<ICentralErrorHandler, CentralErrorNotificationService>();
        services.AddSingleton<LocalJsonStore>();
        services.AddSingleton<IDatabaseInitializer, LocalDataInitializer>();
        services.AddSingleton<IUserRepository, UserRepository>();
        services.AddSingleton<IIssuedLicenseRepository, IssuedLicenseRepository>();
        services.AddSingleton<IAuditRepository, AuditRepository>();
        services.AddSingleton<ISettingsRepository, SettingsRepository>();
        services.AddSingleton<ISecureAdminCredentialStore, DpapiAdminCredentialStore>();
        services.AddSingleton<IAdminSigningService, AdminSigningService>();
        services.AddSingleton<IAdminCentralServerConfigStore, AdminCentralServerConfigStore>();
        services.AddSingleton<AdminApiSessionContext>();
        services.AddSingleton<AdminLicensingService>();
        services.AddSingleton<CentralAdminLicensingService>(sp => new CentralAdminLicensingService(
            sp.GetRequiredService<IIssuedLicenseRepository>(),
            sp.GetRequiredService<IAuditRepository>(),
            sp.GetRequiredService<IAdminCentralServerConfigStore>(),
            sp.GetRequiredService<AdminLicensingService>(),
            sp.GetRequiredService<ILogger<CentralAdminLicensingService>>(),
            httpClient: null,
            sessionContext: sp.GetRequiredService<AdminApiSessionContext>()));
        services.AddSingleton<IAdminLicensingService>(sp => sp.GetRequiredService<CentralAdminLicensingService>());
        services.AddSingleton<ICentralAdminSyncService>(sp => sp.GetRequiredService<CentralAdminLicensingService>());
        services.AddSingleton<LocalAuthenticationService>();
        services.AddSingleton<CentralAdminAuthService>();
        services.AddSingleton<IAuthenticationService>(sp => sp.GetRequiredService<CentralAdminAuthService>());
        services.AddSingleton<AdminConsoleViewModel>();
        services.AddSingleton<MainWindow>();

        _sp = services.BuildServiceProvider();
        _errorHandler = _sp.GetRequiredService<ICentralErrorHandler>();

        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            _errorHandler?.HandleException(
                args.Exception,
                "APZZ.AdminConsole.Dispatcher",
                isFatal: false,
                notifyUser: (title, msg) => MessageBox.Show(msg, title, MessageBoxButton.OK, MessageBoxImage.Warning));
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                _errorHandler?.HandleException(ex, "APZZ.AdminConsole.AppDomain", isFatal: args.IsTerminating);
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            args.SetObserved();
            _errorHandler?.HandleException(args.Exception, "APZZ.AdminConsole.TaskScheduler", isFatal: false);
        };

        var win = _sp.GetRequiredService<MainWindow>();
        var vm = _sp.GetRequiredService<AdminConsoleViewModel>();
        win.DataContext = vm;
        win.Show();
        await vm.InitializeAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _sp?.Dispose();
        base.OnExit(e);
    }
}
