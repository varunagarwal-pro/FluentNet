using FluentNet.Core.Models;
using FluentNet.Core.Services;
using FluentNet.Core.ViewModels;
using Xunit;

namespace FluentNet.Tests;

public sealed class ViewModelsTests
{
    private static HostScanReport CreateSampleReport()
    {
        var os = new OsEnvironmentInfo("Windows 11 Pro", "24H2", 26100, 8, 16, true, true, true, true);
        var nicUp = new NetworkAdapterInfo("Wi-Fi", "Intel Wi-Fi 7", "{11111111-1111-1111-1111-111111111111}", 12, AdapterMediaKind.WiFi, 866, 1500, true, false, "192.168.1.10", null, Array.Empty<AdapterAdvancedPropertyInfo>(), DnsServers: new[] { "1.1.1.1" });
        var nicGhost = new NetworkAdapterInfo("Local Area Connection* 1", "WFP 802.3 MAC Layer Lightweight Filter", "{22222222-2222-2222-2222-222222222222}", 15, AdapterMediaKind.VirtualOrTunnel, 0, 1500, false, false, null, null, Array.Empty<AdapterAdvancedPropertyInfo>());
        var nicVirtDown = new NetworkAdapterInfo("WireGuard Tunnel", "WireGuard Tunnel Adapter", "{33333333-3333-3333-3333-333333333333}", 18, AdapterMediaKind.VirtualOrTunnel, 1000, 1500, false, false, null, null, Array.Empty<AdapterAdvancedPropertyInfo>());
        var parameters = new[]
        {
            new NetworkParameterState("tcp.congestion", "Congestion Control", "General", "CUBIC", "CUBIC", "MSFT_NetTCPSetting[Internet].CongestionProvider", ParameterSourceKind.Cim, ParameterSupportStatus.Supported, false),
            new NetworkParameterState("tcp.fastopen", "TCP Fast Open", "General", "Enabled", "Enabled", "MSFT_NetTCPSetting[Internet].FastOpen", ParameterSourceKind.Cim, ParameterSupportStatus.Supported, false)
        };
        return new HostScanReport(DateTimeOffset.UtcNow, os, new[] { nicUp, nicGhost, nicVirtDown }, parameters);
    }

    [Fact]
    public void OverviewViewModel_ApplyReport_FiltersAdapters_And_CapsSparklineAt30()
    {
        var vm = new OverviewViewModel();
        HostScanReport report = CreateSampleReport();
        vm.ApplyReport(report);

        Assert.Equal("Windows 11 Pro 24H2", vm.OsSummary);
        Assert.Equal("Wi-Fi", vm.PrimaryAdapterName);
        Assert.Equal("CUBIC", vm.CongestionSummary);
        Assert.Single(vm.VisibleAdapters);

        vm.ShowAllAdapters = true;
        Assert.Equal(3, vm.VisibleAdapters.Count);

        for (int i = 0; i < 35; i++)
        {
            vm.RecordThroughputSample((i + 1) * 10_000.0);
        }
        Assert.Equal(30, vm.SparklinePointCount);
        IReadOnlyList<(double X, double Y)> coords = vm.ComputeSparklineCoordinates(160.0, 14.0);
        Assert.Equal(30, coords.Count);
        Assert.Equal(0.0, coords[0].X);
        Assert.Equal(160.0, coords[^1].X);
    }

    [Fact]
    public void TuningViewModel_SetOverride_SetsBbr2Guard_And_RecomputesAlignment()
    {
        var vm = new TuningViewModel();
        HostScanReport report = CreateSampleReport();
        vm.ApplyProfile(report, ProfileKind.RecommendedOptimal, report.Adapters[0], includeBbr2Guard: false);
        vm.SetOverride(report, "tcp.congestion", "BBR2");

        Assert.Equal(ProfileKind.Custom, vm.ActiveProfile);
        Assert.Equal("Disabled", vm.CustomOverrides["tcp.loopback_large_mtu"]);
        Assert.True(vm.HasPendingChanges);
        Assert.InRange(vm.AlignmentPercent, 0, 100);
    }

    [Fact]
    public void DnsViewModel_BuildPlanForAdapter_EmitsDualStackAndDoh_WhenEnabled()
    {
        var vm = new DnsViewModel { IncludeIpv6AndDoh = true };
        HostScanReport report = CreateSampleReport();
        IReadOnlyList<ChangePlanItem> items = vm.BuildPlanForAdapter(report.Adapters[0], report.OsInfo);

        Assert.Contains(items, i => i.ParameterId.EndsWith(".dns", StringComparison.Ordinal));
        Assert.Contains(items, i => i.ParameterId.EndsWith(".dns6", StringComparison.Ordinal));
        Assert.Contains(items, i => i.ParameterId.EndsWith(".doh", StringComparison.Ordinal));
    }

    [Fact]
    public void DiagnosticsViewModel_ValidatesBdp_And_ComparesBaseline()
    {
        var vm = new DiagnosticsViewModel();
        Assert.False(vm.TryCalculateBdp(-10, 20, 1500, out _, out _));
        Assert.False(vm.TryCalculateBdp(100, 20, 99999, out _, out _));
        Assert.True(vm.TryCalculateBdp(100, 40, 1500, out BdpResult? bdp, out _));
        Assert.NotNull(bdp);

        HostScanReport report = CreateSampleReport();
        vm.LastLatencySweep = new LatencySweepResult("1.1.1.1", 4, 4, 0, 15, 20.0, 25, 2.5);
        vm.CaptureBaseline("1.1.1.1", report.Adapters[0]);
        vm.LastLatencySweep = new LatencySweepResult("1.1.1.1", 4, 4, 0, 10, 12.0, 14, 1.0);
        BenchmarkComparisonReport? comp = vm.CompareWithCurrent("1.1.1.1", report.Adapters[0]);

        Assert.NotNull(comp);
        Assert.Equal(-8.0, comp!.AvgLatencyDeltaMs);
    }

    [Fact]
    public async Task SnapshotsViewModel_RefreshInspectDelete_And_BuildRevertPlan()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"fluentnet-vm-snap-{Guid.NewGuid():N}");
        try
        {
            var mgr = new SnapshotManager(tempDir);
            var item = new ChangePlanItem("reg.default_ttl", "Default TTL", "128", "64", "128", @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\DefaultTTL", ParameterSourceKind.Registry, true);
            var manifest = new SnapshotManifest("snap-20261202-010101", DateTimeOffset.UtcNow, "26100", "Optimal", new[] { item });
            string path = await mgr.SaveSnapshotAsync(manifest);

            var vm = new SnapshotsViewModel(mgr);
            IReadOnlyList<SnapshotEntryInfo> list = await vm.RefreshAsync();
            Assert.Single(list);
            Assert.True(list[0].IsVerified);

            SnapshotManifest? loaded = await vm.InspectAsync(path);
            Assert.NotNull(loaded);
            IReadOnlyList<ChangePlanItem> revert = SnapshotsViewModel.BuildRevertPlan(loaded!);
            Assert.Equal("64", revert[0].OldValue);
            Assert.Equal("128", revert[0].NewValue);

            await vm.DeleteAsync(path);
            Assert.Empty(vm.Snapshots);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
