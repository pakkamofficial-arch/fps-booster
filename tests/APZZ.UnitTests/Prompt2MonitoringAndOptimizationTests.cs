using APZZ.Core.Enums;
using APZZ.Core.Models;
using APZZ.Monitoring;
using APZZ.Optimization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace APZZ.UnitTests;

public sealed class Prompt2MonitoringAndOptimizationTests
{
    [Fact]
    public void PresentMonProvider_NeverFabricatesFps_BeforeCsvSamplesArrive()
    {
        var provider = new FpsTelemetryProvider(NullLogger<FpsTelemetryProvider>.Instance);
        var snap = provider.GetCurrentSnapshot(new MsiDetectionResult { IsRunning = false });

        Assert.Null(snap.CurrentFps);
        Assert.Null(snap.AverageFps);
        Assert.Null(snap.OnePercentLowFps);
        Assert.Equal("Monitoring Unavailable", snap.StatusText);
    }

    [Fact]
    public void PresentMonProvider_IngestsRealCsvLines_AndComputesFpsAndOnePercentLow()
    {
        var provider = new FpsTelemetryProvider(NullLogger<FpsTelemetryProvider>.Instance);
        Assert.True(provider.TryIngestCsvLine("Application,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,Dropped,TimeInSeconds,MsBetweenPresents"));

        // Feed 100 real frame samples: 99 frames at 10.0 ms (100 FPS), 1 frame at 25.0 ms (40 FPS)
        for (int i = 0; i < 99; i++)
        {
            Assert.True(provider.TryIngestCsvLine("HD-Player.exe,1234,0x01,DXGI,0,0,1,Hardware: Independent Flip,0,1.0,10.0"));
        }
        Assert.True(provider.TryIngestCsvLine("HD-Player.exe,1234,0x01,DXGI,0,0,1,Hardware: Independent Flip,0,2.0,25.0"));

        var snap = provider.GetCurrentSnapshot(new MsiDetectionResult { IsRunning = true, PrimaryPid = 1234, ProcessName = "HD-Player" });

        Assert.Equal(FpsMonitorState.Active, snap.State);
        Assert.Equal("Active", snap.StatusText);
        Assert.Equal(100, snap.SampleCount);
        Assert.NotNull(snap.CurrentFps);
        Assert.NotNull(snap.AverageFps);
        Assert.NotNull(snap.OnePercentLowFps);
        Assert.InRange(snap.OnePercentLowFps!.Value, 39.0, 41.0);
    }

    [Fact]
    public void SafeSystemHygiene_ProtectsMsiFreeFireAndDocumentsPaths()
    {
        Assert.True(SafeSystemHygiene.IsExcludedPath(@"C:\Users\acer\AppData\Local\Temp\BlueStacks_msi5\cache.tmp"));
        Assert.True(SafeSystemHygiene.IsExcludedPath(@"C:\Users\acer\AppData\Local\Temp\MSI\engine.log"));
        Assert.True(SafeSystemHygiene.IsExcludedPath(@"C:\Users\acer\AppData\Local\Temp\FreeFire\obb.tmp"));
        Assert.True(SafeSystemHygiene.IsExcludedPath(@"C:\Users\acer\Documents\notes.txt"));
        Assert.False(SafeSystemHygiene.IsExcludedPath(@"C:\Users\acer\AppData\Local\Temp\stale_installer_123.tmp"));
    }

    [Fact]
    public void TelemetryMetric_FormatsNullAsNA()
    {
        var unsupported = new TelemetryMetric
        {
            Name = "GPU Temperature",
            Value = null,
            Unit = "°C",
            Availability = SensorAvailability.Unsupported
        };

        Assert.Equal("N/A", unsupported.FormattedValue);
    }
}
