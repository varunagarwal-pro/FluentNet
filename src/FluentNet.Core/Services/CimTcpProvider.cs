using FluentNet.Core.Models;
#if !NET8_0_OR_GREATER
using System.Management;
#endif

namespace FluentNet.Core.Services;

public sealed class CimTcpProvider
{
    public const string StandardCimNamespace = @"root\StandardCimv2";

    public async Task<(IReadOnlyList<NetworkParameterState> Parameters, IReadOnlyDictionary<string, IReadOnlyList<AdapterAdvancedPropertyInfo>> AdapterAdvanced)> ReadAllAsync(
        CancellationToken cancellationToken = default)
    {
        Task<IReadOnlyList<NetworkParameterState>> tcpTask = Task.Run(() => ReadNetTcpSettings(cancellationToken), cancellationToken);
        Task<IReadOnlyList<NetworkParameterState>> offloadTask = Task.Run(() => ReadOffloadGlobalSettings(cancellationToken), cancellationToken);
        Task<NetworkParameterState?> loopbackTask = Task.Run(() => ReadLoopbackLargeMtu(cancellationToken), cancellationToken);
        Task<IReadOnlyDictionary<string, IReadOnlyList<AdapterAdvancedPropertyInfo>>> advTask = Task.Run(() => ReadAdapterAdvancedProperties(cancellationToken), cancellationToken);

        await Task.WhenAll(tcpTask, offloadTask, loopbackTask, advTask).ConfigureAwait(false);

        var combined = new List<NetworkParameterState>(tcpTask.Result.Count + offloadTask.Result.Count + 2);
        if (tcpTask.Result.Count > 0)
        {
            combined.AddRange(tcpTask.Result);
        }
        else
        {
            combined.AddRange(ReadNetshFallback(cancellationToken));
        }

        var existingIds = new HashSet<string>(combined.Select(p => p.Id), StringComparer.OrdinalIgnoreCase);
        foreach (NetworkParameterState off in offloadTask.Result)
        {
            if (existingIds.Add(off.Id))
            {
                combined.Add(off);
            }
        }

        if (loopbackTask.Result is not null)
        {
            combined.Add(loopbackTask.Result);
        }

        return (combined, advTask.Result);
    }

    private static NetworkParameterState? ReadLoopbackLargeMtu(CancellationToken cancellationToken)
    {
        try
        {
            string ipv4Global = RunNetsh("int ipv4 show global", cancellationToken);
            string? val = ExtractNetshField(ipv4Global, "Loopback Large MTU");
            if (val is not null && !string.IsNullOrWhiteSpace(val))
            {
                string normalized = val.Trim().StartsWith("dis", StringComparison.OrdinalIgnoreCase) ? "Disabled" : "Enabled";
                return new NetworkParameterState(
                    Id: "tcp.loopback_large_mtu",
                    DisplayName: "Loopback Large MTU (BBR2 Guard)",
                    Category: "General",
                    CurrentValue: normalized,
                    WindowsDefaultValue: "Enabled",
                    ExactPath: "MSFT_NetIPv4Protocol.LoopbackLargeMtu",
                    SourceKind: ParameterSourceKind.Netsh,
                    SupportStatus: ParameterSupportStatus.Supported,
                    RequiresReboot: false,
                    Description: "Disable on Win11 24H2+ when BBR2 is active to prevent localhost stalls");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"[FluentNet] ReadLoopbackLargeMtu skipped: {ex.Message}");
        }

        return null;
    }

    private static IReadOnlyList<NetworkParameterState> ReadNetshFallback(CancellationToken cancellationToken)
    {
        var list = new List<NetworkParameterState>();
        try
        {
            string globalOut = RunNetsh("int tcp show global", cancellationToken);
            string suppOut = RunNetsh("int tcp show supplemental", cancellationToken);
            string heurOut = RunNetsh("int tcp show heuristics", cancellationToken);

            AddCimParam(list, "tcp.autotuning", "TCP Window Auto-Tuning", "General",
                NormalizeAutoTuning(ExtractNetshField(globalOut, "Receive Window Auto-Tuning Level") ?? "Normal"),
                "Normal", "MSFT_NetTCPSetting[Internet].AutoTuningLevelLocal", false,
                "Dynamically scales TCP receive window for high-BDP links");

            AddCimParam(list, "tcp.heuristics", "Scaling Heuristics", "General",
                DecodeEnabledDisabled(ExtractNetshField(heurOut, "Window Scaling Heuristics") ?? "Disabled"),
                "Disabled", "MSFT_NetTCPSetting[Internet].ScalingHeuristics", false,
                "Disable so Windows won't silently downgrade auto-tuning");

            AddCimParam(list, "tcp.congestion", "Congestion Control Provider", "General",
                DecodeCongestion(ExtractNetshFieldInTemplate(suppOut, "Internet", "Congestion Control Provider") ?? ExtractNetshField(globalOut, "Add-On Congestion Control Provider") ?? "CUBIC"),
                "CUBIC", "MSFT_NetTCPSetting[Internet].CongestionProvider", false,
                "CUBIC standard; BBR2 enables Win11 24H2+ loopback guard");

            AddCimParam(list, "tcp.ecn", "ECN Capability", "General",
                DecodeDefaultEnabledDisabled(ExtractNetshField(globalOut, "ECN Capability") ?? "Disabled"),
                "Disabled", "MSFT_NetTCPSetting[Internet].EcnCapability", false,
                "Explicit Congestion Notification (RFC 3168)");

            AddCimParam(list, "tcp.timestamps", "TCP 1323 Timestamps", "General",
                DecodeDefaultEnabledDisabled(ExtractNetshField(globalOut, "Timestamps") ?? "Disabled"),
                "Disabled", "MSFT_NetTCPSetting[Internet].Timestamps", false,
                "Disable to save 12 bytes per packet header overhead");

            string? tfo = ExtractNetshField(globalOut, "TCP Fast Open");
            if (tfo is not null && !string.IsNullOrWhiteSpace(tfo))
            {
                AddCimParam(list, "tcp.fastopen", "TCP Fast Open (TFO)", "General",
                    DecodeEnabledDisabled(tfo), "Enabled",
                    "MSFT_NetTCPSetting[Internet].FastOpen", false,
                    "Reduces TCP handshake latency by sending data in SYN packets");
            }

            AddCimParam(list, "offload.rss", "Receive-Side Scaling (RSS)", "General",
                DecodeEnabledDisabled(ExtractNetshField(globalOut, "Receive-Side Scaling State") ?? "Enabled"),
                "Enabled", "MSFT_NetOffloadGlobalSetting.ReceiveSideScaling", false,
                "Distributes packet processing across multiple CPU cores");

            AddCimParam(list, "offload.rsc", "Receive Segment Coalescing (RSC)", "General",
                DecodeEnabledDisabled(ExtractNetshField(globalOut, "Receive Segment Coalescing State") ?? "Enabled"),
                "Enabled", "MSFT_NetOffloadGlobalSetting.ReceiveSegmentCoalescing", false,
                "Coalesces incoming TCP segments; disable in Gaming mode to lower jitter");

            AddCimParam(list, "tcp.maxsynretx", "Max SYN Retransmissions", "Advanced",
                ExtractNetshField(globalOut, "Max SYN Retransmissions") ?? "4",
                "4", "MSFT_NetTCPSetting[Internet].MaxSynRetransmissions", false,
                "Retries before failing unreachable handshake (2 optimal)");

            AddCimParam(list, "tcp.nonsackrtt", "NonSack Rtt Resiliency", "Advanced",
                DecodeEnabledDisabled(ExtractNetshField(globalOut, "Non Sack Rtt Resiliency") ?? "Disabled"),
                "Disabled", "MSFT_NetTCPSetting[Internet].NonSackRttResiliency", false,
                "Keep Disabled on modern SACK-capable networks");

            AddCimParam(list, "tcp.initialrto", "Initial RTO (ms)", "Advanced",
                ExtractNetshField(globalOut, "Initial RTO") ?? "3000",
                "3000", "MSFT_NetTCPSetting[Internet].InitialRtoMs", false,
                "Initial retransmission timeout (2000 optimal, 1000 gaming)");

            AddCimParam(list, "tcp.minrto", "Min RTO (ms)", "Advanced",
                ExtractNetshFieldInTemplate(suppOut, "Internet", "Min RTO") ?? "300",
                "300", "MSFT_NetTCPSetting[Internet].MinRtoMs", false,
                "Minimum retransmission floor (300ms safe baseline)");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"[FluentNet] ReadNetshFallback failed: {ex.Message}");
        }

        return list;
    }

    private static string RunNetsh(string args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "netsh",
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        });
        if (proc is null) return string.Empty;
        Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
        if (!proc.WaitForExit(3000))
        {
            try { proc.Kill(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[FluentNet] Failed to kill netsh: {ex.Message}"); }
            return string.Empty;
        }
        return outTask.GetAwaiter().GetResult();
    }

    public static string? ExtractNetshFieldInTemplate(string output, string templateName, string label)
    {
        bool inSection = false;
        foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string left = line.Substring(0, colon).Trim();
            string right = line.Substring(colon + 1).Trim();
            if (left.Equals("Template", StringComparison.OrdinalIgnoreCase))
            {
                inSection = right.Equals(templateName, StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (inSection && left.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return right;
            }
        }

        return ExtractNetshField(output, label);
    }

    private static string? ExtractNetshField(string output, string label)
    {
        foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string left = line.Substring(0, colon).Trim();
            if (left.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return line.Substring(colon + 1).Trim();
            }
        }
        return null;
    }

    private static IReadOnlyList<NetworkParameterState> ReadNetTcpSettings(CancellationToken cancellationToken)
    {
        var list = new List<NetworkParameterState>();
        try
        {
            // Use SELECT * so builds missing optional properties (e.g. FastOpen/HyStart/Prr) never throw WBEM_E_INVALID_QUERY.
            const string wql = "SELECT * FROM MSFT_NetTCPSetting WHERE SettingName='Internet'";
            foreach (Dictionary<string, string> row in QueryCim(wql, cancellationToken))
            {
                string template = row.TryGetValue("SettingName", out string? s) && !string.IsNullOrWhiteSpace(s) ? s : "Internet";

                AddCimParam(list, "tcp.autotuning", "TCP Window Auto-Tuning", "General",
                    DecodeAutoTuning(Get(row, "AutoTuningLevelLocal")), "Normal",
                    $"MSFT_NetTCPSetting[{template}].AutoTuningLevelLocal", false,
                    "Dynamically scales TCP receive window for high-BDP links");

                AddCimParam(list, "tcp.heuristics", "Scaling Heuristics", "General",
                    DecodeEnabledDisabled(Get(row, "ScalingHeuristics")), "Disabled",
                    $"MSFT_NetTCPSetting[{template}].ScalingHeuristics", false,
                    "Disable so Windows won't silently downgrade auto-tuning");

                AddCimParam(list, "tcp.congestion", "Congestion Control Provider", "General",
                    DecodeCongestion(Get(row, "CongestionProvider")), "CUBIC",
                    $"MSFT_NetTCPSetting[{template}].CongestionProvider", false,
                    "CUBIC standard; BBR2 enables Win11 24H2+ loopback guard");

                AddCimParam(list, "tcp.ecn", "ECN Capability", "General",
                    DecodeDefaultEnabledDisabled(Get(row, "EcnCapability")), "Disabled",
                    $"MSFT_NetTCPSetting[{template}].EcnCapability", false,
                    "Explicit Congestion Notification (RFC 3168)");

                AddCimParam(list, "tcp.timestamps", "TCP 1323 Timestamps", "General",
                    DecodeDefaultEnabledDisabled(Get(row, "Timestamps")), "Disabled",
                    $"MSFT_NetTCPSetting[{template}].Timestamps", false,
                    "Disable to save 12 bytes per packet header overhead");

                // Optional modern Win10/11 properties: only register if present on this OS build
                string tfoRaw = Get(row, "FastOpen");
                if (!string.IsNullOrWhiteSpace(tfoRaw))
                {
                    AddCimParam(list, "tcp.fastopen", "TCP Fast Open (TFO)", "General",
                        DecodeEnabledDisabled(tfoRaw), "Enabled",
                        $"MSFT_NetTCPSetting[{template}].FastOpen", false,
                        "Reduces TCP handshake latency by sending data in SYN packets");
                }

                string pacingRaw = Get(row, "PacingProfile");
                if (!string.IsNullOrWhiteSpace(pacingRaw))
                {
                    AddCimParam(list, "tcp.pacing", "TCP Pacing Profile", "Advanced",
                        DecodePacingProfile(pacingRaw), "Off",
                        $"MSFT_NetTCPSetting[{template}].PacingProfile", false,
                        "Paces outbound packet bursts to reduce micro-bufferbloat");
                }

                string hystartRaw = Get(row, "HyStart");
                if (!string.IsNullOrWhiteSpace(hystartRaw))
                {
                    AddCimParam(list, "tcp.hystart", "Hybrid Slow Start (HyStart)", "Advanced",
                        DecodeEnabledDisabled(hystartRaw), "Enabled",
                        $"MSFT_NetTCPSetting[{template}].HyStart", false,
                        "Detects safe slow-start exit point to prevent packet loss spikes");
                }

                string prrRaw = Get(row, "Prr");
                if (!string.IsNullOrWhiteSpace(prrRaw))
                {
                    AddCimParam(list, "tcp.prr", "Proportional Rate Reduction (PRR)", "Advanced",
                        DecodeEnabledDisabled(prrRaw), "Enabled",
                        $"MSFT_NetTCPSetting[{template}].Prr", false,
                        "RFC 6937 fast recovery algorithm for smoother loss recovery");
                }

                AddCimParam(list, "tcp.maxsynretx", "Max SYN Retransmissions", "Advanced",
                    Get(row, "MaxSynRetransmissions"), "4",
                    $"MSFT_NetTCPSetting[{template}].MaxSynRetransmissions", false,
                    "Retries before failing unreachable handshake (2 optimal)");

                AddCimParam(list, "tcp.nonsackrtt", "NonSack Rtt Resiliency", "Advanced",
                    DecodeEnabledDisabled(Get(row, "NonSackRttResiliency")), "Disabled",
                    $"MSFT_NetTCPSetting[{template}].NonSackRttResiliency", false,
                    "Keep Disabled on modern SACK-capable networks");

                AddCimParam(list, "tcp.initialrto", "Initial RTO (ms)", "Advanced",
                    Get(row, "InitialRtoMs"), "3000",
                    $"MSFT_NetTCPSetting[{template}].InitialRtoMs", false,
                    "Initial retransmission timeout (2000 optimal, 1000 gaming)");

                AddCimParam(list, "tcp.minrto", "Min RTO (ms)", "Advanced",
                    Get(row, "MinRtoMs"), "300",
                    $"MSFT_NetTCPSetting[{template}].MinRtoMs", false,
                    "Minimum retransmission floor (300ms safe baseline)");

                AddCimParam(list, "tcp.icw", "Initial Congestion Window (MSS)", "Advanced",
                    Get(row, "InitialCongestionWindowMss"), "10",
                    $"MSFT_NetTCPSetting[{template}].InitialCongestionWindowMss", false,
                    "Initial congestion window in MSS segments (10 RFC 6928 standard)");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"[FluentNet] ReadNetTcpSettings skipped: {ex.Message}");
        }

        return list;
    }

    private static IReadOnlyList<NetworkParameterState> ReadOffloadGlobalSettings(CancellationToken cancellationToken)
    {
        var list = new List<NetworkParameterState>();
        try
        {
            foreach (Dictionary<string, string> row in QueryCim("SELECT * FROM MSFT_NetOffloadGlobalSetting", cancellationToken))
            {
                AddCimParam(list, "offload.rss", "Receive-Side Scaling (RSS)", "General",
                    DecodeEnabledDisabled(Get(row, "ReceiveSideScaling")), "Enabled",
                    "MSFT_NetOffloadGlobalSetting.ReceiveSideScaling", false,
                    "Distributes packet processing across multiple CPU cores");

                AddCimParam(list, "offload.rsc", "Receive Segment Coalescing (RSC)", "General",
                    DecodeEnabledDisabled(Get(row, "ReceiveSegmentCoalescing")), "Enabled",
                    "MSFT_NetOffloadGlobalSetting.ReceiveSegmentCoalescing", false,
                    "Coalesces incoming TCP segments; disable in Gaming mode to lower jitter");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"[FluentNet] ReadOffloadGlobalSettings skipped: {ex.Message}");
        }

        return list;
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<AdapterAdvancedPropertyInfo>> ReadAdapterAdvancedProperties(CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, List<AdapterAdvancedPropertyInfo>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (Dictionary<string, string> row in QueryCim("SELECT Name, RegistryKeyword, DisplayName, DisplayValue, RegistryValue, ValidDisplayValues FROM MSFT_NetAdapterAdvancedPropertySettingData", cancellationToken))
            {
                if (!row.TryGetValue("Name", out string? alias) || string.IsNullOrWhiteSpace(alias))
                {
                    continue;
                }

                string keyword = Get(row, "RegistryKeyword");
                if (string.IsNullOrWhiteSpace(keyword))
                {
                    continue;
                }

                if (!map.TryGetValue(alias, out List<AdapterAdvancedPropertyInfo>? list))
                {
                    list = new List<AdapterAdvancedPropertyInfo>();
                    map[alias] = list;
                }

                string validRaw = Get(row, "ValidDisplayValues");
                IReadOnlyList<string>? validVals = string.IsNullOrWhiteSpace(validRaw)
                    ? null
                    : validRaw.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                list.Add(new AdapterAdvancedPropertyInfo(
                    RegistryKeyword: keyword,
                    DisplayName: Get(row, "DisplayName") is { Length: > 0 } dn ? dn : keyword,
                    DisplayValue: Get(row, "DisplayValue"),
                    RegistryValue: Get(row, "RegistryValue"),
                    ValidDisplayValues: validVals));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"[FluentNet] ReadAdapterAdvancedProperties skipped: {ex.Message}");
        }

        return map.ToDictionary(kvp => kvp.Key, kvp => (IReadOnlyList<AdapterAdvancedPropertyInfo>)kvp.Value, StringComparer.OrdinalIgnoreCase);
    }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<AdapterOffloadPropertyInfo>>> ReadAdapterOffloadSettingsAsync(
        CancellationToken cancellationToken = default)
        => Task.Run(() => ReadAdapterOffloadSettings(cancellationToken), cancellationToken);

    private static IReadOnlyDictionary<string, IReadOnlyList<AdapterOffloadPropertyInfo>> ReadAdapterOffloadSettings(CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, List<AdapterOffloadPropertyInfo>>(StringComparer.OrdinalIgnoreCase);
        void AddOffload(string alias, AdapterOffloadPropertyInfo item)
        {
            if (string.IsNullOrWhiteSpace(alias)) return;
            if (!map.TryGetValue(alias, out List<AdapterOffloadPropertyInfo>? list))
            {
                list = new List<AdapterOffloadPropertyInfo>();
                map[alias] = list;
            }
            list.Add(item);
        }

        string[] boolChoices = { "Enabled", "Disabled" };
        string[] checksumChoices = { "Disabled", "TxEnabled", "RxEnabled", "RxTxEnabled" };

        TryQueryOffloadClass("MSFT_NetAdapterLsoSettingData", cancellationToken, row =>
        {
            string name = Get(row, "Name");
            if (row.TryGetValue("IPv4Enabled", out string? v4) && !string.IsNullOrWhiteSpace(v4))
                AddOffload(name, new AdapterOffloadPropertyInfo("lso_v2_ipv4", "Large Send Offload v2 (IPv4)", "MSFT_NetAdapterLsoSettingData", "IPv4Enabled", DecodeEnabledDisabled(v4), boolChoices));
            if (row.TryGetValue("IPv6Enabled", out string? v6) && !string.IsNullOrWhiteSpace(v6))
                AddOffload(name, new AdapterOffloadPropertyInfo("lso_v2_ipv6", "Large Send Offload v2 (IPv6)", "MSFT_NetAdapterLsoSettingData", "IPv6Enabled", DecodeEnabledDisabled(v6), boolChoices));
        });

        TryQueryOffloadClass("MSFT_NetAdapterUsoSettingData", cancellationToken, row =>
        {
            string name = Get(row, "Name");
            if (row.TryGetValue("IPv4Enabled", out string? v4) && !string.IsNullOrWhiteSpace(v4))
                AddOffload(name, new AdapterOffloadPropertyInfo("uso_ipv4", "UDP Segmentation Offload (IPv4)", "MSFT_NetAdapterUsoSettingData", "IPv4Enabled", DecodeEnabledDisabled(v4), boolChoices));
            if (row.TryGetValue("IPv6Enabled", out string? v6) && !string.IsNullOrWhiteSpace(v6))
                AddOffload(name, new AdapterOffloadPropertyInfo("uso_ipv6", "UDP Segmentation Offload (IPv6)", "MSFT_NetAdapterUsoSettingData", "IPv6Enabled", DecodeEnabledDisabled(v6), boolChoices));
        });

        TryQueryOffloadClass("MSFT_NetAdapterRssSettingData", cancellationToken, row =>
        {
            string name = Get(row, "Name");
            if (row.TryGetValue("Enabled", out string? en) && !string.IsNullOrWhiteSpace(en))
                AddOffload(name, new AdapterOffloadPropertyInfo("rss", "Per-Adapter RSS", "MSFT_NetAdapterRssSettingData", "Enabled", DecodeEnabledDisabled(en), boolChoices));
        });

        TryQueryOffloadClass("MSFT_NetAdapterRscSettingData", cancellationToken, row =>
        {
            string name = Get(row, "Name");
            if (row.TryGetValue("IPv4Enabled", out string? v4) && !string.IsNullOrWhiteSpace(v4))
                AddOffload(name, new AdapterOffloadPropertyInfo("rsc_ipv4", "Per-Adapter RSC (IPv4)", "MSFT_NetAdapterRscSettingData", "IPv4Enabled", DecodeEnabledDisabled(v4), boolChoices));
            if (row.TryGetValue("IPv6Enabled", out string? v6) && !string.IsNullOrWhiteSpace(v6))
                AddOffload(name, new AdapterOffloadPropertyInfo("rsc_ipv6", "Per-Adapter RSC (IPv6)", "MSFT_NetAdapterRscSettingData", "IPv6Enabled", DecodeEnabledDisabled(v6), boolChoices));
        });

        TryQueryOffloadClass("MSFT_NetAdapterChecksumOffloadSettingData", cancellationToken, row =>
        {
            string name = Get(row, "Name");
            if (row.TryGetValue("TcpIPv4Enabled", out string? tcp4) && !string.IsNullOrWhiteSpace(tcp4))
                AddOffload(name, new AdapterOffloadPropertyInfo("checksum_tcp_ipv4", "TCP Checksum Offload (IPv4)", "MSFT_NetAdapterChecksumOffloadSettingData", "TcpIPv4Enabled", DecodeChecksumOffload(tcp4), checksumChoices));
            if (row.TryGetValue("UdpIPv4Enabled", out string? udp4) && !string.IsNullOrWhiteSpace(udp4))
                AddOffload(name, new AdapterOffloadPropertyInfo("checksum_udp_ipv4", "UDP Checksum Offload (IPv4)", "MSFT_NetAdapterChecksumOffloadSettingData", "UdpIPv4Enabled", DecodeChecksumOffload(udp4), checksumChoices));
        });

        return map.ToDictionary(kvp => kvp.Key, kvp => (IReadOnlyList<AdapterOffloadPropertyInfo>)kvp.Value, StringComparer.OrdinalIgnoreCase);
    }

    private static void TryQueryOffloadClass(string cimClass, CancellationToken cancellationToken, Action<Dictionary<string, string>> onRow)
    {
        try
        {
            foreach (Dictionary<string, string> row in QueryCim($"SELECT * FROM {cimClass}", cancellationToken))
            {
                onRow(row);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"[FluentNet] {cimClass} skipped: {ex.Message}");
        }
    }

    public static string DecodeChecksumOffload(string raw)
    {
        string t = raw.Trim();
        return t.ToLowerInvariant() switch
        {
            "0" or "disabled" => "Disabled",
            "1" or "txenabled" => "TxEnabled",
            "2" or "rxenabled" => "RxEnabled",
            "3" or "rxtxenabled" => "RxTxEnabled",
            _ => t
        };
    }

    private static string Get(Dictionary<string, string> row, string key)
        => row.TryGetValue(key, out string? v) ? v : string.Empty;

    public static string DecodeEnabledDisabled(string raw)
    {
        string t = raw.Trim();
        return t.ToLowerInvariant() switch
        {
            "0" or "disabled" or "disable" or "false" => "Disabled",
            "1" or "enabled" or "enable" or "true" => "Enabled",
            "2" or "default" => "Default",
            _ => t
        };
    }

    public static string DecodeDefaultEnabledDisabled(string raw) => DecodeEnabledDisabled(raw);

    public static string DecodeAutoTuning(string raw) => NormalizeAutoTuning(raw);

    public static string NormalizeAutoTuning(string raw)
    {
        string t = raw.Trim();
        return t.ToLowerInvariant() switch
        {
            "0" or "disabled" => "Disabled",
            "1" or "highlyrestricted" => "HighlyRestricted",
            "2" or "restricted" => "Restricted",
            "3" or "normal" => "Normal",
            "4" or "experimental" => "Experimental",
            _ => t
        };
    }

    public static string DecodeCongestion(string raw)
    {
        string t = raw.Trim();
        return t.ToLowerInvariant() switch
        {
            "0" or "default" => "Default",
            "1" or "none" => "None",
            "2" or "ctcp" => "CTCP",
            "4" or "dctcp" => "DCTCP",
            "5" or "cubic" => "CUBIC",
            "6" or "bbr2" => "BBR2",
            _ => t.ToUpperInvariant()
        };
    }

    public static string DecodePacingProfile(string raw)
    {
        string t = raw.Trim();
        return t.ToLowerInvariant() switch
        {
            "0" or "off" => "Off",
            "1" or "slowstart" => "SlowStart",
            "2" or "initialwindow" => "InitialWindow",
            "3" or "always" => "Always",
            _ => t
        };
    }

    private static void AddCimParam(
        List<NetworkParameterState> list,
        string id,
        string displayName,
        string category,
        string value,
        string defaultValue,
        string exactPath,
        bool requiresReboot,
        string? description = null)
    {
        bool found = !string.IsNullOrWhiteSpace(value);
        list.Add(new NetworkParameterState(
            Id: id,
            DisplayName: displayName,
            Category: category,
            CurrentValue: found ? value : "NotSet",
            WindowsDefaultValue: defaultValue,
            ExactPath: exactPath,
            SourceKind: ParameterSourceKind.Cim,
            SupportStatus: found ? ParameterSupportStatus.Supported : ParameterSupportStatus.NotSet,
            RequiresReboot: requiresReboot,
            Description: description));
    }

    private static IEnumerable<Dictionary<string, string>> QueryCim(string wqlQuery, CancellationToken cancellationToken)
    {
#if NET8_0_OR_GREATER
        return NativeWmiClient.Query(StandardCimNamespace, wqlQuery, cancellationToken);
#else
        using var searcher = new ManagementObjectSearcher(StandardCimNamespace, wqlQuery);
        foreach (ManagementBaseObject obj in searcher.Get())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (PropertyData prop in obj.Properties)
            {
                dict[prop.Name] = FormatValue(prop.Value);
            }
            yield return dict;
        }
#endif
    }

#if !NET8_0_OR_GREATER
    private static string FormatValue(object? val)
    {
        if (val is null)
        {
            return string.Empty;
        }

        if (val is Array arr)
        {
            return string.Join("|", arr.Cast<object>().Select(x => x?.ToString() ?? string.Empty));
        }

        return val.ToString() ?? string.Empty;
    }
#endif
}
