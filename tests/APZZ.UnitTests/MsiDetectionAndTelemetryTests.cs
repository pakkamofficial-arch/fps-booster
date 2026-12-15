using APZZ.Core.Enums;
using APZZ.Core.Models;
using APZZ.Monitoring;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace APZZ.UnitTests;

public sealed class MsiDetectionAndTelemetryTests
{
    [Fact]
    public async Task FpsTelemetryProvider_NeverFabricatesFps_WhenMsiNotRunning()
    {
        var provider = new FpsTelemetryProvider(NullLogger<FpsTelemetryProvider>.Instance);
        var (fps, note) = await provider.TrySampleFpsAsync(new MsiDetectionResult { IsRunning = false });

        Assert.Null(fps);
        Assert.Contains("Unavailable", note, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MsiDetectionService_ValidateInstallPath_RejectsMissingOrInvalidPath()
    {
        var svc = new MsiDetectionService(NullLogger<MsiDetectionService>.Instance);

        Assert.False(svc.ValidateInstallPath(null));
        Assert.False(svc.ValidateInstallPath(string.Empty));
        Assert.False(svc.ValidateInstallPath(@"C:\Path\That\Does\Not\Exist\HD-Player.exe"));
    }

    [Fact]
    public async Task MsiDetectionService_DetectAsync_ReturnsConsistentSnapshotWithoutHardcodedPid()
    {
        var svc = new MsiDetectionService(NullLogger<MsiDetectionService>.Instance);
        var result = await svc.DetectAsync();

        if (!result.IsRunning)
        {
            Assert.Null(result.PrimaryPid);
            Assert.Equal(MsiHealthStatus.NotRunning, result.HealthStatus);
        }
        else
        {
            Assert.NotNull(result.PrimaryPid);
            Assert.True(result.PrimaryPid > 0);
        }
    }
}
