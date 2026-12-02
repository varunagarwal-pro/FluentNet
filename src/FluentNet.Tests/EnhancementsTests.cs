using FluentNet.Core.Models;
using FluentNet.Core.Services;
using Xunit;

namespace FluentNet.Tests;

public sealed class EnhancementsTests
{
    [Fact]
    public void CimTcpProvider_DecodesChecksumOffload_And_BuildsAdapterOffloadParameters()
    {
        Assert.Equal("Disabled", CimTcpProvider.DecodeChecksumOffload("0"));
        Assert.Equal("TxEnabled", CimTcpProvider.DecodeChecksumOffload("1"));
        Assert.Equal("RxEnabled", CimTcpProvider.DecodeChecksumOffload("2"));
        Assert.Equal("RxTxEnabled", CimTcpProvider.DecodeChecksumOffload("3"));

        var raw = new Dictionary<string, IReadOnlyList<AdapterOffloadPropertyInfo>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Wi-Fi"] = new[]
            {
                new AdapterOffloadPropertyInfo("lso_v2_ipv4", "Large Send Offload v2 (IPv4)", "MSFT_NetAdapterLsoSettingData", "IPv4Enabled", "Enabled", new[] { "Enabled", "Disabled" }),
                new AdapterOffloadPropertyInfo("checksum_tcp_ipv4", "TCP Checksum Offload (IPv4)", "MSFT_NetAdapterChecksumOffloadSettingData", "TcpIPv4Enabled", "RxTxEnabled", new[] { "Disabled", "TxEnabled", "RxEnabled", "RxTxEnabled" })
            }
        };

        var nic = new NetworkAdapterInfo("Wi-Fi", "Intel BE200", "{11111111-1111-1111-1111-111111111111}", 2, AdapterMediaKind.WiFi, 1000, 1500, true, false, "192.168.0.10", null, Array.Empty<AdapterAdvancedPropertyInfo>());
        IReadOnlyList<NetworkParameterState> states = HostScanner.BuildAdapterOffloadParameters(nic, raw);

        Assert.Equal(2, states.Count);
        Assert.Equal("nic.{11111111-1111-1111-1111-111111111111}.offload.lso_v2_ipv4", states[0].Id);
        Assert.Equal("MSFT_NetAdapterLsoSettingData[Name='Wi-Fi'].IPv4Enabled", states[0].ExactPath);
        Assert.Equal("RxTxEnabled", states[1].CurrentValue);
    }

    [Fact]
    public void ApplyEngine_TryParseAdapterOffloadCimTarget_ValidatesAllowlistAndEncodesValues()
    {
        var lsoItem = new ChangePlanItem(
            "nic.{11111111-1111-1111-1111-111111111111}.offload.lso_v2_ipv4",
            "[O'Brien] LSO v2 IPv4",
            "Enabled",
            "Disabled",
            "Enabled",
            "MSFT_NetAdapterLsoSettingData[Name='O'Brien'].IPv4Enabled",
            ParameterSourceKind.Cim,
            false);

        Assert.True(ApplyEngine.TryParseAdapterOffloadCimTarget(lsoItem, out string wql, out string prop, out object val));
        Assert.Equal(@"SELECT * FROM MSFT_NetAdapterLsoSettingData WHERE Name='O\'Brien'", wql);
        Assert.Equal("IPv4Enabled", prop);
        Assert.Equal(false, val);

        var csumItem = new ChangePlanItem(
            "nic.{11111111-1111-1111-1111-111111111111}.offload.checksum_tcp_ipv4",
            "[Wi-Fi] TCP Checksum IPv4",
            "RxTxEnabled",
            "TxEnabled",
            "RxTxEnabled",
            "MSFT_NetAdapterChecksumOffloadSettingData[Name='Wi-Fi'].TcpIPv4Enabled",
            ParameterSourceKind.Cim,
            false);

        Assert.True(ApplyEngine.TryParseAdapterOffloadCimTarget(csumItem, out string cwql, out string cprop, out object cval));
        Assert.Equal("SELECT * FROM MSFT_NetAdapterChecksumOffloadSettingData WHERE Name='Wi-Fi'", cwql);
        Assert.Equal("TcpIPv4Enabled", cprop);
        Assert.Equal((uint)1, cval);

        var evilItem = lsoItem with { ExactPath = "Win32_Process[Name='Wi-Fi'].IPv4Enabled" };
        Assert.False(ApplyEngine.TryParseAdapterOffloadCimTarget(evilItem, out _, out _, out _));
    }

    [Fact]
    public void ScriptExporter_EmitsPerAdapterOffloadCmdlets_WithEscapedAdapterName()
    {
        var items = new[]
        {
            new ChangePlanItem("nic.{1}.offload.lso_v2_ipv4", "LSO", "Enabled", "Disabled", "Enabled", "MSFT_NetAdapterLsoSettingData[Name='O'Brien'].IPv4Enabled", ParameterSourceKind.Cim, false),
            new ChangePlanItem("nic.{1}.offload.uso_ipv4", "USO", "Disabled", "Enabled", "Enabled", "MSFT_NetAdapterUsoSettingData[Name='O'Brien'].IPv4Enabled", ParameterSourceKind.Cim, false),
            new ChangePlanItem("nic.{1}.offload.rss", "RSS", "Disabled", "Enabled", "Enabled", "MSFT_NetAdapterRssSettingData[Name='O'Brien'].Enabled", ParameterSourceKind.Cim, false),
            new ChangePlanItem("nic.{1}.offload.rsc_ipv4", "RSC", "Enabled", "Disabled", "Enabled", "MSFT_NetAdapterRscSettingData[Name='O'Brien'].IPv4Enabled", ParameterSourceKind.Cim, false),
            new ChangePlanItem("nic.{1}.offload.checksum_tcp_ipv4", "Checksum", "RxTxEnabled", "TxEnabled", "RxTxEnabled", "MSFT_NetAdapterChecksumOffloadSettingData[Name='O'Brien'].TcpIPv4Enabled", ParameterSourceKind.Cim, false)
        };

        string ps1 = ScriptExporter.ExportPowerShellApplyScript(items, "Custom");
        Assert.Contains("Disable-NetAdapterLso -Name 'O''Brien' -IPv4", ps1);
        Assert.Contains("Enable-NetAdapterUso -Name 'O''Brien' -IPv4", ps1);
        Assert.Contains("Enable-NetAdapterRss -Name 'O''Brien'", ps1);
        Assert.Contains("Disable-NetAdapterRsc -Name 'O''Brien' -IPv4", ps1);
        Assert.Contains("Set-NetAdapterChecksumOffload -Name 'O''Brien' -TcpIPv4 TxEnabled", ps1);
    }

    [Fact]
    public void DnsOptimizerService_PresetsIncludeIpv6AndDoh_And_BuildsDualStackPlan()
    {
        DnsPreset cf = DnsOptimizerService.Presets.First(p => p.Name == "Cloudflare");
        Assert.Equal("2606:4700:4700::1111", cf.PrimaryIpv6);
        Assert.Equal("https://cloudflare-dns.com/dns-query", cf.DohTemplate);

        var nic = new NetworkAdapterInfo("Wi-Fi", "Intel", "{11111111-1111-1111-1111-111111111111}", 7, AdapterMediaKind.WiFi, 1000, 1500, true, false, "192.168.0.10", null, Array.Empty<AdapterAdvancedPropertyInfo>());
        IReadOnlyList<ChangePlanItem> plan = DnsOptimizerService.BuildDnsPlanItems(nic, cf, includeIpv6: true, includeDoh: true);

        Assert.Equal(3, plan.Count);
        Assert.Contains(plan, i => i.ParameterId.EndsWith(".dns") && i.NewValue == "1.1.1.1,1.0.0.1");
        Assert.Contains(plan, i => i.ParameterId.EndsWith(".dns6") && i.NewValue == "2606:4700:4700::1111,2606:4700:4700::1001");
        Assert.Contains(plan, i => i.ParameterId.EndsWith(".doh") && i.NewValue.Contains("https://cloudflare-dns.com/dns-query"));
    }

    [Fact]
    public void ApplyEngine_ValidatesIpv6Dns_Ipv6Mtu_And_DohTemplates()
    {
        Assert.True(ApplyEngine.TryParseDohSetting("1.1.1.1,2606:4700:4700::1111|https://cloudflare-dns.com/dns-query", out string[] servers, out string? template));
        Assert.Equal(2, servers.Length);
        Assert.Equal("https://cloudflare-dns.com/dns-query", template);

        Assert.False(ApplyEngine.TryParseDohSetting("1.1.1.1|http://insecure.example/dns-query", out _, out _));
        Assert.False(ApplyEngine.TryParseDohSetting("1.1.1.1 & calc.exe|https://cloudflare-dns.com/dns-query", out _, out _));
        Assert.True(ApplyEngine.IsValidIpv6AddressList("2606:4700:4700::1111, 2606:4700:4700::1001", out string[] v6));
        Assert.Equal(2, v6.Length);
        Assert.False(ApplyEngine.IsValidIpv6AddressList("1.1.1.1", out _));
    }

    [Fact]
    public void ScriptExporter_EmitsIpv6Mtu_Ipv6Dns_And_DohCmdlets()
    {
        var items = new[]
        {
            new ChangePlanItem("nic.{1}.mtu6", "IPv6 MTU", "1500", "1480", "1500", "MSFT_NetIPInterface[ifIndex=7,AddressFamily=23].NlMtu", ParameterSourceKind.Cim, false),
            new ChangePlanItem("nic.{1}.dns6", "IPv6 DNS", "DHCP", "2606:4700:4700::1111,2606:4700:4700::1001", "DHCP", "MSFT_NetClientDnsServerAddress[ifIndex=7,AddressFamily=23].ServerAddresses", ParameterSourceKind.Cim, false),
            new ChangePlanItem("nic.{1}.doh", "DoH", "Disabled", "1.1.1.1|https://cloudflare-dns.com/dns-query", "Disabled", "MSFT_DNSClientDohServerAddress[ifIndex=7].DohTemplate", ParameterSourceKind.Netsh, false)
        };

        string ps1 = ScriptExporter.ExportPowerShellApplyScript(items, "Custom");
        Assert.Contains("Set-NetIPInterface -InterfaceIndex 7 -AddressFamily IPv6 -NlMtuBytes 1480", ps1);
        Assert.Contains("Set-DnsClientServerAddress -InterfaceIndex 7 -ServerAddresses @('2606:4700:4700::1111', '2606:4700:4700::1001')", ps1);
        Assert.Contains("Add-DnsClientDohServerAddress -ServerAddress '1.1.1.1' -DohTemplate 'https://cloudflare-dns.com/dns-query'", ps1);
    }

    [Fact]
    public void IcmpDiagnosticsService_GradeBufferbloat_And_ComputeBufferbloatResult()
    {
        Assert.Equal("A+", IcmpDiagnosticsService.GradeBufferbloat(3.2));
        Assert.Equal("A", IcmpDiagnosticsService.GradeBufferbloat(12.0));
        Assert.Equal("B", IcmpDiagnosticsService.GradeBufferbloat(24.5));
        Assert.Equal("C", IcmpDiagnosticsService.GradeBufferbloat(45.0));
        Assert.Equal("D", IcmpDiagnosticsService.GradeBufferbloat(110.0));
        Assert.Equal("F", IcmpDiagnosticsService.GradeBufferbloat(210.0));

        BufferbloatResult res = IcmpDiagnosticsService.ComputeBufferbloatResult(
            "1.1.1.1",
            idleRtts: new[] { 4.0, 5.0, 6.0, 5.0 },
            loadedRtts: new[] { 12.0, 14.0, 16.0, 20.0 },
            bytesTransferred: 25_000_000,
            elapsedSeconds: 2.0);

        Assert.Equal(5.0, res.IdleMedianMs);
        Assert.Equal(15.0, res.LoadedMedianMs);
        Assert.Equal(10.0, res.LoadedDeltaMs);
        Assert.Equal(100.0, res.ThroughputMbps);
        Assert.Equal("A", res.Grade);
    }

    [Fact]
    public void BenchmarkComparisonService_ComputesDeltas_And_ExportsMarkdownAndJson()
    {
        var before = new BenchmarkSnapshot(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            "1.1.1.1",
            1480,
            new LatencySweepResult("1.1.1.1", 4, 4, 0, 14, 18.5, 24, 3.2),
            null,
            new[] { "192.168.0.1" });

        var after = new BenchmarkSnapshot(
            DateTimeOffset.UtcNow,
            "1.1.1.1",
            1500,
            new LatencySweepResult("1.1.1.1", 4, 4, 0, 10, 12.0, 14, 1.1),
            null,
            new[] { "1.1.1.1", "1.0.0.1" });

        BenchmarkComparisonReport report = BenchmarkComparisonService.Compare(before, after);
        Assert.Equal(-6.5, report.AvgLatencyDeltaMs);
        Assert.Equal(-2.1, report.JitterDeltaMs);
        Assert.Equal(20, report.MtuDeltaBytes);

        string md = BenchmarkComparisonService.ExportMarkdown(report);
        string json = BenchmarkComparisonService.ExportJson(report);

        Assert.Contains("| Avg Latency (ms) | 18.5 | 12 | -6.5 |", md);
        Assert.Contains("\"avgLatencyDeltaMs\": -6.5", json);
    }

    [Fact]
    public void ApplyEngine_TryBuildStackRepairArgs_EnforcesStrictAllowlist_And_ScriptExporterEmitsRepair()
    {
        var winsock = new ChangePlanItem("repair.winsock_reset", "Winsock Reset", "Current", "Execute", "Current", "netsh winsock reset", ParameterSourceKind.Netsh, true);
        var tcpip = new ChangePlanItem("repair.tcpip_reset", "TCP/IP Stack Reset", "Current", "Execute", "Current", "netsh int ip reset", ParameterSourceKind.Netsh, true);
        var cycle = new ChangePlanItem("repair.adapter_cycle", "Cycle Adapter", "Up", "Execute", "Up", "MSFT_NetAdapter[Name='O'Brien'].Restart", ParameterSourceKind.Netsh, false);
        var evil = new ChangePlanItem("repair.winsock_reset", "Evil", "Current", "Execute & calc.exe", "Current", "netsh winsock reset", ParameterSourceKind.Netsh, true);

        Assert.True(ApplyEngine.TryBuildStackRepairArgs(winsock, out string wsArgs));
        Assert.Equal("winsock reset", wsArgs);
        Assert.True(ApplyEngine.TryBuildStackRepairArgs(tcpip, out string ipArgs));
        Assert.Equal("int ip reset", ipArgs);
        Assert.False(ApplyEngine.TryBuildStackRepairArgs(evil, out _));

        string ps1 = ScriptExporter.ExportPowerShellApplyScript(new[] { winsock, tcpip, cycle }, "Repair");
        Assert.Contains("netsh winsock reset", ps1);
        Assert.Contains("netsh int ip reset", ps1);
        Assert.Contains("Restart-NetAdapter -Name 'O''Brien'", ps1);
    }

    [Fact]
    public async Task CimTcpProvider_NativeWmiQuery_ReadsLiveTcpAndAdapterData()
    {
        var provider = new CimTcpProvider();
        var (parameters, adapterAdvanced) = await provider.ReadAllAsync();

        Assert.NotEmpty(parameters);
        Assert.Contains(parameters, p => p.Id == "tcp.congestion" && p.SourceKind == ParameterSourceKind.Cim);
        Assert.Contains(parameters, p => p.Id == "tcp.icw");
        Assert.NotEmpty(adapterAdvanced);

        var offloads = await provider.ReadAdapterOffloadSettingsAsync();
        Assert.NotEmpty(offloads);
    }
}
