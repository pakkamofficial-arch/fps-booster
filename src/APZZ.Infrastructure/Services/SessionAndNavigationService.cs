using APZZ.Core.Enums;
using APZZ.Core.Interfaces;
using APZZ.Core.Models;

namespace APZZ.Infrastructure.Services;

public sealed class AppSessionService : IAppSessionService
{
    public LicenseRecord CurrentLicense { get; private set; } = new() { Status = LicenseStatus.Unlicensed };
    public UserAccount? CurrentUser { get; private set; }

    public bool IsLicenseValid =>
        (CurrentLicense.Status == LicenseStatus.Activated || CurrentLicense.Status == LicenseStatus.Trial) &&
        (CurrentLicense.ExpiresAtUtc is null || CurrentLicense.ExpiresAtUtc > DateTime.UtcNow);

    public bool IsAuthenticated => CurrentUser is not null && CurrentUser.IsActive;

    public event EventHandler? SessionChanged;

    public void SetLicense(LicenseRecord license)
    {
        CurrentLicense = license;
        SessionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetCurrentUser(UserAccount? user)
    {
        CurrentUser = user;
        SessionChanged?.Invoke(this, EventArgs.Empty);
    }
}

public sealed class NavigationService : INavigationService
{
    private AppPage _currentPage = AppPage.HomeDashboard;

    public AppPage CurrentPage => _currentPage;

    public event EventHandler<AppPage>? CurrentPageChanged;

    public void NavigateTo(AppPage page)
    {
        if (_currentPage == page)
        {
            return;
        }

        _currentPage = page;
        CurrentPageChanged?.Invoke(this, page);
    }
}
