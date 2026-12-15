using System.Windows;
using System.Windows.Threading;
using APZZ.AdminConsole;
using APZZ.Core.Interfaces;
using APZZ.Data;
using APZZ.Data.Repositories;
using APZZ.Desktop.Services;
using APZZ.Desktop.ViewModels;
using APZZ.Desktop.Views;
using APZZ.Infrastructure.Services;
using APZZ.Licensing;
using APZZ.Licensing.Admin;
using APZZ.Monitoring;
using APZZ.Optimization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace APZZ.IntegrationTests;

public sealed class WpfBamlAndWindowVerificationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"apzz-wpfbaml-{Guid.NewGuid():N}");

    [Fact]
    public void AllDesktopViews_BoundToRealViewModels_AndAdminWindow_RenderWithZeroDispatcherErrors()
    {
        var exceptions = new List<Exception>();
        var sta = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                }

                var app = Application.Current!;
                void OnDispatcherError(object s, DispatcherUnhandledExceptionEventArgs args)
                {
                    exceptions.Add(args.Exception);
                    args.Handled = true;
                }

                app.DispatcherUnhandledException += OnDispatcherError;

                try
                {
                    var pathProvider = new AppPathProvider(_tempDir);
                    var services = new ServiceCollection();
                    services.AddSingleton<IAppPathProvider>(pathProvider);
                    services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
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
                    services.AddSingleton<ISystemInfoService, SystemInfoService>();
                    services.AddSingleton<IPowerPlanService, PowerPlanService>();
                    services.AddSingleton<IStartupService, StartupService>();
                    services.AddSingleton<IAppSessionService, AppSessionService>();
                    services.AddSingleton<INavigationService, NavigationService>();
                    services.AddSingleton<ISoundNotificationService, SoundNotificationService>();
                    services.AddSingleton<ISecureLicenseKeyStore, DpapiLicenseKeyStore>();
                    services.AddSingleton<ICustomerLicenseVerifier, CustomerLicenseVerifier>();
                    services.AddSingleton<ILicenseService, OfflineLicenseService>();
                    services.AddSingleton<IFpsTelemetryProvider, FpsTelemetryProvider>();
                    services.AddSingleton<IHardwareTelemetryService, WindowsHardwareTelemetryService>();
                    services.AddSingleton<IMsiDetectionService, MsiDetectionService>();
                    services.AddSingleton<IBackupRestoreService, BackupRestoreService>();
                    services.AddSingleton<IOptimizationService, OptimizationService>();
                    services.AddSingleton<ISafetyDiagnosticsService, SafetyDiagnosticsService>();
                    services.AddSingleton<LicenseActivationViewModel>();
                    services.AddSingleton<HomeDashboardViewModel>();
                    services.AddSingleton<OptimizationCenterViewModel>();
                    services.AddSingleton<PerformanceMonitorViewModel>();
                    services.AddSingleton<MsiIntegrationViewModel>();
                    services.AddSingleton<SafetyCenterViewModel>();
                    services.AddSingleton<SettingsViewModel>();
                    services.AddSingleton<MainViewModel>();

                    services.AddSingleton<ISecureAdminCredentialStore, DpapiAdminCredentialStore>();
                    services.AddSingleton<IAdminSigningService, AdminSigningService>();
                    services.AddSingleton<IAdminLicensingService, AdminLicensingService>();
                    services.AddSingleton<IAuthenticationService, LocalAuthenticationService>();
                    services.AddSingleton<AdminConsoleViewModel>();

                    using var sp = services.BuildServiceProvider();
                    sp.GetRequiredService<IDatabaseInitializer>().InitializeAsync().GetAwaiter().GetResult();

                    // Load APZZ.Desktop resources and instantiate all 7 views + MainWindow with live ViewModels
                    app.Resources.MergedDictionaries.Clear();
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/APZZUltimate;component/Theme/DarkPalette.xaml", UriKind.Absolute)
                    });
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/APZZUltimate;component/Theme/DarkEmeraldTheme.xaml", UriKind.Absolute)
                    });
                    app.Resources["BoolToVis"] = new APZZ.Desktop.Converters.BoolToVisibilityConverter();
                    app.Resources["InvBoolToVis"] = new APZZ.Desktop.Converters.BoolToVisibilityConverter { Invert = true };
                    app.Resources["InvBool"] = new APZZ.Desktop.Converters.InverseBoolConverter();
                    app.Resources["EnumMatch"] = new APZZ.Desktop.Converters.EnumMatchConverter();
                    app.Resources["NullEmptyToVis"] = new APZZ.Desktop.Converters.NullOrEmptyToVisibilityConverter();
                    app.Resources["StatusToBrush"] = new APZZ.Desktop.Converters.StatusToBrushConverter();

                    var viewsAndVms = new (FrameworkElement View, object Vm)[]
                    {
                        (new LicenseActivationView(), sp.GetRequiredService<LicenseActivationViewModel>()),
                        (new HomeDashboardView(), sp.GetRequiredService<HomeDashboardViewModel>()),
                        (new OptimizationCenterView(), sp.GetRequiredService<OptimizationCenterViewModel>()),
                        (new PerformanceMonitorView(), sp.GetRequiredService<PerformanceMonitorViewModel>()),
                        (new MsiIntegrationView(), sp.GetRequiredService<MsiIntegrationViewModel>()),
                        (new SafetyCenterView(), sp.GetRequiredService<SafetyCenterViewModel>()),
                        (new SettingsView(), sp.GetRequiredService<SettingsViewModel>()),
                        (new APZZ.Desktop.MainWindow(), sp.GetRequiredService<MainViewModel>())
                    };

                    foreach (var (view, vm) in viewsAndVms)
                    {
                        view.DataContext = vm;
                        view.ApplyTemplate();
                        view.Measure(new Size(1280, 800));
                        view.Arrange(new Rect(0, 0, 1280, 800));
                        view.UpdateLayout();
                        FlushDispatcher();
                    }

                    // Dynamic Light theme switch
                    app.Resources.MergedDictionaries[0] = new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/APZZUltimate;component/Theme/LightPalette.xaml", UriKind.Absolute)
                    };
                    foreach (var (view, _) in viewsAndVms)
                    {
                        view.UpdateLayout();
                        FlushDispatcher();
                    }

                    // Load AdminConsole Dark + Light dictionaries and bind AdminConsoleViewModel
                    app.Resources.MergedDictionaries.Clear();
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/APZZAdminConsole;component/DarkPalette.xaml", UriKind.Absolute)
                    });
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/APZZAdminConsole;component/DarkTheme.xaml", UriKind.Absolute)
                    });
                    app.Resources["BoolToVis"] = new System.Windows.Controls.BooleanToVisibilityConverter();

                    var adminVm = sp.GetRequiredService<AdminConsoleViewModel>();
                    adminVm.InitializeAsync().GetAwaiter().GetResult();
                    var adminWindow = new APZZ.AdminConsole.MainWindow { DataContext = adminVm };
                    adminWindow.ApplyTemplate();
                    adminWindow.Measure(new Size(1260, 820));
                    adminWindow.Arrange(new Rect(0, 0, 1260, 820));
                    adminWindow.UpdateLayout();
                    FlushDispatcher();

                    app.Resources.MergedDictionaries[0] = new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/APZZAdminConsole;component/LightPalette.xaml", UriKind.Absolute)
                    };
                    adminWindow.UpdateLayout();
                    FlushDispatcher();

                    sp.GetRequiredService<MainViewModel>().Dispose();
                }
                finally
                {
                    app.DispatcherUnhandledException -= OnDispatcherError;
                }
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        });

        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();

        Assert.Empty(exceptions);
    }

    private static void FlushDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new DispatcherOperationCallback(_ =>
        {
            frame.Continue = false;
            return null;
        }), null);
        Dispatcher.PushFrame(frame);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }
}
