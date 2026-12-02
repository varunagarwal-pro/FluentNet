using FluentNet.Core.Models;
using FluentNet.Core.Services;
using Xunit;

namespace FluentNet.Tests;

public sealed class SecurityAndIntegrityTests
{
    [Fact]
    public void ApplyEngine_AllowsNetworkingRegistryKeys_And_RejectsArbitraryHklmPaths()
    {
        Assert.True(ApplyEngine.IsAllowedRegistrySubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters"));
        Assert.True(ApplyEngine.IsAllowedRegistrySubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{11111111-1111-1111-1111-111111111111}"));
        Assert.False(ApplyEngine.IsAllowedRegistrySubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"));
        Assert.False(ApplyEngine.IsAllowedRegistrySubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\..\..\WinDefend"));
    }

    [Fact]
    public void ApplyEngine_NetshFallback_RejectsCommandInjection()
    {
        Assert.Equal("int tcp set global autotuninglevel=normal", ApplyEngine.BuildTcpNetshFallbackArgs("tcp.autotuning", "Normal"));
        Assert.Null(ApplyEngine.BuildTcpNetshFallbackArgs("tcp.autotuning", "normal & calc.exe"));
        Assert.Null(ApplyEngine.BuildTcpNetshFallbackArgs("tcp.initialrto", "999999"));
        Assert.Null(ApplyEngine.BuildTcpNetshFallbackArgs("tcp.congestion", "cubic; whoami"));
    }

    [Fact]
    public async Task ApplyEngine_ApplyPlanAsync_RejectsDisallowedRegistryAndInvalidDnsAndInvalidEnums()
    {
        var engine = new ApplyEngine();
        var items = new[]
        {
            new ChangePlanItem(
                "reg.evil",
                "Evil Run Key",
                "NotSet",
                "1",
                "NotSet",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run\Evil",
                ParameterSourceKind.Registry,
                false),
            new ChangePlanItem(
                "nic.{11111111-1111-1111-1111-111111111111}.dns",
                "DNS",
                "DHCP",
                "1.1.1.1 & calc.exe",
                "DHCP",
                "MSFT_NetClientDnsServerAddress[ifIndex=99999].ServerAddresses",
                ParameterSourceKind.Cim,
                false),
            new ChangePlanItem(
                "offload.rss",
                "RSS",
                "Enabled",
                "bogus_value",
                "Enabled",
                "MSFT_NetOffloadGlobalSetting.ReceiveSideScaling",
                ParameterSourceKind.Cim,
                false)
        };

        ApplyReport report = await engine.ApplyPlanAsync(items);

        Assert.False(report.AllSucceeded);
        Assert.Equal(3, report.Results.Count);
        Assert.All(report.Results, r => Assert.False(r.Succeeded));
        Assert.Contains("disallowed", report.Results[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Invalid IPv4 DNS", report.Results[1].Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Invalid offload value", report.Results[2].Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SnapshotManager_RejectsPathTraversalSnapshotIds_And_VerifiesSavedSnapshot()
    {
        Assert.True(SnapshotManager.IsSafeSnapshotId("snap-20261202-010000"));
        Assert.False(SnapshotManager.IsSafeSnapshotId("..\\..\\evil"));
        Assert.False(SnapshotManager.IsSafeSnapshotId("../evil"));
        Assert.False(SnapshotManager.IsSafeSnapshotId("snap/sub"));
        Assert.False(SnapshotManager.IsSafeSnapshotId("."));

        string tempDir = Path.Combine(Path.GetTempPath(), $"fn-snap-test-{Guid.NewGuid():N}");
        try
        {
            var mgr = new SnapshotManager(tempDir);
            var badManifest = new SnapshotManifest("..\\evil", DateTimeOffset.UtcNow, "26100", "Optimal", Array.Empty<ChangePlanItem>());
            await Assert.ThrowsAsync<ArgumentException>(() => mgr.SaveSnapshotAsync(badManifest));

            var goodItem = new ChangePlanItem("tcp.ecn", "ECN", "Disabled", "Enabled", "Disabled", "MSFT_NetTCPSetting.EcnCapability", ParameterSourceKind.Cim, false);
            var goodManifest = new SnapshotManifest("snap-20261202-010000", DateTimeOffset.UtcNow, "26100", "Optimal", new[] { goodItem });
            string savedPath = await mgr.SaveSnapshotAsync(goodManifest);

            Assert.True(await mgr.VerifySnapshotAsync(savedPath, 1));
            Assert.False(await mgr.VerifySnapshotAsync(savedPath, 2));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SnapshotManager_FallbackParser_PreservesPerNicGuidItems()
    {
        const string json = """
        {
          "snapshotId": "snap-guid-test",
          "createdAtUtc": "2026-12-02T00:00:00Z",
          "osBuild": "26100",
          "profileName": "Gaming",
          "items": [
            {
              "parameterId": "nic.{E60A0550-39FB-46E8-BABE-90F3E0912538}.tcpackfreq",
              "displayName": "[Wi-Fi] TcpAckFrequency",
              "oldValue": "NotSet",
              "newValue": "1",
              "windowsDefaultValue": "2",
              "exactPath": "HKEY_LOCAL_MACHINE\\SYSTEM\\CurrentControlSet\\Services\\Tcpip\\Parameters\\Interfaces\\{E60A0550-39FB-46E8-BABE-90F3E0912538}\\TcpAckFrequency",
              "sourceKind": "Registry",
              "requiresReboot": true
            }
          ]
        }
        """;

        SnapshotManifest? parsed = SnapshotManager.ParseManifestFallback(json);
        Assert.NotNull(parsed);
        Assert.Single(parsed!.Items);
        Assert.Equal("1", parsed.Items[0].NewValue);
        Assert.Equal("NotSet", parsed.Items[0].OldValue);
        Assert.Contains("{E60A0550-39FB-46E8-BABE-90F3E0912538}", parsed.Items[0].ExactPath);
        Assert.True(parsed.Items[0].RequiresReboot);
    }

    [Fact]
    public async Task ApplyEngine_BuildPartialRollbackItems_And_ApplyPlanWithVerifiedSnapshotAsync_VerifyAndRevertSucceededItems()
    {
        var item1 = new ChangePlanItem("tcp.ecn", "ECN", "Disabled", "Enabled", "Disabled", "MSFT_NetTCPSetting.EcnCapability", ParameterSourceKind.Cim, false);
        var item2 = new ChangePlanItem("reg.evil", "Evil", "NotSet", "1", "NotSet", @"HKEY_LOCAL_MACHINE\SOFTWARE\Evil\Key", ParameterSourceKind.Registry, false);
        var results = new[]
        {
            new ApplyItemResult("tcp.ecn", true, "OK"),
            new ApplyItemResult("reg.evil", false, "Blocked")
        };

        IReadOnlyList<ChangePlanItem> toRevert = ApplyEngine.BuildPartialRollbackItems(new[] { item1, item2 }, results);
        Assert.Single(toRevert);
        Assert.Equal("tcp.ecn", toRevert[0].ParameterId);
        Assert.Equal("Enabled", toRevert[0].OldValue);
        Assert.Equal("Disabled", toRevert[0].NewValue);

        string tempDir = Path.Combine(Path.GetTempPath(), $"fn-verify-test-{Guid.NewGuid():N}");
        try
        {
            var mgr = new SnapshotManager(tempDir);
            var engine = new ApplyEngine();
            var manifest = new SnapshotManifest("snap-verify-test", DateTimeOffset.UtcNow, "26100", "Optimal", new[] { item2 });
            ApplyReport report = await engine.ApplyPlanWithVerifiedSnapshotAsync(mgr, manifest);

            Assert.False(report.AllSucceeded);
            Assert.NotNull(report.SnapshotPath);
            Assert.True(File.Exists(report.SnapshotPath));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ScriptExporter_EscapesPowerShellInjection_PreservesApostropheName_EmitsDns_And_GeneratesRevert()
    {
        var dnsItem = new ChangePlanItem(
            "nic.{11111111-1111-1111-1111-111111111111}.dns",
            "[Wi-Fi] IPv4 DNS",
            "DHCP",
            "1.1.1.1,1.0.0.1",
            "DHCP",
            "MSFT_NetClientDnsServerAddress[ifIndex=7].ServerAddresses",
            ParameterSourceKind.Cim,
            false);

        var drvItem = new ChangePlanItem(
            "drv.{11111111-1111-1111-1111-111111111111}.*EEE",
            "[O'Brien NIC] EEE",
            "Enabled",
            "Disabled'; Start-Process calc #",
            "Enabled",
            "MSFT_NetAdapterAdvancedPropertySettingData[Name='O'Brien',RegistryKeyword='*EEE']",
            ParameterSourceKind.DriverAdvancedProperty,
            false);

        string applyPs1 = ScriptExporter.ExportPowerShellApplyScript(new[] { dnsItem, drvItem }, "Optimal");
        string revertPs1 = ScriptExporter.ExportPowerShellRevertScript(new[] { dnsItem, drvItem }, "Optimal");
        string revertReg = ScriptExporter.ExportRegistryRevertFile(new[]
        {
            new ChangePlanItem("reg.ecn", "Tcp1323Opts", "NotSet", "1", "NotSet", @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Tcp1323Opts", ParameterSourceKind.Registry, true)
        });

        Assert.Contains("Set-DnsClientServerAddress -InterfaceIndex 7 -ServerAddresses @('1.1.1.1', '1.0.0.1')", applyPs1);
        Assert.Contains("Set-DnsClientServerAddress -InterfaceIndex 7 -ResetServerAddresses", revertPs1);
        Assert.Contains("-Name 'O''Brien' -RegistryKeyword '*EEE' -DisplayValue 'Disabled''; Start-Process calc #'", applyPs1);
        Assert.Contains("\"Tcp1323Opts\"=-", revertReg);
    }

    [Fact]
    public void UpdateService_VerifyChecksumLine_IsFailClosed_And_SemVerPrereleaseLessThanStable()
    {
        const string shaA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string shaB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        string sums = $"{shaA}  FluentNet-v0.4.0-win-x64.zip\n{shaB}  FluentNet-Classic-v0.4.0-win-x64.zip\n";

        Assert.True(UpdateService.VerifyChecksumLine(sums, "FluentNet-v0.4.0-win-x64.zip", shaA));
        Assert.False(UpdateService.VerifyChecksumLine(sums, "FluentNet-v0.4.0-win-x64.zip", shaB));
        Assert.False(UpdateService.VerifyChecksumLine(sums, "missing.zip", shaA));
        Assert.True(UpdateService.CompareVersions("0.4.0", "0.4.0-rc.1") > 0);
        Assert.True(UpdateService.CompareVersions("0.4.0-rc.1", "0.4.0") < 0);
        Assert.True(UpdateService.IsTrustedGitHubHttpsUrl("https://github.com/varunagarwal-pro/FluentNet/releases/download/v0.4.0/FluentNet.zip"));
        Assert.False(UpdateService.IsTrustedGitHubHttpsUrl("http://evil.example/FluentNet.zip"));
        Assert.False(UpdateService.IsTrustedGitHubHttpsUrl("https://evilgithub.com/FluentNet.zip"));
    }

    [Fact]
    public void UpdateService_ParseGitHubReleaseJson_SkipsMalformedAssetUrl()
    {
        const string json = """
        {
          "tag_name": "v0.4.0",
          "html_url": "https://github.com/varunagarwal-pro/FluentNet/releases/tag/v0.4.0",
          "body": "Release \u002B notes",
          "assets": [
            { "name": "bad", "browser_download_url": "not a valid uri" },
            { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/varunagarwal-pro/FluentNet/releases/download/v0.4.0/SHA256SUMS.txt" }
          ]
        }
        """;

        UpdateCheckResult res = UpdateService.ParseGitHubReleaseJson("0.3.2", json, UpdateEdition.WinUI3);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, res.Status);
        Assert.Contains("+", res.ReleaseNotes);
        Assert.Equal("https://github.com/varunagarwal-pro/FluentNet/releases/download/v0.4.0/SHA256SUMS.txt", res.ChecksumsUrl);
    }

    [Fact]
    public void ProfileEngine_WindowsDefault_PreservesBuiltInMmcssKeys_And_CustomReturnsCurrent()
    {
        var os = new OsEnvironmentInfo("Windows 11 Pro", "24H2", 26100, 8, 16, true, true, true, true);
        var throttle = new NetworkParameterState("reg.network_throttling", "NetworkThrottlingIndex", "Gaming", "0xffffffff", "0x0000000a", @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex", ParameterSourceKind.Registry, ParameterSupportStatus.Supported, true);
        var resp = new NetworkParameterState("reg.system_responsiveness", "SystemResponsiveness", "Gaming", "0", "20", @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\SystemResponsiveness", ParameterSourceKind.Registry, ParameterSupportStatus.Supported, true);
        var ecn = new NetworkParameterState("tcp.ecn", "ECN", "General", "Enabled", "Disabled", "MSFT_NetTCPSetting[Internet].EcnCapability", ParameterSourceKind.Cim, ParameterSupportStatus.Supported, false);
        var report = new HostScanReport(DateTimeOffset.UtcNow, os, Array.Empty<NetworkAdapterInfo>(), new[] { throttle, resp, ecn });

        var engine = new ProfileEngine();
        IReadOnlyDictionary<string, string> defaults = engine.BuildTargetValues(ProfileKind.WindowsDefault, report, null);
        Assert.Equal("0x0000000a", defaults["reg.network_throttling"]);
        Assert.Equal("20", defaults["reg.system_responsiveness"]);

        IReadOnlyDictionary<string, string> custom = engine.BuildTargetValues(ProfileKind.Custom, report, null);
        Assert.Equal("Enabled", custom["tcp.ecn"]);
        Assert.Equal("0xffffffff", custom["reg.network_throttling"]);

        IReadOnlyDictionary<string, string> gamingSpeed = engine.BuildSpeedTierOverrides(500, preserveLowLatencyRsc: true);
        Assert.False(gamingSpeed.ContainsKey("offload.rsc"));
    }

    [Fact]
    public void CimTcpProvider_ExtractNetshFieldInTemplate_TargetsInternetSectionOnly()
    {
        const string sampleSupplemental = """
        TCP Supplemental Parameters
        ----------------------------------------------
        Template                       : Datacenter
        Min RTO                        : 20
        Congestion Control Provider    : dctcp

        Template                       : Internet
        Min RTO                        : 300
        Congestion Control Provider    : cubic
        """;

        Assert.Equal("cubic", CimTcpProvider.ExtractNetshFieldInTemplate(sampleSupplemental, "Internet", "Congestion Control Provider"));
        Assert.Equal("300", CimTcpProvider.ExtractNetshFieldInTemplate(sampleSupplemental, "Internet", "Min RTO"));
    }

    [Fact]
    public void IcmpDiagnosticsService_Reply32Struct_Is28Bytes()
    {
        Assert.Equal(28, IcmpDiagnosticsService.ReplyStructSizeBytes);
    }
}
