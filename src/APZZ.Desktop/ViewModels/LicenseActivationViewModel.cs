using System.IO;
using System.Windows;
using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;
using APZZ.Core.Mvvm;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace APZZ.Desktop.ViewModels;

public sealed class LicenseActivationViewModel : ViewModelBase
{
    private readonly ILicenseService _licenseService;
    private readonly ICustomerLicenseVerifier _verifier;
    private readonly ISecureLicenseKeyStore _keyStore;
    private readonly IAppSessionService _sessionService;
    private readonly INavigationService _navigationService;
    private readonly ISystemInfoService _systemInfoService;
    private readonly ILogger<LicenseActivationViewModel> _logger;

    private string _licenseKeyInput = string.Empty;
    private bool _rememberLicenseKey;
    private bool _hasSavedKey;
    private string _signedPayloadInput = string.Empty;
    private string _licenseeNameInput = Environment.UserName;
    private SubscriptionType _requestedSubscription = SubscriptionType.Days365;
    private LicenseRecord _currentLicense = new();
    private string _machineFingerprint = string.Empty;
    private string _publicKeyThumbprint = string.Empty;
    private bool _isStatusError;
    private bool _canRequestControlledRecovery;
    private bool _isServerConnected;
    private string _serverStatusText = "Checking server connection...";
    private string _diagnosticCodeText = string.Empty;
    private string _offlineGraceBanner = string.Empty;

    public LicenseActivationViewModel(
        ILicenseService licenseService,
        ICustomerLicenseVerifier verifier,
        ISecureLicenseKeyStore keyStore,
        IAppSessionService sessionService,
        INavigationService navigationService,
        ISystemInfoService systemInfoService,
        ILogger<LicenseActivationViewModel> logger)
    {
        _licenseService = licenseService;
        _verifier = verifier;
        _keyStore = keyStore;
        _sessionService = sessionService;
        _navigationService = navigationService;
        _systemInfoService = systemInfoService;
        _logger = logger;

        ActivateKeyCommand = new AsyncRelayCommand(ActivateKeyAsync, () => !IsBusy, HandleError);
        RemoveSavedLicenseCommand = new AsyncRelayCommand(RemoveSavedLicenseAsync, () => !IsBusy, HandleError);
        ActivateSignedPayloadCommand = new AsyncRelayCommand(ActivateSignedPayloadAsync, () => !IsBusy, HandleError);
        ImportLicenseFileCommand = new AsyncRelayCommand(ImportLicenseFileAsync, () => !IsBusy, HandleError);
        ExportRequestCommand = new AsyncRelayCommand(() => ExportRequestAsync(false), () => !IsBusy, HandleError);
        ExportRecoveryRequestCommand = new AsyncRelayCommand(() => ExportRequestAsync(true), () => !IsBusy && CanRequestControlledRecovery, HandleError);
        RefreshConnectionCommand = new AsyncRelayCommand(RefreshConnectivityAsync, () => !IsBusy, HandleError);
        CopyFingerprintCommand = new RelayCommand(CopyFingerprint);
        ContinueToDashboardCommand = new RelayCommand(
            () => _navigationService.NavigateTo(AppPage.HomeDashboard),
            () => _sessionService.IsLicenseValid);
    }

    public override string PageTitle => "APZZ ULTIMATE — License Activation";
    public override string PageSubtitle => "1-PC online license key activation (ECDSA P-256 verified & Windows DPAPI protected)";

    public IReadOnlyList<SubscriptionType> SubscriptionOptions { get; } = Enum.GetValues<SubscriptionType>();

    public string LicenseKeyInput { get => _licenseKeyInput; set => SetProperty(ref _licenseKeyInput, value); }
    public bool RememberLicenseKey
    {
        get => _rememberLicenseKey;
        set
        {
            if (SetProperty(ref _rememberLicenseKey, value) && !value)
            {
                _keyStore.ClearSavedLicenseKey();
                HasSavedKey = false;
            }
        }
    }
    public bool HasSavedKey { get => _hasSavedKey; private set => SetProperty(ref _hasSavedKey, value); }
    public string SignedPayloadInput { get => _signedPayloadInput; set => SetProperty(ref _signedPayloadInput, value); }
    public string LicenseeNameInput { get => _licenseeNameInput; set => SetProperty(ref _licenseeNameInput, value); }
    public SubscriptionType RequestedSubscription { get => _requestedSubscription; set => SetProperty(ref _requestedSubscription, value); }

    public LicenseRecord CurrentLicense
    {
        get => _currentLicense;
        private set
        {
            if (SetProperty(ref _currentLicense, value))
            {
                OnPropertyChanged(nameof(LicenseStatusText));
                OnPropertyChanged(nameof(EditionText));
                OnPropertyChanged(nameof(LicenseIdText));
                OnPropertyChanged(nameof(ExpiryText));
                ContinueToDashboardCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string MachineFingerprint { get => _machineFingerprint; private set => SetProperty(ref _machineFingerprint, value); }
    public string PublicKeyThumbprint { get => _publicKeyThumbprint; private set => SetProperty(ref _publicKeyThumbprint, value); }
    public bool IsStatusError { get => _isStatusError; private set => SetProperty(ref _isStatusError, value); }

    public bool CanRequestControlledRecovery
    {
        get => _canRequestControlledRecovery;
        private set
        {
            if (SetProperty(ref _canRequestControlledRecovery, value))
            {
                ExportRecoveryRequestCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string LicenseStatusText => CurrentLicense.Status.ToString();
    public string LicenseIdText => string.IsNullOrWhiteSpace(CurrentLicense.LicenseId) ? "—" : CurrentLicense.LicenseId;
    public string EditionText => string.IsNullOrWhiteSpace(CurrentLicense.Edition) ? "None" : $"{CurrentLicense.SubscriptionType}";
    public string ExpiryText => CurrentLicense.ExpiresAtUtc is null
        ? (CurrentLicense.Status == LicenseStatus.Activated ? "Lifetime (No Expiry)" : "—")
        : CurrentLicense.ExpiresAtUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public AsyncRelayCommand ActivateKeyCommand { get; }
    public AsyncRelayCommand RemoveSavedLicenseCommand { get; }
    public AsyncRelayCommand ActivateSignedPayloadCommand { get; }
    public AsyncRelayCommand ImportLicenseFileCommand { get; }
    public AsyncRelayCommand ExportRequestCommand { get; }
    public AsyncRelayCommand ExportRecoveryRequestCommand { get; }
    public AsyncRelayCommand RefreshConnectionCommand { get; }
    public RelayCommand CopyFingerprintCommand { get; }

    public bool IsServerConnected { get => _isServerConnected; private set => SetProperty(ref _isServerConnected, value); }
    public string ServerStatusText { get => _serverStatusText; private set => SetProperty(ref _serverStatusText, value); }
    public string DiagnosticCodeText { get => _diagnosticCodeText; private set => SetProperty(ref _diagnosticCodeText, value); }
    public string OfflineGraceBanner { get => _offlineGraceBanner; private set => SetProperty(ref _offlineGraceBanner, value); }
    public RelayCommand ContinueToDashboardCommand { get; }

    public override async Task OnNavigatedToAsync()
    {
        MachineFingerprint = _systemInfoService.GetMachineFingerprint();
        PublicKeyThumbprint = _verifier.PublicKeyThumbprint;

        var savedKey = _keyStore.LoadSavedLicenseKey();
        if (!string.IsNullOrWhiteSpace(savedKey))
        {
            LicenseKeyInput = savedKey;
            _rememberLicenseKey = true;
            OnPropertyChanged(nameof(RememberLicenseKey));
            HasSavedKey = true;
        }
        else
        {
            HasSavedKey = false;
        }

        var connTask = RefreshConnectivityAsync();
        var validation = await _licenseService.ValidateCurrentLicenseAsync();
        await connTask;
        CurrentLicense = validation.Record;
        CanRequestControlledRecovery = validation.CanRequestControlledRecovery;
        DiagnosticCodeText = validation.DiagnosticCode == LicenseDiagnosticCode.NONE ? string.Empty : $"Code: {validation.DiagnosticCode}";
        OfflineGraceBanner = validation.IsOfflineGraceActive && validation.OfflineGraceEndsAtUtc.HasValue
            ? $"Offline grace active until {validation.OfflineGraceEndsAtUtc.Value:yyyy-MM-dd HH:mm} UTC. Reconnect for revocation checks."
            : string.Empty;
        _sessionService.SetLicense(CurrentLicense);
        if (!validation.IsValid && validation.Status != LicenseStatus.Unlicensed)
        {
            IsStatusError = true;
            StatusMessage = validation.Message;
        }
    }

    private async Task RefreshConnectivityAsync()
    {
        var health = await _licenseService.CheckServerHealthAsync();
        IsServerConnected = health.IsConnected;
        ServerStatusText = health.StatusMessage;
    }

    private async Task ActivateKeyAsync()
    {
        IsBusy = true;
        try
        {
            var res = await _licenseService.ActivateByKeyAsync(LicenseKeyInput);
            if (res.IsValid && RememberLicenseKey)
            {
                _keyStore.SaveLicenseKey(LicenseKeyInput);
                HasSavedKey = true;
            }
            else if (!RememberLicenseKey)
            {
                _keyStore.ClearSavedLicenseKey();
                HasSavedKey = false;
            }
            ApplyValidationResult(res);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RemoveSavedLicenseAsync()
    {
        IsBusy = true;
        try
        {
            _keyStore.ClearSavedLicenseKey();
            await _licenseService.DeactivateAsync();
            LicenseKeyInput = string.Empty;
            _rememberLicenseKey = false;
            OnPropertyChanged(nameof(RememberLicenseKey));
            HasSavedKey = false;
            CurrentLicense = new LicenseRecord { Status = LicenseStatus.Unlicensed, MachineFingerprint = MachineFingerprint };
            _sessionService.SetLicense(CurrentLicense);
            IsStatusError = false;
            StatusMessage = "Removed saved license key and cleared local activation state.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ActivateSignedPayloadAsync()
    {
        IsBusy = true;
        try
        {
            var res = await _licenseService.ImportSignedLicenseAsync(SignedPayloadInput);
            ApplyValidationResult(res);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ImportLicenseFileAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Signed APZZ License File",
            Filter = "APZZ Signed License (*.apzzlic;*.json)|*.apzzlic;*.json|All Files (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog() != true) return;

        IsBusy = true;
        try
        {
            var json = await File.ReadAllTextAsync(dlg.FileName);
            var res = await _licenseService.ImportSignedLicenseAsync(json);
            ApplyValidationResult(res);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyValidationResult(LicenseValidationResult res)
    {
        CurrentLicense = res.Record;
        CanRequestControlledRecovery = res.CanRequestControlledRecovery;
        DiagnosticCodeText = res.DiagnosticCode == LicenseDiagnosticCode.NONE ? string.Empty : $"Code: {res.DiagnosticCode}";
        OfflineGraceBanner = res.IsOfflineGraceActive && res.OfflineGraceEndsAtUtc.HasValue
            ? $"Offline grace active until {res.OfflineGraceEndsAtUtc.Value:yyyy-MM-dd HH:mm} UTC."
            : string.Empty;
        _sessionService.SetLicense(res.Record);
        IsStatusError = !res.IsValid;
        StatusMessage = res.Message;

        if (res.IsValid)
        {
            _navigationService.NavigateTo(AppPage.HomeDashboard);
        }
    }

    private async Task ExportRequestAsync(bool isRecovery)
    {
        var dlg = new SaveFileDialog
        {
            Title = isRecovery ? "Export Controlled Device Recovery Request" : "Export Offline License Request",
            Filter = "APZZ License Request (*.apzzreq)|*.apzzreq|JSON File (*.json)|*.json",
            FileName = isRecovery
                ? $"apzz-recovery-{Environment.MachineName}.apzzreq"
                : $"apzz-request-{Environment.MachineName}.apzzreq"
        };
        if (dlg.ShowDialog() != true) return;

        IsBusy = true;
        try
        {
            DateTime? customUtc = RequestedSubscription == SubscriptionType.Custom ? DateTime.UtcNow.AddDays(60) : null;
            var json = await _licenseService.ExportLicenseRequestAsync(
                LicenseeNameInput,
                RequestedSubscription,
                customUtc,
                isRecovery,
                CurrentLicense.LicenseId);

            await File.WriteAllTextAsync(dlg.FileName, json);
            IsStatusError = false;
            StatusMessage = $"Exported request to {dlg.FileName}. Provide this file to an authorized APZZ Administrator (APZZAdminConsole.exe).";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void CopyFingerprint()
    {
        try
        {
            Clipboard.SetText(MachineFingerprint);
            IsStatusError = false;
            StatusMessage = "Copied device fingerprint to clipboard.";
        }
        catch { }
    }

    private void HandleError(Exception ex)
    {
        _logger.LogError(ex, "Activation error.");
        IsStatusError = true;
        StatusMessage = $"Error: {ex.Message}";
    }
}
