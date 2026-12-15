using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using APZZ.Core.Mvvm;
using APZZ.Licensing.Admin;
using Microsoft.Win32;

namespace APZZ.AdminConsole;

public enum AdminConsolePage
{
    Dashboard,
    GenerateLicense,
    ManageLicenses,
    LicenseDetails,
    AdminAccounts,
    ActivityHistory,
    Settings
}

public sealed record ValidityChoice(SubscriptionType Type, string Label, string Subtitle);

public sealed class AdminConsoleViewModel : ObservableObject
{
    private readonly IDatabaseInitializer _dbInit;
    private readonly IAuthenticationService _authService;
    private readonly IAdminLicensingService _adminLicensing;
    private readonly IAdminSigningService _signingService;
    private readonly IUserRepository _userRepo;
    private readonly IIssuedLicenseRepository _issuedRepo;
    private readonly IAuditRepository _auditRepo;
    private readonly IAppPathProvider _pathProvider;
    private readonly ISecureAdminCredentialStore? _credentialStore;
    private readonly ISettingsRepository? _settingsRepo;
    private readonly IAdminCentralServerConfigStore? _serverConfigStore;
    private readonly ICentralAdminSyncService? _centralSync;

    private UserAccount? _currentAdmin;
    private AdminConsolePage _activePage = AdminConsolePage.Dashboard;

    // Login & Remember Me
    private string _loginUsername = string.Empty;
    private string _loginPassword = string.Empty;
    private bool _rememberMe;
    private bool _autoLoginEnabled;
    private bool _hasSavedCredentials;
    private string _loginStatusMessage = string.Empty;
    private bool _loginHasError;

    // Appearance Theme, Sound & Session Expiry
    private string _selectedTheme = "Dark";
    private bool _soundEffectsEnabled = true;
    private int _sessionExpiryDays = 7;
    private AdminAutoLoginSession? _activeAutoLoginSession;
    private bool _isInitializingSettings;

    // Status Banner
    private string _statusMessage = string.Empty;
    private bool _statusHasError;

    // Dashboard Metrics
    private AdminDashboardMetrics _metrics = new();

    // Generate License
    private SubscriptionType _selectedValidity = SubscriptionType.Days30;
    private IssuedLicenseRecord? _lastGeneratedLicense;

    // Manage Licenses Filters & Revocation Confirmation
    private List<IssuedLicenseRecord> _allLicensesCache = new();
    private string _licenseSearchText = string.Empty;
    private string _selectedStatusFilter = "All";
    private string _selectedValidityFilter = "All";
    private IssuedLicenseRecord? _selectedLicense;
    private IssuedLicenseRecord? _detailsLicense;
    private IssuedLicenseRecord? _pendingRevokeLicense;
    private string _revocationReasonInput = string.Empty;

    // Admin Accounts, Permissions & Change Password
    private UserAccount? _selectedAdmin;
    private bool _permViewLicenses;
    private bool _permIssueLicense;
    private bool _permSuspendOrRevokeLicense;
    private bool _permExportImportLicense;
    private bool _permViewAuditLogs;
    private bool _permControlledRecovery;
    private bool _permManageExpiry;
    private string _currentPasswordInput = string.Empty;
    private string _newOwnPasswordInput = string.Empty;
    private string _confirmOwnPasswordInput = string.Empty;
    private string _resetPasswordInput = string.Empty;
    private string _newAdminUsername = string.Empty;
    private string _newAdminPassword = string.Empty;
    private string _newAdminConfirmPassword = string.Empty;
    private AdminRolePreset _selectedRolePreset = AdminSecurityPolicy.RolePresets[0];

    // Activity History
    private List<AuditLogEntry> _allAuditCache = new();
    private string _auditSearchText = string.Empty;

    // Central Licensing Server Configuration (DPAPI protected; never logged)
    private string _centralServerUrlInput = string.Empty;
    private string _centralAdminTokenInput = string.Empty;
    private string _centralConnectionStatusText = "Not tested";
    private bool _isCentralConnected;

    // Settings / Legacy Offline .apzzreq
    private string _legacyCustomerIdentifier = string.Empty;
    private string _legacyDeviceFingerprint = string.Empty;

    public AdminConsoleViewModel(
        IDatabaseInitializer dbInit,
        IAuthenticationService authService,
        IAdminLicensingService adminLicensing,
        IAdminSigningService signingService,
        IUserRepository userRepo,
        IIssuedLicenseRepository issuedRepo,
        IAuditRepository auditRepo,
        IAppPathProvider pathProvider,
        ISecureAdminCredentialStore? credentialStore = null,
        ISettingsRepository? settingsRepo = null,
        IAdminCentralServerConfigStore? serverConfigStore = null,
        ICentralAdminSyncService? centralSync = null)
    {
        _dbInit = dbInit;
        _authService = authService;
        _adminLicensing = adminLicensing;
        _signingService = signingService;
        _userRepo = userRepo;
        _issuedRepo = issuedRepo;
        _auditRepo = auditRepo;
        _pathProvider = pathProvider;
        _credentialStore = credentialStore;
        _settingsRepo = settingsRepo;
        _serverConfigStore = serverConfigStore;
        _centralSync = centralSync;

        LoginCommand = new AsyncRelayCommand(() => LoginAsync(false));
        LogoutCommand = new RelayCommand(Logout);
        ForgetSavedCredentialsCommand = new RelayCommand(ForgetSavedCredentials);
        RefreshCommand = new AsyncRelayCommand(RefreshAllAsync);
        NavigateCommand = new RelayCommand<string>(NavigateByName);

        SelectValidityCommand = new RelayCommand<SubscriptionType>(v => SelectedValidity = v);
        GenerateLicenseCommand = new AsyncRelayCommand(GenerateLicenseAsync);
        CopyKeyCommand = new RelayCommand<string>(CopyLicenseKey);

        OpenDetailsCommand = new RelayCommand<IssuedLicenseRecord>(OpenLicenseDetails);
        BackToManageLicensesCommand = new RelayCommand(() => ActivePage = AdminConsolePage.ManageLicenses);
        PromptRevokeCommand = new RelayCommand<IssuedLicenseRecord>(StartRevokeConfirmation);
        CancelRevokeCommand = new RelayCommand(() => { PendingRevokeLicense = null; RevocationReasonInput = string.Empty; });
        ConfirmRevokeCommand = new AsyncRelayCommand(ConfirmRevokeAsync);
        ResetDeviceBindingCommand = new AsyncRelayCommand(ResetDetailsDeviceBindingAsync);
        ExportLicenseFileCommand = new AsyncRelayCommand<IssuedLicenseRecord>(ExportSignedFileAsync);

        ChangeOwnPasswordCommand = new AsyncRelayCommand(ChangeOwnPasswordAsync);
        CreateAdditionalAdminCommand = new AsyncRelayCommand(CreateAdditionalAdminAsync);
        ResetAdminPasswordCommand = new AsyncRelayCommand(ResetAdminPasswordAsync);
        ToggleAdminActiveCommand = new AsyncRelayCommand(ToggleAdminActiveAsync);
        SaveAdminPermissionsCommand = new AsyncRelayCommand(SaveAdminPermissionsAsync);

        CreateDatabaseBackupCommand = new AsyncRelayCommand(CreateDatabaseBackupAsync);
        ExportPublicKeyCommand = new AsyncRelayCommand(ExportPublicKeyAsync);
        ImportLegacyRequestCommand = new AsyncRelayCommand(ImportLegacyRequestAsync);
        IssueLegacyBoundLicenseCommand = new AsyncRelayCommand(IssueLegacyBoundLicenseAsync);
        SaveCentralServerSettingsCommand = new AsyncRelayCommand(SaveAndTestCentralServerAsync);
        TestCentralConnectionCommand = new AsyncRelayCommand(TestCentralConnectionAsync);
    }

    public IReadOnlyList<string> ThemeOptions { get; } = ["Dark", "Light"];
    public IReadOnlyList<int> SessionExpiryOptions { get; } = [1, 7, 14, 30];

    public IReadOnlyList<ValidityChoice> ValidityChoices { get; } =
    [
        new(SubscriptionType.Days1, "1 Day", "24-hour pass"),
        new(SubscriptionType.Days30, "30 Days", "1-month access"),
        new(SubscriptionType.Days90, "90 Days", "3-month access"),
        new(SubscriptionType.Days180, "180 Days", "6-month access"),
        new(SubscriptionType.Days365, "365 Days", "1-year access"),
        new(SubscriptionType.Lifetime, "Lifetime", "No expiration")
    ];

    public IReadOnlyList<string> StatusFilterOptions { get; } = ["All", "Active", "Unused", "Expired", "Revoked"];
    public IReadOnlyList<string> ValidityFilterOptions { get; } = ["All", "1 Day", "30 Days", "90 Days", "180 Days", "365 Days", "Lifetime"];
    public IReadOnlyList<AdminRolePreset> RolePresets => AdminSecurityPolicy.RolePresets;

    public ObservableCollection<IssuedLicenseRecord> RecentGeneratedLicenses { get; } = new();
    public ObservableCollection<IssuedLicenseRecord> RecentActivatedDevices { get; } = new();
    public ObservableCollection<IssuedLicenseRecord> RecentRevokedLicenses { get; } = new();
    public ObservableCollection<AuditLogEntry> RecentActivity { get; } = new();
    public ObservableCollection<IssuedLicenseRecord> FilteredLicenses { get; } = new();
    public ObservableCollection<UserAccount> Administrators { get; } = new();
    public ObservableCollection<AuditLogEntry> FilteredAuditLogs { get; } = new();

    public UserAccount? CurrentAdmin
    {
        get => _currentAdmin;
        private set
        {
            if (SetProperty(ref _currentAdmin, value))
            {
                OnPropertyChanged(nameof(IsLoginVisible));
                OnPropertyChanged(nameof(IsShellVisible));
                OnPropertyChanged(nameof(IsPrimaryAdminSignedIn));
                OnPropertyChanged(nameof(CurrentAdminName));
                OnPropertyChanged(nameof(CurrentAdminRoleLabel));
                OnPropertyChanged(nameof(CanEditSelectedAdminPermissions));
                OnPropertyChanged(nameof(ActivityScopeNotice));
            }
        }
    }

    public AdminConsolePage ActivePage
    {
        get => _activePage;
        set
        {
            if (SetProperty(ref _activePage, value))
            {
                OnPropertyChanged(nameof(IsDashboardActive));
                OnPropertyChanged(nameof(IsGenerateActive));
                OnPropertyChanged(nameof(IsManageActive));
                OnPropertyChanged(nameof(IsDetailsActive));
                OnPropertyChanged(nameof(IsAdminsActive));
                OnPropertyChanged(nameof(IsActivityActive));
                OnPropertyChanged(nameof(IsSettingsActive));
                OnPropertyChanged(nameof(PageHeaderTitle));
            }
        }
    }

    public bool IsLoginVisible => CurrentAdmin is null;
    public bool IsShellVisible => CurrentAdmin is not null;
    public bool IsPrimaryAdminSignedIn => CurrentAdmin is { IsActive: true, IsPrimaryAdmin: true };
    public string CurrentAdminName => CurrentAdmin?.Username ?? string.Empty;
    public string CurrentAdminRoleLabel => CurrentAdmin is null
        ? string.Empty
        : CurrentAdmin.IsPrimaryAdmin ? "Primary Administrator" : "Administrator";

    public bool IsDashboardActive { get => ActivePage == AdminConsolePage.Dashboard; set { if (value) ActivePage = AdminConsolePage.Dashboard; } }
    public bool IsGenerateActive { get => ActivePage == AdminConsolePage.GenerateLicense; set { if (value) ActivePage = AdminConsolePage.GenerateLicense; } }
    public bool IsManageActive { get => ActivePage == AdminConsolePage.ManageLicenses; set { if (value) ActivePage = AdminConsolePage.ManageLicenses; } }
    public bool IsDetailsActive => ActivePage == AdminConsolePage.LicenseDetails;
    public bool IsAdminsActive { get => ActivePage == AdminConsolePage.AdminAccounts; set { if (value) ActivePage = AdminConsolePage.AdminAccounts; } }
    public bool IsActivityActive { get => ActivePage == AdminConsolePage.ActivityHistory; set { if (value) ActivePage = AdminConsolePage.ActivityHistory; } }
    public bool IsSettingsActive { get => ActivePage == AdminConsolePage.Settings; set { if (value) ActivePage = AdminConsolePage.Settings; } }

    public string PageHeaderTitle => ActivePage switch
    {
        AdminConsolePage.Dashboard => "Dashboard",
        AdminConsolePage.GenerateLicense => "Generate License",
        AdminConsolePage.ManageLicenses => "Manage Licenses",
        AdminConsolePage.LicenseDetails => "License Details",
        AdminConsolePage.AdminAccounts => "Admin Accounts",
        AdminConsolePage.ActivityHistory => "Activity History",
        AdminConsolePage.Settings => "Settings",
        _ => "APZZ Admin Console"
    };

    public string LoginUsername { get => _loginUsername; set => SetProperty(ref _loginUsername, value); }
    public string LoginPassword { get => _loginPassword; set => SetProperty(ref _loginPassword, value); }
    public bool RememberMe
    {
        get => _rememberMe;
        set
        {
            if (SetProperty(ref _rememberMe, value))
            {
                if (!value)
                {
                    _autoLoginEnabled = false;
                    OnPropertyChanged(nameof(AutoLoginEnabled));
                    _credentialStore?.ClearCredentials();
                    _activeAutoLoginSession = null;
                    HasSavedCredentials = false;
                }
                OnPropertyChanged(nameof(RememberMeStatusText));
                OnPropertyChanged(nameof(SessionStatusText));
            }
        }
    }
    public bool AutoLoginEnabled
    {
        get => _autoLoginEnabled;
        set
        {
            if (SetProperty(ref _autoLoginEnabled, value))
            {
                var existing = _credentialStore?.LoadCredentials();
                if (existing is not null && RememberMe)
                {
                    _credentialStore?.SaveCredentials(existing.Username, existing.Password, value);
                }

                if (!_isInitializingSettings)
                {
                    if (value && RememberMe && CurrentAdmin is not null && _credentialStore is not null)
                    {
                        _activeAutoLoginSession = _credentialStore.CreateAndSaveSession(CurrentAdmin, SessionExpiryDays);
                    }
                    else if (!value)
                    {
                        _credentialStore?.ClearAutoLoginSession();
                        _activeAutoLoginSession = null;
                    }
                }
                OnPropertyChanged(nameof(SessionStatusText));
            }
        }
    }
    public int SessionExpiryDays
    {
        get => _sessionExpiryDays;
        set
        {
            var clamped = Math.Clamp(value, 1, 90);
            if (SetProperty(ref _sessionExpiryDays, clamped) && AutoLoginEnabled && CurrentAdmin is not null && _credentialStore is not null)
            {
                _activeAutoLoginSession = _credentialStore.CreateAndSaveSession(CurrentAdmin, clamped);
                OnPropertyChanged(nameof(SessionStatusText));
            }
        }
    }
    public bool HasSavedCredentials { get => _hasSavedCredentials; private set => SetProperty(ref _hasSavedCredentials, value); }
    public string RememberMeStatusText => RememberMe ? "Enabled (DPAPI Protected)" : "Disabled";
    public string SessionStatusText => _activeAutoLoginSession is not null
        ? $"Auto-Login Session Active (Expires {_activeAutoLoginSession.ExpiresAtUtc.ToLocalTime():yyyy-MM-dd HH:mm})"
        : (AutoLoginEnabled ? "Auto-Login armed for next sign-in" : "Manual sign-in required on launch");

    public string LoginStatusMessage { get => _loginStatusMessage; private set => SetProperty(ref _loginStatusMessage, value); }
    public bool LoginHasError { get => _loginHasError; private set => SetProperty(ref _loginHasError, value); }

    public string SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            var normalized = string.Equals(value, "Light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
            if (SetProperty(ref _selectedTheme, normalized))
            {
                AdminThemeManager.ApplyTheme(normalized);
                if (!_isInitializingSettings)
                {
                    _ = PersistAdminAppSettingsAsync();
                }
            }
        }
    }

    public bool SoundEffectsEnabled
    {
        get => _soundEffectsEnabled;
        set
        {
            if (SetProperty(ref _soundEffectsEnabled, value))
            {
                OnPropertyChanged(nameof(SoundEffectsStatusText));
                if (!_isInitializingSettings)
                {
                    _ = PersistAdminAppSettingsAsync();
                }
            }
        }
    }
    public string SoundEffectsStatusText => SoundEffectsEnabled ? "ON" : "OFF";

    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public bool StatusHasError { get => _statusHasError; private set => SetProperty(ref _statusHasError, value); }

    public AdminDashboardMetrics Metrics { get => _metrics; private set => SetProperty(ref _metrics, value); }

    public SubscriptionType SelectedValidity
    {
        get => _selectedValidity;
        set
        {
            if (SetProperty(ref _selectedValidity, value))
            {
                OnPropertyChanged(nameof(IsDays1Selected));
                OnPropertyChanged(nameof(IsDays30Selected));
                OnPropertyChanged(nameof(IsDays90Selected));
                OnPropertyChanged(nameof(IsDays180Selected));
                OnPropertyChanged(nameof(IsDays365Selected));
                OnPropertyChanged(nameof(IsLifetimeSelected));
            }
        }
    }

    public bool IsDays1Selected { get => SelectedValidity == SubscriptionType.Days1; set { if (value) SelectedValidity = SubscriptionType.Days1; } }
    public bool IsDays30Selected { get => SelectedValidity == SubscriptionType.Days30; set { if (value) SelectedValidity = SubscriptionType.Days30; } }
    public bool IsDays90Selected { get => SelectedValidity == SubscriptionType.Days90; set { if (value) SelectedValidity = SubscriptionType.Days90; } }
    public bool IsDays180Selected { get => SelectedValidity == SubscriptionType.Days180; set { if (value) SelectedValidity = SubscriptionType.Days180; } }
    public bool IsDays365Selected { get => SelectedValidity == SubscriptionType.Days365; set { if (value) SelectedValidity = SubscriptionType.Days365; } }
    public bool IsLifetimeSelected { get => SelectedValidity == SubscriptionType.Lifetime; set { if (value) SelectedValidity = SubscriptionType.Lifetime; } }

    public IssuedLicenseRecord? LastGeneratedLicense
    {
        get => _lastGeneratedLicense;
        private set
        {
            if (SetProperty(ref _lastGeneratedLicense, value))
            {
                OnPropertyChanged(nameof(HasGeneratedLicense));
            }
        }
    }
    public bool HasGeneratedLicense => LastGeneratedLicense is not null;

    public string LicenseSearchText
    {
        get => _licenseSearchText;
        set { if (SetProperty(ref _licenseSearchText, value)) ApplyLicenseFilters(); }
    }
    public string SelectedStatusFilter
    {
        get => _selectedStatusFilter;
        set { if (SetProperty(ref _selectedStatusFilter, value)) ApplyLicenseFilters(); }
    }
    public string SelectedValidityFilter
    {
        get => _selectedValidityFilter;
        set { if (SetProperty(ref _selectedValidityFilter, value)) ApplyLicenseFilters(); }
    }

    public IssuedLicenseRecord? SelectedLicense { get => _selectedLicense; set => SetProperty(ref _selectedLicense, value); }
    public IssuedLicenseRecord? DetailsLicense
    {
        get => _detailsLicense;
        private set
        {
            if (SetProperty(ref _detailsLicense, value))
            {
                OnPropertyChanged(nameof(HasRevocationDetails));
            }
        }
    }
    public bool HasRevocationDetails => DetailsLicense?.EffectiveStatus == LicenseStatus.Revoked;

    public IssuedLicenseRecord? PendingRevokeLicense
    {
        get => _pendingRevokeLicense;
        private set
        {
            if (SetProperty(ref _pendingRevokeLicense, value))
            {
                OnPropertyChanged(nameof(IsRevokeConfirmVisible));
            }
        }
    }
    public bool IsRevokeConfirmVisible => PendingRevokeLicense is not null;
    public string RevocationReasonInput { get => _revocationReasonInput; set => SetProperty(ref _revocationReasonInput, value); }

    public UserAccount? SelectedAdmin
    {
        get => _selectedAdmin;
        set
        {
            if (SetProperty(ref _selectedAdmin, value))
            {
                SyncSelectedAdminPermissions(value);
                OnPropertyChanged(nameof(CanEditSelectedAdminPermissions));
            }
        }
    }
    public bool CanEditSelectedAdminPermissions => IsPrimaryAdminSignedIn && SelectedAdmin is not null && !SelectedAdmin.IsPrimaryAdmin;
    public bool PermViewLicenses { get => _permViewLicenses; set => SetProperty(ref _permViewLicenses, value); }
    public bool PermIssueLicense { get => _permIssueLicense; set => SetProperty(ref _permIssueLicense, value); }
    public bool PermSuspendOrRevokeLicense { get => _permSuspendOrRevokeLicense; set => SetProperty(ref _permSuspendOrRevokeLicense, value); }
    public bool PermExportImportLicense { get => _permExportImportLicense; set => SetProperty(ref _permExportImportLicense, value); }
    public bool PermViewAuditLogs { get => _permViewAuditLogs; set => SetProperty(ref _permViewAuditLogs, value); }
    public bool PermControlledRecovery { get => _permControlledRecovery; set => SetProperty(ref _permControlledRecovery, value); }
    public bool PermManageExpiry { get => _permManageExpiry; set => SetProperty(ref _permManageExpiry, value); }

    public string ActivityScopeNotice => IsPrimaryAdminSignedIn
        ? "Viewing all administrator & licensing audit history (Primary Administrator)."
        : $"Viewing activity history for {CurrentAdmin?.Username} only.";
    public string CurrentPasswordInput { get => _currentPasswordInput; set => SetProperty(ref _currentPasswordInput, value); }
    public string NewOwnPasswordInput { get => _newOwnPasswordInput; set => SetProperty(ref _newOwnPasswordInput, value); }
    public string ConfirmOwnPasswordInput { get => _confirmOwnPasswordInput; set => SetProperty(ref _confirmOwnPasswordInput, value); }
    public string ResetPasswordInput { get => _resetPasswordInput; set => SetProperty(ref _resetPasswordInput, value); }
    public string NewAdminUsername { get => _newAdminUsername; set => SetProperty(ref _newAdminUsername, value); }
    public string NewAdminPassword { get => _newAdminPassword; set => SetProperty(ref _newAdminPassword, value); }
    public string NewAdminConfirmPassword { get => _newAdminConfirmPassword; set => SetProperty(ref _newAdminConfirmPassword, value); }
    public AdminRolePreset SelectedRolePreset { get => _selectedRolePreset; set => SetProperty(ref _selectedRolePreset, value); }

    public string AuditSearchText
    {
        get => _auditSearchText;
        set { if (SetProperty(ref _auditSearchText, value)) ApplyAuditFilter(); }
    }

    public string DatabasePathDisplay => _pathProvider.DatabasePath;
    public string SigningVaultThumbprint => _signingService.PublicKeyThumbprint;
    public string CentralServerUrlInput { get => _centralServerUrlInput; set => SetProperty(ref _centralServerUrlInput, value); }
    public string CentralAdminTokenInput { get => _centralAdminTokenInput; set => SetProperty(ref _centralAdminTokenInput, value); }
    public string CentralConnectionStatusText { get => _centralConnectionStatusText; private set => SetProperty(ref _centralConnectionStatusText, value); }
    public bool IsCentralConnected { get => _isCentralConnected; private set => SetProperty(ref _isCentralConnected, value); }
    public string LegacyCustomerIdentifier { get => _legacyCustomerIdentifier; set => SetProperty(ref _legacyCustomerIdentifier, value); }
    public string LegacyDeviceFingerprint { get => _legacyDeviceFingerprint; set => SetProperty(ref _legacyDeviceFingerprint, value); }

    public AsyncRelayCommand LoginCommand { get; }
    public RelayCommand LogoutCommand { get; }
    public RelayCommand ForgetSavedCredentialsCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand<string> NavigateCommand { get; }

    public RelayCommand<SubscriptionType> SelectValidityCommand { get; }
    public AsyncRelayCommand GenerateLicenseCommand { get; }
    public RelayCommand<string> CopyKeyCommand { get; }

    public RelayCommand<IssuedLicenseRecord> OpenDetailsCommand { get; }
    public RelayCommand BackToManageLicensesCommand { get; }
    public RelayCommand<IssuedLicenseRecord> PromptRevokeCommand { get; }
    public RelayCommand CancelRevokeCommand { get; }
    public AsyncRelayCommand ConfirmRevokeCommand { get; }
    public AsyncRelayCommand ResetDeviceBindingCommand { get; }
    public AsyncRelayCommand<IssuedLicenseRecord> ExportLicenseFileCommand { get; }

    public AsyncRelayCommand ChangeOwnPasswordCommand { get; }
    public AsyncRelayCommand CreateAdditionalAdminCommand { get; }
    public AsyncRelayCommand ResetAdminPasswordCommand { get; }
    public AsyncRelayCommand ToggleAdminActiveCommand { get; }
    public AsyncRelayCommand SaveAdminPermissionsCommand { get; }

    public AsyncRelayCommand CreateDatabaseBackupCommand { get; }
    public AsyncRelayCommand ExportPublicKeyCommand { get; }
    public AsyncRelayCommand ImportLegacyRequestCommand { get; }
    public AsyncRelayCommand IssueLegacyBoundLicenseCommand { get; }
    public AsyncRelayCommand SaveCentralServerSettingsCommand { get; }
    public AsyncRelayCommand TestCentralConnectionCommand { get; }

    public async Task InitializeAsync()
    {
        await _dbInit.InitializeAsync();
        await _authService.EnsureDefaultFiveAdminsProvisionedAsync();

        _isInitializingSettings = true;
        try
        {
            if (_serverConfigStore is not null)
            {
                var serverCfg = _serverConfigStore.Load();
                CentralServerUrlInput = serverCfg.ServerBaseUrl;
                CentralAdminTokenInput = serverCfg.AdminApiToken;
            }

            if (_settingsRepo is not null)
            {
                var settings = await _settingsRepo.GetSettingsAsync();
                _selectedTheme = string.Equals(settings.ThemePreference, "Light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
                _soundEffectsEnabled = settings.SoundEffectsEnabled;
                OnPropertyChanged(nameof(SelectedTheme));
                OnPropertyChanged(nameof(SoundEffectsEnabled));
                OnPropertyChanged(nameof(SoundEffectsStatusText));
                AdminThemeManager.ApplyTheme(_selectedTheme);
            }

            var saved = _credentialStore?.LoadCredentials();
            if (saved is not null)
            {
                _rememberMe = true;
                _autoLoginEnabled = saved.AutoLoginEnabled;
                HasSavedCredentials = true;
                LoginUsername = saved.Username;
                LoginPassword = saved.Password;
                OnPropertyChanged(nameof(RememberMe));
                OnPropertyChanged(nameof(AutoLoginEnabled));
                OnPropertyChanged(nameof(RememberMeStatusText));

                if (saved.AutoLoginEnabled && _credentialStore is not null)
                {
                    var session = _credentialStore.LoadSession();
                    if (session is not null)
                    {
                        var (sessOk, sessMsg, sessUser) = await _authService.AuthenticateSessionAsync(session, _credentialStore);
                        if (sessOk && sessUser is not null)
                        {
                            _activeAutoLoginSession = session;
                            LoginPassword = string.Empty;
                            CurrentAdmin = sessUser;
                            ActivePage = AdminConsolePage.Dashboard;
                            LoginHasError = false;
                            LoginStatusMessage = string.Empty;
                            SetStatus($"Auto-signed in as {sessUser.Username}.", false);
                            OnPropertyChanged(nameof(SessionStatusText));
                            await RefreshAllAsync();
                            OnPropertyChanged(nameof(SigningVaultThumbprint));
                            return;
                        }

                        _activeAutoLoginSession = null;
                        LoginHasError = true;
                        LoginStatusMessage = sessMsg;
                    }
                    else
                    {
                        LoginHasError = false;
                        LoginStatusMessage = "Remembered credentials loaded. Sign in to issue a fresh Auto-Login session.";
                    }
                }
            }
            OnPropertyChanged(nameof(SessionStatusText));
        }
        finally
        {
            _isInitializingSettings = false;
        }

        OnPropertyChanged(nameof(SigningVaultThumbprint));
    }

    private async Task LoginAsync(bool isAutoLogin)
    {
        var rawPassword = LoginPassword;
        var (ok, msg, user) = await _authService.LoginAsync(LoginUsername, rawPassword);
        LoginHasError = !ok;
        LoginStatusMessage = msg;

        if (ok && user is not null)
        {
            if (RememberMe && _credentialStore is not null)
            {
                _credentialStore.SaveCredentials(user.Username, rawPassword, AutoLoginEnabled);
                _activeAutoLoginSession = AutoLoginEnabled
                    ? _credentialStore.CreateAndSaveSession(user, SessionExpiryDays)
                    : null;
                if (!AutoLoginEnabled)
                {
                    _credentialStore.ClearAutoLoginSession();
                }
                HasSavedCredentials = true;
            }
            else
            {
                _credentialStore?.ClearCredentials();
                _activeAutoLoginSession = null;
                HasSavedCredentials = false;
            }

            LoginPassword = string.Empty;
            CurrentAdmin = user;
            ActivePage = AdminConsolePage.Dashboard;
            SetStatus($"Signed in as {user.Username}.", false);
            OnPropertyChanged(nameof(RememberMeStatusText));
            OnPropertyChanged(nameof(SessionStatusText));
            await RefreshAllAsync();
        }
        else if (isAutoLogin)
        {
            _credentialStore?.ClearAutoLoginSession();
            _activeAutoLoginSession = null;
            _autoLoginEnabled = false;
            OnPropertyChanged(nameof(AutoLoginEnabled));
            OnPropertyChanged(nameof(SessionStatusText));
            LoginStatusMessage = $"Saved session rejected: {msg}";
        }
    }

    private void Logout()
    {
        var actor = CurrentAdmin?.Username;
        (_authService as CentralAdminAuthService)?.LogoutRemote();
        _credentialStore?.ClearAutoLoginSession();
        _activeAutoLoginSession = null;

        CurrentPasswordInput = string.Empty;
        NewOwnPasswordInput = string.Empty;
        ConfirmOwnPasswordInput = string.Empty;
        ResetPasswordInput = string.Empty;
        NewAdminPassword = string.Empty;
        NewAdminConfirmPassword = string.Empty;
        PendingRevokeLicense = null;
        CurrentAdmin = null;
        LoginHasError = false;
        LoginStatusMessage = "Signed out and Auto-Login session cleared.";
        OnPropertyChanged(nameof(SessionStatusText));

        var saved = _credentialStore?.LoadCredentials();
        if (saved is not null && RememberMe)
        {
            LoginUsername = saved.Username;
            LoginPassword = saved.Password;
        }
        else
        {
            LoginPassword = string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(actor))
        {
            _ = _auditRepo.InsertAsync(new AuditLogEntry
            {
                Category = "Security",
                Actor = actor,
                Action = "AdminLoggedOut",
                Severity = "Info",
                Details = "Administrator logged out and invalidated Auto-Login session token."
            });
        }
    }

    private void ForgetSavedCredentials()
    {
        _credentialStore?.ClearCredentials();
        _activeAutoLoginSession = null;
        _rememberMe = false;
        _autoLoginEnabled = false;
        OnPropertyChanged(nameof(RememberMe));
        OnPropertyChanged(nameof(AutoLoginEnabled));
        OnPropertyChanged(nameof(RememberMeStatusText));
        OnPropertyChanged(nameof(SessionStatusText));
        HasSavedCredentials = false;
        LoginPassword = string.Empty;
        LoginStatusMessage = "Saved credentials and Auto-Login session removed from Windows DPAPI vault.";
        SetStatus("Saved credentials and Auto-Login session removed.", false);
    }

    private void NavigateByName(string? name)
    {
        PendingRevokeLicense = null;
        if (Enum.TryParse<AdminConsolePage>(name, out var page))
        {
            ActivePage = page;
        }
    }

    private async Task RefreshAllAsync()
    {
        if (_centralSync is not null)
        {
            var conn = await _centralSync.TestConnectionAsync();
            IsCentralConnected = conn.IsConnected;
            CentralConnectionStatusText = conn.StatusMessage;

            var (syncOk, _, remoteLicenses, remoteMetrics) = await _centralSync.FetchAllLicensesAsync();
            if (syncOk && remoteMetrics is not null)
            {
                _allLicensesCache = remoteLicenses.ToList();
                Metrics = remoteMetrics;
            }
            else
            {
                _allLicensesCache = (await _issuedRepo.GetAllAsync(500)).ToList();
                Metrics = await _issuedRepo.GetDashboardMetricsAsync();
            }
        }
        else
        {
            _allLicensesCache = (await _issuedRepo.GetAllAsync(500)).ToList();
            Metrics = await _issuedRepo.GetDashboardMetricsAsync();
        }

        RecentGeneratedLicenses.Clear();
        foreach (var l in _allLicensesCache.Take(8)) RecentGeneratedLicenses.Add(l);

        RecentActivatedDevices.Clear();
        var activated = _allLicensesCache
            .Where(l => !string.IsNullOrWhiteSpace(l.DeviceFingerprint))
            .OrderByDescending(l => l.ActivatedAtUtc ?? l.UpdatedAtUtc)
            .Take(8);
        foreach (var a in activated) RecentActivatedDevices.Add(a);

        RecentRevokedLicenses.Clear();
        var revoked = _allLicensesCache
            .Where(l => l.EffectiveStatus == LicenseStatus.Revoked)
            .OrderByDescending(l => l.RevokedAtUtc ?? l.UpdatedAtUtc)
            .Take(8);
        foreach (var r in revoked) RecentRevokedLicenses.Add(r);

        ApplyLicenseFilters();

        if (DetailsLicense is not null)
        {
            DetailsLicense = _allLicensesCache.FirstOrDefault(x => x.LicenseId == DetailsLicense.LicenseId) ?? DetailsLicense;
        }

        var prevSelectedId = SelectedAdmin?.Id;
        Administrators.Clear();
        IReadOnlyList<UserAccount>? remoteAdmins = _authService is CentralAdminAuthService centralAuth
            ? await centralAuth.FetchRemoteAdminsAsync()
            : null;
        var adminList = remoteAdmins ?? await _userRepo.GetAllUsersAsync();
        foreach (var admin in adminList) Administrators.Add(admin);
        SelectedAdmin = (prevSelectedId is not null ? Administrators.FirstOrDefault(x => x.Id == prevSelectedId) : null)
                        ?? Administrators.FirstOrDefault();

        var remoteAudits = _centralSync is not null ? await _centralSync.FetchAuditLogsAsync(200) : null;
        _allAuditCache = (remoteAudits ?? await _auditRepo.GetRecentAsync(200)).ToList();
        var visibleAudit = FilterAuditByAdminScope(_allAuditCache);
        RecentActivity.Clear();
        foreach (var a in visibleAudit.Take(8)) RecentActivity.Add(a);
        ApplyAuditFilter();

        OnPropertyChanged(nameof(SigningVaultThumbprint));
    }

    private void ApplyLicenseFilters()
    {
        var query = (LicenseSearchText ?? string.Empty).Trim();
        var filtered = _allLicensesCache.Where(l =>
        {
            if (SelectedStatusFilter != "All" && !string.Equals(l.StatusDisplay, SelectedStatusFilter, StringComparison.OrdinalIgnoreCase))
                return false;
            if (SelectedValidityFilter != "All" && !string.Equals(l.ValidityDisplay, SelectedValidityFilter, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrEmpty(query) &&
                !l.LicenseKey.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !l.IssuedByAdminId.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !l.DeviceFingerprint.Contains(query, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        });

        FilteredLicenses.Clear();
        foreach (var item in filtered) FilteredLicenses.Add(item);
    }

    private IEnumerable<AuditLogEntry> FilterAuditByAdminScope(IEnumerable<AuditLogEntry> entries)
    {
        if (CurrentAdmin is null) return Enumerable.Empty<AuditLogEntry>();
        if (CurrentAdmin.IsPrimaryAdmin) return entries;
        return entries.Where(e => string.Equals(e.Actor, CurrentAdmin.Username, StringComparison.OrdinalIgnoreCase));
    }

    private void ApplyAuditFilter()
    {
        var query = (AuditSearchText ?? string.Empty).Trim();
        FilteredAuditLogs.Clear();
        foreach (var entry in FilterAuditByAdminScope(_allAuditCache).Where(e =>
                     string.IsNullOrEmpty(query) ||
                     e.Actor.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                     e.Action.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                     e.Details.Contains(query, StringComparison.OrdinalIgnoreCase)))
        {
            FilteredAuditLogs.Add(entry);
        }
    }

    private async Task GenerateLicenseAsync()
    {
        if (CurrentAdmin is null) return;
        var (ok, msg, record) = await _adminLicensing.GenerateFiveLetterLicenseAsync(CurrentAdmin, SelectedValidity);
        SetStatus(msg, !ok);
        if (ok && record is not null)
        {
            LastGeneratedLicense = record;
            await RefreshAllAsync();
        }
    }

    private void CopyLicenseKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        try
        {
            Clipboard.SetText(key);
            SetStatus($"Copied license key '{key}' to clipboard.", false);
        }
        catch (Exception ex)
        {
            SetStatus($"Clipboard unavailable: {ex.Message}", true);
        }
    }

    private void OpenLicenseDetails(IssuedLicenseRecord? record)
    {
        if (record is null) return;
        PendingRevokeLicense = null;
        DetailsLicense = record;
        ActivePage = AdminConsolePage.LicenseDetails;
    }

    private void StartRevokeConfirmation(IssuedLicenseRecord? record)
    {
        if (record is null || !record.CanRevoke) return;
        RevocationReasonInput = string.Empty;
        PendingRevokeLicense = record;
    }

    private async Task ConfirmRevokeAsync()
    {
        if (CurrentAdmin is null || PendingRevokeLicense is null) return;
        var target = PendingRevokeLicense;
        var (ok, msg, updated) = await _adminLicensing.RevokeLicenseAsync(CurrentAdmin, target.LicenseId, RevocationReasonInput);
        PendingRevokeLicense = null;
        RevocationReasonInput = string.Empty;
        SetStatus(msg, !ok);
        if (updated is not null && DetailsLicense?.LicenseId == updated.LicenseId)
        {
            DetailsLicense = updated;
        }
        await RefreshAllAsync();
    }

    private async Task ResetDetailsDeviceBindingAsync()
    {
        if (CurrentAdmin is null || DetailsLicense is null) return;
        var (ok, msg, updated) = await _adminLicensing.ResetLicenseDeviceAsync(CurrentAdmin, DetailsLicense.LicenseId);
        SetStatus(msg, !ok);
        if (updated is not null) DetailsLicense = updated;
        await RefreshAllAsync();
    }

    private async Task ExportSignedFileAsync(IssuedLicenseRecord? record)
    {
        if (record is null) return;
        var dlg = new SaveFileDialog
        {
            Filter = "APZZ Signed License (*.apzzlic)|*.apzzlic",
            FileName = $"{record.LicenseKey}-{record.LicenseId}.apzzlic"
        };
        if (dlg.ShowDialog() != true) return;
        await File.WriteAllTextAsync(dlg.FileName, record.SignedDocumentJson);
        SetStatus($"Exported signed license '{record.LicenseKey}' to {dlg.FileName}.", false);
    }

    private async Task ChangeOwnPasswordAsync()
    {
        if (CurrentAdmin is null) return;
        var (ok, msg) = await _authService.ChangeOwnPasswordAsync(
            CurrentAdmin.Id, CurrentPasswordInput, NewOwnPasswordInput, ConfirmOwnPasswordInput);
        SetStatus(msg, !ok);
        if (ok)
        {
            CurrentPasswordInput = string.Empty;
            NewOwnPasswordInput = string.Empty;
            ConfirmOwnPasswordInput = string.Empty;
            await RefreshAllAsync();
        }
    }

    private async Task CreateAdditionalAdminAsync()
    {
        if (CurrentAdmin is null) return;
        var (ok, msg, _) = await _authService.CreateAdditionalAdminAsync(
            NewAdminUsername, NewAdminPassword, NewAdminConfirmPassword, SelectedRolePreset.Role, SelectedRolePreset.Permissions, CurrentAdmin);
        SetStatus(msg, !ok);
        if (ok)
        {
            NewAdminUsername = string.Empty;
            NewAdminPassword = string.Empty;
            NewAdminConfirmPassword = string.Empty;
            await RefreshAllAsync();
        }
    }

    private async Task ResetAdminPasswordAsync()
    {
        if (CurrentAdmin is null || SelectedAdmin is null) return;
        var (ok, msg) = await _authService.ResetPasswordAsync(SelectedAdmin.Id, ResetPasswordInput, CurrentAdmin);
        if (ok) ResetPasswordInput = string.Empty;
        SetStatus(msg, !ok);
        await RefreshAllAsync();
    }

    private async Task ToggleAdminActiveAsync()
    {
        if (CurrentAdmin is null || SelectedAdmin is null) return;
        var (ok, msg) = await _authService.SetUserActiveAsync(SelectedAdmin.Id, !SelectedAdmin.IsActive, CurrentAdmin);
        SetStatus(msg, !ok);
        await RefreshAllAsync();
    }

    private async Task SaveAdminPermissionsAsync()
    {
        if (CurrentAdmin is null || SelectedAdmin is null) return;
        var perms = AdminPermission.None;
        if (PermViewLicenses) perms |= AdminPermission.ViewLicenses;
        if (PermIssueLicense) perms |= AdminPermission.IssueLicense;
        if (PermSuspendOrRevokeLicense) perms |= AdminPermission.SuspendOrRevokeLicense;
        if (PermExportImportLicense) perms |= AdminPermission.ExportImportLicense;
        if (PermViewAuditLogs) perms |= AdminPermission.ViewAuditLogs;
        if (PermControlledRecovery) perms |= AdminPermission.ControlledRecovery;
        if (PermManageExpiry) perms |= AdminPermission.ManageExpiry;

        var (ok, msg) = await _authService.UpdateAdminPermissionsAsync(SelectedAdmin.Id, SelectedAdmin.Role, perms, CurrentAdmin);
        SetStatus(msg, !ok);
        await RefreshAllAsync();
    }

    private void SyncSelectedAdminPermissions(UserAccount? admin)
    {
        var p = admin?.Permissions ?? AdminPermission.None;
        PermViewLicenses = p.HasFlag(AdminPermission.ViewLicenses);
        PermIssueLicense = p.HasFlag(AdminPermission.IssueLicense);
        PermSuspendOrRevokeLicense = p.HasFlag(AdminPermission.SuspendOrRevokeLicense);
        PermExportImportLicense = p.HasFlag(AdminPermission.ExportImportLicense);
        PermViewAuditLogs = p.HasFlag(AdminPermission.ViewAuditLogs);
        PermControlledRecovery = p.HasFlag(AdminPermission.ControlledRecovery);
        PermManageExpiry = p.HasFlag(AdminPermission.ManageExpiry);
    }

    private async Task PersistAdminAppSettingsAsync()
    {
        if (_settingsRepo is null) return;
        try
        {
            var settings = await _settingsRepo.GetSettingsAsync();
            await _settingsRepo.SaveSettingsAsync(settings with
            {
                ThemePreference = _selectedTheme,
                SoundEffectsEnabled = _soundEffectsEnabled
            });
        }
        catch
        {
            // Ignore transient settings save race on startup.
        }
    }

    private async Task CreateDatabaseBackupAsync()
    {
        if (CurrentAdmin is null) return;
        Directory.CreateDirectory(_pathProvider.BackupsDirectory);
        var backupFile = Path.Combine(_pathProvider.BackupsDirectory, $"manual-admin-snapshot-{DateTime.UtcNow:yyyyMMddHHmmss}.json");
        var snapshot = new
        {
            ExportedAtUtc = DateTime.UtcNow,
            ExportedBy = CurrentAdmin.Username,
            CentralDatabase = "PostgreSQL",
            Licenses = _allLicensesCache,
            Metrics
        };
        await File.WriteAllTextAsync(backupFile, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));

        await _auditRepo.InsertAsync(new AuditLogEntry
        {
            Category = "Database",
            Actor = CurrentAdmin.Username,
            Action = "ManualSnapshotExport",
            Severity = "Info",
            Details = $"Exported JSON licensing snapshot at {backupFile}."
        });
        SetStatus($"Licensing snapshot exported to {backupFile}.", false);
        await RefreshAllAsync();
    }

    private async Task ExportPublicKeyAsync()
    {
        if (!_signingService.IsSigningKeyProvisioned)
        {
            await _signingService.InitializeSigningKeyVaultAsync();
        }
        var dlg = new SaveFileDialog { Filter = "PEM Public Key (*.pem)|*.pem", FileName = "trusted-authority.pub.pem" };
        if (dlg.ShowDialog() != true) return;
        await File.WriteAllTextAsync(dlg.FileName, _signingService.PublicKeyPem);
        SetStatus($"Exported ECDSA verification public key to {dlg.FileName}.", false);
    }

    private async Task ImportLegacyRequestAsync()
    {
        if (CurrentAdmin is null) return;
        var dlg = new OpenFileDialog { Filter = "APZZ Request (*.apzzreq;*.json)|*.apzzreq;*.json", CheckFileExists = true };
        if (dlg.ShowDialog() != true) return;
        var json = await File.ReadAllTextAsync(dlg.FileName);
        var (ok, msg, req) = await _adminLicensing.ParseLicenseRequestAsync(CurrentAdmin, json);
        SetStatus(msg, !ok);
        if (ok && req is not null)
        {
            LegacyCustomerIdentifier = req.CustomerIdentifier;
            LegacyDeviceFingerprint = req.DeviceFingerprint;
        }
        await RefreshAllAsync();
    }

    private async Task IssueLegacyBoundLicenseAsync()
    {
        if (CurrentAdmin is null) return;
        var (ok, msg, record) = await _adminLicensing.CreateAndSignLicenseAsync(
            CurrentAdmin, LegacyCustomerIdentifier, LegacyDeviceFingerprint, SelectedValidity);
        SetStatus(msg, !ok);
        if (ok && record is not null)
        {
            LastGeneratedLicense = record;
            await RefreshAllAsync();
        }
    }

    private async Task SaveAndTestCentralServerAsync()
    {
        if (_serverConfigStore is null) return;
        _serverConfigStore.Save(new AdminCentralServerConfig(CentralServerUrlInput, CentralAdminTokenInput));
        await TestCentralConnectionAsync();
        if (IsCentralConnected && CurrentAdmin is not null)
        {
            await _auditRepo.InsertAsync(new AuditLogEntry
            {
                Category = "AdminLicensing",
                Actor = CurrentAdmin.Username,
                Action = "CentralServerConfigured",
                Severity = "Info",
                Details = $"Configured and verified Central Licensing Server endpoint ({CentralServerUrlInput.Trim()})."
            });
            await RefreshAllAsync();
        }
    }

    private async Task TestCentralConnectionAsync()
    {
        if (_centralSync is null)
        {
            IsCentralConnected = false;
            CentralConnectionStatusText = "Central licensing client not registered.";
            return;
        }
        var status = await _centralSync.TestConnectionAsync();
        IsCentralConnected = status.IsConnected;
        CentralConnectionStatusText = status.StatusMessage;
        SetStatus(status.StatusMessage, !status.IsConnected);
    }

    private void SetStatus(string msg, bool isError)
    {
        StatusHasError = isError;
        StatusMessage = msg;
    }
}
