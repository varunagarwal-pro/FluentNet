using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentNet.Core.Models;

namespace FluentNet.Core.Services;

public static class ScriptExporter
{
    public static string ExportPowerShellApplyScript(IReadOnlyList<ChangePlanItem> items, string profileName)
        => ExportPowerShellScript(items, profileName, isRevert: false);

    public static string ExportPowerShellRevertScript(IReadOnlyList<ChangePlanItem> items, string profileName)
    {
        var reverted = items.Select(i => i with { OldValue = i.NewValue, NewValue = i.OldValue }).ToList();
        return ExportPowerShellScript(reverted, profileName, isRevert: true);
    }

    public static string ExportRegistryRevertFile(IReadOnlyList<ChangePlanItem> items)
    {
        var reverted = items.Select(i => i with { OldValue = i.NewValue, NewValue = i.OldValue }).ToList();
        return ExportRegistryFile(reverted);
    }

    private static string ExportPowerShellScript(IReadOnlyList<ChangePlanItem> items, string profileName, bool isRevert)
    {
        var sb = new StringBuilder();
        sb.AppendLine(isRevert ? "# FluentNet Auditable Revert Script" : "# FluentNet Auditable Apply Script");
        sb.AppendLine($"# Profile: {SanitizeComment(profileName)}");
        sb.AppendLine($"# Generated: {DateTimeOffset.UtcNow:O}");
        sb.AppendLine("# Run as Administrator");
        sb.AppendLine();

        foreach (ChangePlanItem item in items)
        {
            sb.AppendLine($"# {SanitizeComment(item.DisplayName)}: {SanitizeComment(item.OldValue)} -> {SanitizeComment(item.NewValue)} (Default: {SanitizeComment(item.WindowsDefaultValue)})");
            switch (item.SourceKind)
            {
                case ParameterSourceKind.Registry:
                    int lastSlash = item.ExactPath.LastIndexOf('\\');
                    if (lastSlash > 0)
                    {
                        string keyPath = EscPs(item.ExactPath.Substring(0, lastSlash).Replace("HKEY_LOCAL_MACHINE\\", "HKLM:\\"));
                        string valueName = EscPs(item.ExactPath.Substring(lastSlash + 1));
                        if (string.Equals(item.NewValue, "NotSet", StringComparison.OrdinalIgnoreCase))
                        {
                            sb.AppendLine($"Remove-ItemProperty -Path '{keyPath}' -Name '{valueName}' -ErrorAction SilentlyContinue");
                        }
                        else if (ApplyEngine.TryParseDword(item.NewValue, out int dwordVal))
                        {
                            string literal = item.NewValue.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                                ? $"0x{unchecked((uint)dwordVal):x8}"
                                : unchecked((uint)dwordVal).ToString();
                            sb.AppendLine($"New-Item -Path '{keyPath}' -Force | Out-Null");
                            sb.AppendLine($"Set-ItemProperty -Path '{keyPath}' -Name '{valueName}' -Value {literal} -Type DWord");
                        }
                        else
                        {
                            sb.AppendLine($"# Skipped invalid DWORD value: {SanitizeComment(item.NewValue)}");
                        }
                    }
                    break;

                case ParameterSourceKind.Netsh:
                    if (item.ParameterId == "tcp.loopback_large_mtu")
                    {
                        if (string.Equals(item.NewValue, "Disabled", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(item.NewValue, "Disable", StringComparison.OrdinalIgnoreCase) ||
                            item.NewValue == "0")
                        {
                            sb.AppendLine("netsh int ipv4 set global loopbacklargemtu=disable");
                            sb.AppendLine("netsh int ipv6 set global loopbacklargemtu=disable");
                        }
                        else if (string.Equals(item.NewValue, "Enabled", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(item.NewValue, "Enable", StringComparison.OrdinalIgnoreCase) ||
                                 item.NewValue == "1")
                        {
                            sb.AppendLine("netsh int ipv4 set global loopbacklargemtu=enable");
                            sb.AppendLine("netsh int ipv6 set global loopbacklargemtu=enable");
                        }
                        else
                        {
                            sb.AppendLine($"# Skipped invalid loopbacklargemtu value: {SanitizeComment(item.NewValue)}");
                        }
                    }
                    else if (item.ParameterId.StartsWith("nic.", StringComparison.OrdinalIgnoreCase) &&
                             item.ParameterId.EndsWith(".doh", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Equals(item.NewValue, "Disabled", StringComparison.OrdinalIgnoreCase))
                        {
                            if (ApplyEngine.TryParseDohSetting(item.OldValue, out string[] oldServers, out _))
                            {
                                foreach (string s in oldServers)
                                {
                                    sb.AppendLine($"Remove-DnsClientDohServerAddress -ServerAddress '{EscPs(s)}' -ErrorAction SilentlyContinue");
                                }
                            }
                        }
                        else if (ApplyEngine.TryParseDohSetting(item.NewValue, out string[] dohServers, out string? tpl))
                        {
                            foreach (string s in dohServers)
                            {
                                sb.AppendLine($"Add-DnsClientDohServerAddress -ServerAddress '{EscPs(s)}' -DohTemplate '{EscPs(tpl!)}' -AllowFallbackToUdp $false -AutoUpgrade $true");
                            }
                        }
                        else
                        {
                            sb.AppendLine($"# Skipped invalid DoH value: {SanitizeComment(item.NewValue)}");
                        }
                    }
                    else if (item.ParameterId.StartsWith("repair.", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Equals(item.ParameterId, "repair.adapter_cycle", StringComparison.OrdinalIgnoreCase))
                        {
                            int ns = item.ExactPath.IndexOf("[Name='", StringComparison.Ordinal);
                            int ne = ns >= 0 ? item.ExactPath.IndexOf("'].Restart", ns + 7, StringComparison.Ordinal) : -1;
                            if (ns >= 0 && ne > ns + 7 && string.Equals(item.NewValue.Trim(), "Execute", StringComparison.OrdinalIgnoreCase))
                            {
                                string repairAlias = EscPs(item.ExactPath.Substring(ns + 7, ne - (ns + 7)));
                                sb.AppendLine($"Restart-NetAdapter -Name '{repairAlias}' -Confirm:$false");
                            }
                        }
                        else if (ApplyEngine.TryBuildStackRepairArgs(item, out string repairArgs))
                        {
                            sb.AppendLine($"netsh {repairArgs}");
                        }
                    }
                    else
                    {
                        string? args = ApplyEngine.BuildTcpNetshFallbackArgs(item.ParameterId, item.NewValue);
                        if (!string.IsNullOrWhiteSpace(args))
                        {
                            sb.AppendLine($"netsh {args}");
                        }
                    }
                    break;

                case ParameterSourceKind.Cim:
                    EmitCimPowerShell(sb, item);
                    break;

                case ParameterSourceKind.DriverAdvancedProperty:
                    sb.AppendLine($"# NIC Driver Property: {SanitizeComment(item.ExactPath)}");
                    string? alias = ExtractField(item.ExactPath, "Name");
                    string? kw = ExtractField(item.ExactPath, "RegistryKeyword");
                    if (!string.IsNullOrWhiteSpace(alias) && !string.IsNullOrWhiteSpace(kw))
                    {
                        sb.AppendLine($"Set-NetAdapterAdvancedProperty -Name '{EscPs(alias!)}' -RegistryKeyword '{EscPs(kw!)}' -DisplayValue '{EscPs(item.NewValue)}'");
                    }
                    break;
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static void EmitCimPowerShell(StringBuilder sb, ChangePlanItem item)
    {
        if (item.ParameterId.StartsWith("nic.", StringComparison.OrdinalIgnoreCase) &&
            (item.ParameterId.EndsWith(".mtu", StringComparison.OrdinalIgnoreCase) ||
             item.ParameterId.EndsWith(".mtu6", StringComparison.OrdinalIgnoreCase)))
        {
            bool isIpv6 = item.ParameterId.EndsWith(".mtu6", StringComparison.OrdinalIgnoreCase);
            uint minMtu = isIpv6 ? 1280u : 576u;
            string family = isIpv6 ? "IPv6" : "IPv4";
            if (TryExtractIfIndex(item.ExactPath, out uint idx) && uint.TryParse(item.NewValue, out uint mtu) && mtu >= minMtu && mtu <= 9000)
            {
                sb.AppendLine($"Set-NetIPInterface -InterfaceIndex {idx} -AddressFamily {family} -NlMtuBytes {mtu}");
            }
            else
            {
                sb.AppendLine($"# Skipped invalid {family} MTU command: {SanitizeComment(item.NewValue)}");
            }
            return;
        }

        if (item.ParameterId.StartsWith("nic.", StringComparison.OrdinalIgnoreCase) &&
            (item.ParameterId.EndsWith(".dns", StringComparison.OrdinalIgnoreCase) ||
             item.ParameterId.EndsWith(".dns6", StringComparison.OrdinalIgnoreCase)))
        {
            if (!TryExtractIfIndex(item.ExactPath, out uint idx))
            {
                sb.AppendLine($"# Skipped DNS command (missing ifIndex): {SanitizeComment(item.ExactPath)}");
                return;
            }

            if (string.Equals(item.NewValue, "DHCP", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(item.NewValue))
            {
                sb.AppendLine($"Set-DnsClientServerAddress -InterfaceIndex {idx} -ResetServerAddresses");
                return;
            }

            bool isIpv6 = item.ParameterId.EndsWith(".dns6", StringComparison.OrdinalIgnoreCase);
            AddressFamily expectedFamily = isIpv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
            string[] ips = item.NewValue.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => IPAddress.TryParse(s, out IPAddress? ip) && ip.AddressFamily == expectedFamily)
                .ToArray();

            if (ips.Length == 0)
            {
                sb.AppendLine($"# Skipped invalid DNS server list: {SanitizeComment(item.NewValue)}");
                return;
            }

            string formatted = string.Join(", ", ips.Select(ip => $"'{ip}'"));
            sb.AppendLine($"Set-DnsClientServerAddress -InterfaceIndex {idx} -ServerAddresses @({formatted})");
            return;
        }

        if (item.ParameterId.StartsWith("nic.", StringComparison.OrdinalIgnoreCase) &&
            item.ParameterId.IndexOf(".offload.", StringComparison.OrdinalIgnoreCase) > 0)
        {
            EmitPerAdapterOffloadPowerShell(sb, item);
            return;
        }

        string safeToken = SafeAlphaNumToken(item.NewValue);
        if (string.IsNullOrEmpty(safeToken))
        {
            sb.AppendLine($"# Skipped invalid CIM value: {SanitizeComment(item.NewValue)}");
            return;
        }

        string cmd = item.ParameterId.ToLowerInvariant() switch
        {
            "offload.rss" => $"Set-NetOffloadGlobalSetting -ReceiveSideScaling {safeToken}",
            "offload.rsc" => $"Set-NetOffloadGlobalSetting -ReceiveSegmentCoalescing {safeToken}",
            "tcp.autotuning" => $"Set-NetTCPSetting -SettingName Internet -AutoTuningLevelLocal {safeToken}",
            "tcp.heuristics" => $"Set-NetTCPSetting -SettingName Internet -ScalingHeuristics {safeToken}",
            "tcp.congestion" => $"netsh int tcp set supplemental template=Internet congestionprovider={safeToken.ToLowerInvariant()}",
            "tcp.ecn" => $"Set-NetTCPSetting -SettingName Internet -EcnCapability {safeToken}",
            "tcp.timestamps" => $"Set-NetTCPSetting -SettingName Internet -Timestamps {safeToken}",
            "tcp.fastopen" => $"Set-NetTCPSetting -SettingName Internet -FastOpen {safeToken}",
            "tcp.pacing" => $"Set-NetTCPSetting -SettingName Internet -PacingProfile {safeToken}",
            "tcp.hystart" => $"Set-NetTCPSetting -SettingName Internet -HyStart {safeToken}",
            "tcp.prr" => $"Set-NetTCPSetting -SettingName Internet -Prr {safeToken}",
            "tcp.maxsynretx" => $"netsh int tcp set global maxsynretransmissions={safeToken}",
            "tcp.nonsackrtt" => $"netsh int tcp set global nonsackrttresiliency={safeToken.ToLowerInvariant()}",
            "tcp.initialrto" => $"netsh int tcp set global initialRto={safeToken}",
            "tcp.minrto" => $"netsh int tcp set supplemental template=Internet minrto={safeToken}",
            "tcp.icw" => $"netsh int tcp set supplemental template=Internet icw={safeToken}",
            _ => $"# CIM Target: {SanitizeComment(item.ExactPath)} => {SanitizeComment(item.NewValue)}"
        };
        sb.AppendLine(cmd);
    }

    public static string ExportRegistryFile(IReadOnlyList<ChangePlanItem> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Windows Registry Editor Version 5.00");
        sb.AppendLine();

        var grouped = items
            .Where(i => i.SourceKind == ParameterSourceKind.Registry && i.ExactPath.Contains('\\'))
            .GroupBy(i => SanitizeComment(i.ExactPath.Substring(0, i.ExactPath.LastIndexOf('\\'))), StringComparer.OrdinalIgnoreCase);

        foreach (IGrouping<string, ChangePlanItem> group in grouped)
        {
            sb.AppendLine($"[{group.Key}]");
            foreach (ChangePlanItem item in group)
            {
                string rawName = item.ExactPath.Substring(item.ExactPath.LastIndexOf('\\') + 1);
                string valueName = SanitizeComment(rawName).Replace("\\", "\\\\").Replace("\"", "\\\"");
                if (string.Equals(item.NewValue, "NotSet", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"\"{valueName}\"=-");
                }
                else
                {
                    string hexDword = FormatRegDword(item.NewValue);
                    sb.AppendLine($"\"{valueName}\"=dword:{hexDword}");
                }
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static void EmitPerAdapterOffloadPowerShell(StringBuilder sb, ChangePlanItem item)
    {
        int dotBracket = item.ExactPath.IndexOf("[Name='", StringComparison.Ordinal);
        int nameEnd = dotBracket > 0 ? item.ExactPath.IndexOf("'].", dotBracket + 7, StringComparison.Ordinal) : -1;
        if (dotBracket <= 0 || nameEnd <= dotBracket + 7)
        {
            sb.AppendLine($"# Skipped invalid offload target: {SanitizeComment(item.ExactPath)}");
            return;
        }

        string cimClass = item.ExactPath.Substring(0, dotBracket);
        string alias = EscPs(item.ExactPath.Substring(dotBracket + 7, nameEnd - (dotBracket + 7)));
        string prop = item.ExactPath.Substring(nameEnd + 3);
        string val = SafeAlphaNumToken(item.NewValue);
        if (string.IsNullOrEmpty(val))
        {
            sb.AppendLine($"# Skipped invalid offload value: {SanitizeComment(item.NewValue)}");
            return;
        }

        bool enable = string.Equals(val, "Enabled", StringComparison.OrdinalIgnoreCase) || val == "1";
        string verb = enable ? "Enable" : "Disable";
        string? familyFlag = prop switch
        {
            "IPv4Enabled" => " -IPv4",
            "IPv6Enabled" => " -IPv6",
            _ => string.Empty
        };

        string? cmd = cimClass switch
        {
            "MSFT_NetAdapterLsoSettingData" => $"{verb}-NetAdapterLso -Name '{alias}'{familyFlag}",
            "MSFT_NetAdapterUsoSettingData" => $"{verb}-NetAdapterUso -Name '{alias}'{familyFlag}",
            "MSFT_NetAdapterRssSettingData" => $"{verb}-NetAdapterRss -Name '{alias}'",
            "MSFT_NetAdapterRscSettingData" => $"{verb}-NetAdapterRsc -Name '{alias}'{familyFlag}",
            "MSFT_NetAdapterChecksumOffloadSettingData" => prop is "IpIPv4Enabled" or "TcpIPv4Enabled" or "UdpIPv4Enabled"
                ? $"Set-NetAdapterChecksumOffload -Name '{alias}' -{prop.Replace("Enabled", string.Empty)} {val}"
                : null,
            _ => null
        };

        sb.AppendLine(cmd ?? $"# CIM Target: {SanitizeComment(item.ExactPath)} => {val}");
    }

    private static bool TryExtractIfIndex(string path, out uint ifIndex)
    {
        ifIndex = 0;
        int eq = path.IndexOf("ifIndex=", StringComparison.OrdinalIgnoreCase);
        if (eq < 0) return false;
        int start = eq + 8;
        int end = path.IndexOfAny(new[] { ',', ']' }, start);
        string idx = end > start ? path.Substring(start, end - start) : string.Empty;
        return uint.TryParse(idx, out ifIndex) && ifIndex > 0;
    }

    private static string EscPs(string s)
        => s.Replace("\r", string.Empty).Replace("\n", string.Empty).Replace("'", "''");

    private static string SanitizeComment(string s)
        => (s ?? string.Empty).Replace("\r", " ").Replace("\n", " ");

    private static string SafeAlphaNumToken(string s)
    {
        string trimmed = (s ?? string.Empty).Trim();
        return trimmed.Length > 0 && trimmed.All(char.IsLetterOrDigit) ? trimmed : string.Empty;
    }

    private static string? ExtractField(string path, string key)
    {
        string token = $"{key}='";
        int start = path.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        start += token.Length;
        int end = path.IndexOf("',RegistryKeyword='", start, StringComparison.OrdinalIgnoreCase);
        if (end < 0) end = path.IndexOf("']", start, StringComparison.Ordinal);
        if (end < 0) end = path.IndexOf('\'', start);
        return end > start ? path.Substring(start, end - start) : null;
    }

    private static string FormatRegDword(string value)
    {
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(value.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out uint hexVal))
        {
            return hexVal.ToString("x8");
        }

        if (uint.TryParse(value, out uint decVal))
        {
            return decVal.ToString("x8");
        }

        return "00000000";
    }
}
