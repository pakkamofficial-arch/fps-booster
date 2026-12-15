using APZZ.Core.Enums;
using APZZ.Core.Models;
using APZZ.Core.Mvvm;
using APZZ.Infrastructure.Services;
using APZZ.Licensing;
using APZZ.Licensing.Admin;
using Xunit;

namespace APZZ.UnitTests;

public sealed class LicensingAndAuthTests
{
    [Fact]
    public void Pbkdf2PasswordHashing_HashesAndVerifies_Correctly()
    {
        var (hash, salt) = LocalAuthenticationService.HashPassword("StrongPass#2026");
        Assert.True(LocalAuthenticationService.VerifyPassword("StrongPass#2026", hash, salt));
        Assert.False(LocalAuthenticationService.VerifyPassword("WrongPass", hash, salt));
    }

    [Theory]
    [InlineData("Short1!", false)]
    [InlineData("alllowercase1!", false)]
    [InlineData("ALLUPPERCASE1!", false)]
    [InlineData("NoNumbersHere!", false)]
    [InlineData("NoSpecial12", false)]
    [InlineData("Apzz@101", true)]
    [InlineData("ValidStrong#2026", true)]
    public void PasswordComplexityPolicy_EnforcesMinimum8CharsAndCharacterClasses(string candidate, bool expectedValid)
    {
        var (isValid, _) = AdminSecurityPolicy.ValidatePasswordComplexity(candidate);
        Assert.Equal(expectedValid, isValid);
    }

    [Fact]
    public void FiveLetterKeyGenerator_ProducesExactlyFiveUppercaseLetters_AndValidatesFormat()
    {
        for (int i = 0; i < 100; i++)
        {
            var key = LicenseKeyGenerator.GenerateFiveLetterKey();
            Assert.Equal(5, key.Length);
            Assert.True(LicenseKeyGenerator.IsValidFiveLetterFormat(key));
            Assert.DoesNotContain('I', key);
            Assert.DoesNotContain('O', key);
            Assert.All(key, c => Assert.InRange(c, 'A', 'Z'));
        }

        Assert.False(LicenseKeyGenerator.IsValidFiveLetterFormat("AB1CD"));
        Assert.False(LicenseKeyGenerator.IsValidFiveLetterFormat("ABCD"));
        Assert.False(LicenseKeyGenerator.IsValidFiveLetterFormat("ABCDEF"));
        Assert.True(LicenseKeyGenerator.IsValidFiveLetterFormat(" qwert "));
    }

    [Theory]
    [InlineData("ab", false)]
    [InlineData("_leadingUnderscore", false)]
    [InlineData("bad space", false)]
    [InlineData("MasterAdmin.01", true)]
    public void UsernamePolicy_ValidatesFormatCleanly(string candidate, bool expectedValid)
    {
        var (isValid, _) = AdminSecurityPolicy.ValidateUsername(candidate);
        Assert.Equal(expectedValid, isValid);
    }

    [Theory]
    [InlineData(SubscriptionType.Days1, 1)]
    [InlineData(SubscriptionType.Days30, 30)]
    [InlineData(SubscriptionType.Days90, 90)]
    [InlineData(SubscriptionType.Days180, 180)]
    [InlineData(SubscriptionType.Days365, 365)]
    public void SubscriptionValidityCalculator_CalculatesExactUtcDays(SubscriptionType type, int expectedDays)
    {
        var issued = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var (ok, expires, err) = SubscriptionValidityCalculator.CalculateExpiryUtc(issued, type);

        Assert.True(ok, err);
        Assert.NotNull(expires);
        Assert.Equal(issued.AddDays(expectedDays), expires!.Value);
        Assert.False(SubscriptionValidityCalculator.IsExpired(expires, expires.Value.AddSeconds(-1)));
        Assert.True(SubscriptionValidityCalculator.IsExpired(expires, expires.Value));
        Assert.True(SubscriptionValidityCalculator.IsExpired(expires, expires.Value.AddSeconds(1)));
    }

    [Fact]
    public void LicenseKeyGenerator_GetValidityDisplay_IncludesOneDay()
    {
        Assert.Equal("1 Day", LicenseKeyGenerator.GetValidityDisplay(SubscriptionType.Days1));
        Assert.Equal("30 Days", LicenseKeyGenerator.GetValidityDisplay(SubscriptionType.Days30));
        Assert.Equal("Lifetime", LicenseKeyGenerator.GetValidityDisplay(SubscriptionType.Lifetime));
    }

    [Fact]
    public void SubscriptionValidityCalculator_HandlesLifetimeAndCustomExpiry()
    {
        var issued = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        var (lifeOk, lifeExp, _) = SubscriptionValidityCalculator.CalculateExpiryUtc(issued, SubscriptionType.Lifetime);
        Assert.True(lifeOk);
        Assert.Null(lifeExp);
        Assert.False(SubscriptionValidityCalculator.IsExpired(lifeExp, issued.AddYears(50)));

        var (badCustomOk, _, _) = SubscriptionValidityCalculator.CalculateExpiryUtc(issued, SubscriptionType.Custom, issued.AddMinutes(-1));
        Assert.False(badCustomOk);

        var customDate = issued.AddDays(45);
        var (goodCustomOk, goodCustomExp, _) = SubscriptionValidityCalculator.CalculateExpiryUtc(issued, SubscriptionType.Custom, customDate);
        Assert.True(goodCustomOk);
        Assert.Equal(customDate, goodCustomExp);
    }

    [Fact]
    public void ObservableObject_RaisesPropertyChanged_OnlyOnValueChange()
    {
        var sample = new SampleObservable();
        int notifications = 0;
        sample.PropertyChanged += (_, _) => notifications++;

        sample.Counter = 1;
        sample.Counter = 1;
        sample.Counter = 2;

        Assert.Equal(2, notifications);
    }

    [Fact]
    public void RelayCommand_RespectsCanExecuteAndExecutesAction()
    {
        bool allow = false;
        bool executed = false;
        var cmd = new RelayCommand(() => executed = true, () => allow);

        Assert.False(cmd.CanExecute(null));
        allow = true;
        Assert.True(cmd.CanExecute(null));
        cmd.Execute(null);
        Assert.True(executed);
    }

    [Fact]
    public void CustomerClientConfigLoader_DefaultsToProductionRenderUrl_EvenWithMissingOrPlaceholderConfig()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"apzz-cfgtest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var prev = Environment.GetEnvironmentVariable(CustomerClientConfigLoader.EnvApiUrlVariable);
            Environment.SetEnvironmentVariable(CustomerClientConfigLoader.EnvApiUrlVariable, null);
            try
            {
                var paths = new AppPathProvider(tempDir);
                var cfg1 = CustomerClientConfigLoader.Load(paths);
                Assert.Equal(CustomerClientConfigLoader.DefaultProductionApiUrl, cfg1.LicensingApiBaseUrl);
                Assert.True(CustomerClientConfigLoader.IsConfiguredEndpoint(cfg1.LicensingApiBaseUrl));

                File.WriteAllText(
                    Path.Combine(tempDir, CustomerClientConfigLoader.ConfigFileName),
                    "{\"LicensingApiBaseUrl\":\"https://REPLACE_WITH_YOUR_DEPLOYED_SERVER_URL\",\"OfflineGraceHours\":72}");
                var cfg2 = CustomerClientConfigLoader.Load(paths);
                Assert.Equal(CustomerClientConfigLoader.DefaultProductionApiUrl, cfg2.LicensingApiBaseUrl);
            }
            finally
            {
                Environment.SetEnvironmentVariable(CustomerClientConfigLoader.EnvApiUrlVariable, prev);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private sealed class SampleObservable : ObservableObject
    {
        private int _counter;
        public int Counter
        {
            get => _counter;
            set => SetProperty(ref _counter, value);
        }
    }
}
