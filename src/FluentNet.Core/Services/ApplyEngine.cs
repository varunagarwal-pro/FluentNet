using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FluentNet.Core.Models;
using Microsoft.Win32;
#if !NET8_0_OR_GREATER
using System.Management;
#endif

namespace FluentNet.Core.Services;

/// <summary>
/// 100% Native .NET ApplyEngine: writes directly to 64-bit Registry (Microsoft.Win32.RegistryKey)
/// and Windows CIM/WMI (ROOT\StandardCimv2 via NativeWmiClient COM vtables on .NET 8+ / System.Management on .NET Framework).
/// Zero PowerShell spawns. Falls back to silent hidden netsh ONLY for Windows Client SKU read-only CIM properties.
/// </summary>
public sealed class ApplyEngine
{
    public async Task<ApplyReport> ApplyPlanAsync(
        IReadOnlyList<ChangePlanItem> items,
        CancellationToken cancellationToken = default)
    {
        var results = new List<ApplyItemResult>(items.Count);

        foreach (ChangePlanItem item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ApplyItemResult res = await ApplySingleAsync(item, cancellationToken).ConfigureAwait(false);
            results.Add(res);
        }

        return new ApplyReport(results.All(r => r.Succeeded), results);
    }

    public static IReadOnlyList<ChangePlanItem> BuildPartialRollbackItems(
        IReadOnlyList<ChangePlanItem> items,
        IReadOnlyList<ApplyItemResult> results)
    {
        var succeededIds = new HashSet<string>(
            results.Where(r => r.Succeeded).Select(r => r.ParameterId),
            StringComparer.OrdinalIgnoreCase);

        return items
            .Where(i => succeededIds.Contains(i.ParameterId))
            .Reverse()
            .Select(i => i with { OldValue = i.NewValue, NewValue = i.OldValue })
            .ToList();
    }

    public async Task<ApplyReport> ApplyPlanWithVerifiedSnapshotAsync(
        SnapshotManager snapshotManager,
        SnapshotManifest plan,
        CancellationToken cancellationToken = default)
    {
        string savedSnap = await snapshotManager.SaveSnapshotAsync(plan, cancellationToken).ConfigureAwait(false);
        bool verified = await snapshotManager.VerifySnapshotAsync(savedSnap, plan.Items.Count, cancellationToken).ConfigureAwait(false);
        if (!verified)
        {
            return new ApplyReport(
                false,
                new[] { new ApplyItemResult("snapshot", false, "Pre-change snapshot verification failed.") },
                savedSnap);
        }

        ApplyReport result = await ApplyPlanAsync(plan.Items, cancellationToken).ConfigureAwait(false);
        if (!result.AllSucceeded)
        {
            IReadOnlyList<ChangePlanItem> toRevert = BuildPartialRollbackItems(plan.Items, result.Results);
            if (toRevert.Count > 0)
            {
                Debug.WriteLine($"[FluentNet] Partial failure detected; rolling back {toRevert.Count} applied item(s).");
                await ApplyPlanAsync(toRevert, cancellationToken).ConfigureAwait(false);
            }
        }

        return result with { SnapshotPath = savedSnap };
    }

    private static async Task<ApplyItemResult> ApplySingleAsync(ChangePlanItem item, CancellationToken ct)
    {
        try
        {
            switch (item.SourceKind)
            {
                case ParameterSourceKind.Registry:
                    return ApplyRegistryDword(item);

                case ParameterSourceKind.Cim:
                    return await ApplyCimNativeAsync(item, ct).ConfigureAwait(false);

                case ParameterSourceKind.DriverAdvancedProperty:
                    return ApplyDriverAdvancedPropertyNative(item);

                case ParameterSourceKind.Netsh:
                    return await ApplyNetshNativeFallbackAsync(item, ct).ConfigureAwait(false);

                default:
                    return new ApplyItemResult(item.ParameterId, false, $"Unsupported source kind: {item.SourceKind}");
            }
        }
        catch (Exception ex)
        {
            return new ApplyItemResult(item.ParameterId, false, ex.Message);
        }
    }

    private static readonly string[] AllowedRegistrySubKeys =
    {
        @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters",
        @"SYSTEM\CurrentControlSet\Services\AFD\Parameters",
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile",
        @"SOFTWARE\Policies\Microsoft\Windows\Psched",
        @"SYSTEM\CurrentControlSet\Services\Tcpip\QoS",
        @"SYSTEM\CurrentControlSet\Services\Tcpip\ServiceProvider"
    };

    public static bool IsAllowedRegistrySubKey(string subKey)
    {
        if (string.IsNullOrWhiteSpace(subKey) || subKey.IndexOf("..", StringComparison.Ordinal) >= 0)
        {
            return false;
        }

        string normalized = subKey.Trim().Trim('\\');
        foreach (string allowed in AllowedRegistrySubKeys)
        {
            if (string.Equals(normalized, allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        const string ifPrefix = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\";
        if (normalized.StartsWith(ifPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string guidPart = normalized.Substring(ifPrefix.Length);
            return guidPart.IndexOf('\\') < 0 && Guid.TryParse(guidPart, out _);
        }

        return false;
    }

    private static ApplyItemResult ApplyRegistryDword(ChangePlanItem item)
    {
        int lastSlash = item.ExactPath.LastIndexOf('\\');
        if (lastSlash <= 0)
        {
            return new ApplyItemResult(item.ParameterId, false, $"Invalid registry path: {item.ExactPath}");
        }

        string subKey = item.ExactPath.Substring(0, lastSlash);
        if (subKey.StartsWith(@"HKEY_LOCAL_MACHINE\", StringComparison.OrdinalIgnoreCase))
        {
            subKey = subKey.Substring(@"HKEY_LOCAL_MACHINE\".Length);
        }

        if (!IsAllowedRegistrySubKey(subKey))
        {
            return new ApplyItemResult(item.ParameterId, false, $"Blocked disallowed registry subkey: {subKey}");
        }

        string valueName = item.ExactPath.Substring(lastSlash + 1);
        if (string.IsNullOrWhiteSpace(valueName) || valueName.IndexOfAny(new[] { '\\', '\r', '\n' }) >= 0)
        {
            return new ApplyItemResult(item.ParameterId, false, $"Invalid registry value name: {valueName}");
        }

        using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

        if (string.Equals(item.NewValue, "NotSet", StringComparison.OrdinalIgnoreCase))
        {
            using RegistryKey? key = hklm.OpenSubKey(subKey, writable: true);
            key?.DeleteValue(valueName, throwOnMissingValue: false);
            return new ApplyItemResult(item.ParameterId, true, "Restored Windows default.");
        }

        if (!TryParseDword(item.NewValue, out int dwordVal))
        {
            return new ApplyItemResult(item.ParameterId, false, $"Invalid DWORD value: {item.NewValue}");
        }

        using RegistryKey targetKey = hklm.CreateSubKey(subKey, writable: true);
        targetKey.SetValue(valueName, dwordVal, RegistryValueKind.DWord);
        return new ApplyItemResult(item.ParameterId, true, $"Updated to {item.NewValue}.");
    }

    private static async Task<ApplyItemResult> ApplyCimNativeAsync(ChangePlanItem item, CancellationToken ct)
    {
        // 1. Adapter MTU via native CIM MSFT_NetIPInterface.NlMtu (IPv4 or IPv6)
        if (item.ParameterId.StartsWith("nic.", StringComparison.OrdinalIgnoreCase) &&
            (item.ParameterId.EndsWith(".mtu", StringComparison.OrdinalIgnoreCase) ||
             item.ParameterId.EndsWith(".mtu6", StringComparison.OrdinalIgnoreCase)))
        {
            return await ApplyAdapterMtuNativeAsync(item, ct).ConfigureAwait(false);
        }

        // 2. Adapter IPv4/IPv6 DNS via native CIM MSFT_NetClientDnsServerAddress
        if (item.ParameterId.StartsWith("nic.", StringComparison.OrdinalIgnoreCase) &&
            (item.ParameterId.EndsWith(".dns", StringComparison.OrdinalIgnoreCase) ||
             item.ParameterId.EndsWith(".dns6", StringComparison.OrdinalIgnoreCase)))
        {
            return await ApplyAdapterDnsNativeAsync(item, ct).ConfigureAwait(false);
        }

        // 2.5. Per-Adapter Offloads via native CIM (LSO, USO, RSS, RSC, Checksum)
        if (item.ParameterId.StartsWith("nic.", StringComparison.OrdinalIgnoreCase) &&
            item.ParameterId.IndexOf(".offload.", StringComparison.OrdinalIgnoreCase) > 0)
        {
            if (!TryParseAdapterOffloadCimTarget(item, out string wql, out string offloadProp, out object offloadVal))
            {
                return new ApplyItemResult(item.ParameterId, false, $"Invalid per-adapter offload target or value: {item.ExactPath} = {item.NewValue}");
            }

            (bool ok, string msg) = ModifyCimProperty(wql, offloadProp, offloadVal);
            return ok
                ? new ApplyItemResult(item.ParameterId, true, $"Updated {offloadProp} to {item.NewValue}.")
                : new ApplyItemResult(item.ParameterId, false, $"Per-adapter offload update failed: {msg}");
        }

        // 3. Global Offloads (RSS / RSC) via native CIM MSFT_NetOffloadGlobalSetting
        if (item.ParameterId is "offload.rss" or "offload.rsc")
        {
            string propName = item.ParameterId == "offload.rss" ? "ReceiveSideScaling" : "ReceiveSegmentCoalescing";
            if (!TryEncodeEnabledDisabled(item.NewValue, out byte encoded))
            {
                return new ApplyItemResult(item.ParameterId, false, $"Invalid offload value: {item.NewValue}");
            }

            (bool ok, string msg) = ModifyCimProperty("SELECT * FROM MSFT_NetOffloadGlobalSetting", propName, encoded);
            if (ok)
            {
                return new ApplyItemResult(item.ParameterId, true, $"Set {propName}={item.NewValue}.");
            }

            if (encoded == 2)
            {
                return new ApplyItemResult(item.ParameterId, false, $"Could not update {propName} to Default via CIM: {msg}");
            }

            string safeState = encoded == 1 ? "enabled" : "disabled";
            string netshArg = item.ParameterId == "offload.rss"
                ? $"int tcp set global rss={safeState}"
                : $"int tcp set global rsc={safeState}";
            (int code, string output) = await RunHiddenNetshAsync(netshArg, ct).ConfigureAwait(false);
            return code == 0
                ? new ApplyItemResult(item.ParameterId, true, $"Set {propName}={item.NewValue}.")
                : new ApplyItemResult(item.ParameterId, false, $"Could not update {propName}: {msg} ({output.Trim()})");
        }

        // 4. TCP Template settings via native CIM MSFT_NetTCPSetting[SettingName='Internet']
        if (TryMapTcpCimProperty(item.ParameterId, item.NewValue, out string tcpProp, out object tcpVal))
        {
            (bool ok, string msg) = ModifyCimProperty("SELECT * FROM MSFT_NetTCPSetting WHERE SettingName='Internet'", tcpProp, tcpVal);
            if (ok)
            {
                return new ApplyItemResult(item.ParameterId, true, $"Updated {tcpProp} to {item.NewValue}.");
            }

            string? netshFallback = BuildTcpNetshFallbackArgs(item.ParameterId, item.NewValue);
            if (!string.IsNullOrWhiteSpace(netshFallback))
            {
                (int code, string output) = await RunHiddenNetshAsync(netshFallback!, ct).ConfigureAwait(false);
                if (code == 0)
                {
                    return new ApplyItemResult(item.ParameterId, true, $"Updated {tcpProp} to {item.NewValue}.");
                }
                return new ApplyItemResult(item.ParameterId, false, $"Could not update {tcpProp}: {output.Trim()}");
            }

            return new ApplyItemResult(item.ParameterId, false, $"Could not update {tcpProp}: {msg}");
        }

        return new ApplyItemResult(item.ParameterId, false, $"Unsupported setting: {item.ParameterId}");
    }

    private static async Task<ApplyItemResult> ApplyAdapterMtuNativeAsync(ChangePlanItem item, CancellationToken ct)
    {
        bool isIpv6 = item.ParameterId.EndsWith(".mtu6", StringComparison.OrdinalIgnoreCase);
        uint minMtu = isIpv6 ? 1280u : 576u;
        if (!uint.TryParse(item.NewValue, out uint mtu) || mtu < minMtu || mtu > 9000)
        {
            return new ApplyItemResult(item.ParameterId, false, $"Invalid MTU value: {item.NewValue} (expected {minMtu}–9000).");
        }

        if (!TryExtractInterfaceIndex(item.ExactPath, out uint ifIndex))
        {
            return new ApplyItemResult(item.ParameterId, false, $"Missing interface index in {item.ExactPath}.");
        }

        int addressFamily = isIpv6 ? 23 : 2;
        string familyName = isIpv6 ? "IPv6" : "IPv4";
        string netshFamily = isIpv6 ? "ipv6" : "ipv4";

        // MSFT_NetIPInterface exposes the IPv4/IPv6 MTU property as NlMtu
        (bool ok, string msg) = ModifyCimProperty(
            $"SELECT * FROM MSFT_NetIPInterface WHERE InterfaceIndex={ifIndex} AND AddressFamily={addressFamily}",
            "NlMtu",
            mtu);
        if (ok)
        {
            return new ApplyItemResult(item.ParameterId, true, $"{familyName} MTU set to {mtu} bytes.");
        }

        // Silent fallback via netsh subinterface (persists across reboots)
        (int code, string output) = await RunHiddenNetshAsync(
            $"int {netshFamily} set subinterface {ifIndex} mtu={mtu} store=persistent", ct).ConfigureAwait(false);
        return code == 0
            ? new ApplyItemResult(item.ParameterId, true, $"{familyName} MTU set to {mtu} bytes.")
            : new ApplyItemResult(item.ParameterId, false, $"{familyName} MTU update failed: {msg}; {output.Trim()}");
    }

    public static bool IsValidIpv6AddressList(string raw, out string[] addresses)
    {
        addresses = raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .ToArray();
        return addresses.Length > 0 &&
               addresses.All(s => IPAddress.TryParse(s, out IPAddress? ip) && ip.AddressFamily == AddressFamily.InterNetworkV6);
    }

    public static bool TryParseDohSetting(string raw, out string[] servers, out string? templateUrl)
    {
        servers = Array.Empty<string>();
        templateUrl = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string[] parts = raw.Split('|');
        if (parts.Length != 2) return false;

        string[] candidateServers = parts[0].Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .ToArray();
        if (candidateServers.Length == 0 || !candidateServers.All(s => IPAddress.TryParse(s, out _)))
        {
            return false;
        }

        string url = parts[1].Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            url.IndexOfAny(new[] { ' ', '"', '\'', '&', '|', ';', '\r', '\n' }) >= 0)
        {
            return false;
        }

        servers = candidateServers;
        templateUrl = uri.AbsoluteUri;
        return true;
    }

    private static async Task<ApplyItemResult> ApplyAdapterDnsNativeAsync(ChangePlanItem item, CancellationToken ct)
    {
        if (!TryExtractInterfaceIndex(item.ExactPath, out uint ifIndex))
        {
            return new ApplyItemResult(item.ParameterId, false, $"Missing interface index in {item.ExactPath}.");
        }

        bool isIpv6 = item.ParameterId.EndsWith(".dns6", StringComparison.OrdinalIgnoreCase);
        int addressFamily = isIpv6 ? 23 : 2;
        string familyLabel = isIpv6 ? "IPv6" : "IPv4";
        string netshFamily = isIpv6 ? "ipv6" : "ipv4";

        bool isDhcp = string.Equals(item.NewValue, "DHCP", StringComparison.OrdinalIgnoreCase) ||
                      string.IsNullOrWhiteSpace(item.NewValue);

        string[] servers = Array.Empty<string>();
        if (!isDhcp)
        {
            if (isIpv6)
            {
                if (!IsValidIpv6AddressList(item.NewValue, out servers))
                {
                    return new ApplyItemResult(item.ParameterId, false, $"Invalid IPv6 DNS server address list: {item.NewValue}");
                }
            }
            else
            {
                servers = item.NewValue.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToArray();
                if (servers.Length == 0 || servers.Any(s => !IPAddress.TryParse(s, out IPAddress? ip) || ip.AddressFamily != AddressFamily.InterNetwork))
                {
                    return new ApplyItemResult(item.ParameterId, false, $"Invalid IPv4 DNS server address list: {item.NewValue}");
                }
            }
        }

#if NET8_0_OR_GREATER
        string dnsWql = $"SELECT * FROM MSFT_NetClientDnsServerAddress WHERE InterfaceIndex={ifIndex} AND AddressFamily={addressFamily}";
        Dictionary<string, string[]>? dnsArgs = isDhcp
            ? null
            : new Dictionary<string, string[]>(StringComparer.Ordinal) { ["ServerAddresses"] = servers };
        if (NativeWmiClient.TryInvokeMethod(
                CimTcpProvider.StandardCimNamespace,
                dnsWql,
                isDhcp ? "ResetServerAddresses" : "SetServerAddresses",
                dnsArgs,
                out string dnsErr))
        {
            DnsOptimizerService.FlushDnsCache();
            return new ApplyItemResult(item.ParameterId, true, isDhcp ? $"{familyLabel} DNS restored to DHCP." : $"{familyLabel} DNS set to {string.Join(", ", servers)}.");
        }
        Debug.WriteLine($"[FluentNet] CIM {familyLabel} DNS update failed, falling back to netsh: {dnsErr}");
#endif

        if (isDhcp)
        {
            (int code, string output) = await RunHiddenNetshAsync($"interface {netshFamily} set dnsservers name={ifIndex} source=dhcp", ct).ConfigureAwait(false);
            if (code == 0)
            {
                DnsOptimizerService.FlushDnsCache();
                return new ApplyItemResult(item.ParameterId, true, $"{familyLabel} DNS restored to DHCP.");
            }
            return new ApplyItemResult(item.ParameterId, false, $"Failed to restore DHCP {familyLabel} DNS: {output.Trim()}");
        }

        (int c1, string o1) = await RunHiddenNetshAsync($"interface {netshFamily} set dnsservers name={ifIndex} source=static address={servers[0]} validate=no", ct).ConfigureAwait(false);
        if (c1 != 0)
        {
            return new ApplyItemResult(item.ParameterId, false, $"Failed to set primary {familyLabel} DNS: {o1.Trim()}");
        }

        for (int i = 1; i < servers.Length; i++)
        {
            (int ci, string oi) = await RunHiddenNetshAsync($"interface {netshFamily} add dnsservers name={ifIndex} address={servers[i]} index={i + 1} validate=no", ct).ConfigureAwait(false);
            if (ci != 0)
            {
                return new ApplyItemResult(item.ParameterId, false, $"Failed to add {familyLabel} DNS server #{i + 1} ({servers[i]}): {oi.Trim()}");
            }
        }

        DnsOptimizerService.FlushDnsCache();
        return new ApplyItemResult(item.ParameterId, true, $"{familyLabel} DNS set to {string.Join(", ", servers)}.");
    }

    private static bool TryExtractInterfaceIndex(string exactPath, out uint ifIndex)
    {
        ifIndex = 0;
        int eq = exactPath.IndexOf("ifIndex=", StringComparison.OrdinalIgnoreCase);
        if (eq < 0) return false;
        int start = eq + 8;
        int end = exactPath.IndexOfAny(new[] { ',', ']' }, start);
        string idxStr = end > start ? exactPath.Substring(start, end - start) : string.Empty;
        return uint.TryParse(idxStr, out ifIndex) && ifIndex > 0;
    }

    private static ApplyItemResult ApplyDriverAdvancedPropertyNative(ChangePlanItem item)
    {
        string path = item.ExactPath;
        string? alias = ExtractBracketField(path, "Name");
        string? keyword = ExtractBracketField(path, "RegistryKeyword");
        if (string.IsNullOrWhiteSpace(alias) || string.IsNullOrWhiteSpace(keyword))
        {
            return new ApplyItemResult(item.ParameterId, false, $"Invalid driver property path: {path}");
        }

        string safeAlias = EscapeWqlLiteral(alias!);
        string safeKeyword = EscapeWqlLiteral(keyword!);
        string wql = $"SELECT * FROM MSFT_NetAdapterAdvancedPropertySettingData WHERE Name='{safeAlias}' AND RegistryKeyword='{safeKeyword}'";

        (bool ok, string msg) = ModifyCimProperty(wql, "DisplayValue", item.NewValue);
        return ok
            ? new ApplyItemResult(item.ParameterId, true, $"Updated [{alias}] {keyword} to {item.NewValue}.")
            : new ApplyItemResult(item.ParameterId, false, $"Driver property update failed: {msg}");
    }

    private static async Task<ApplyItemResult> ApplyNetshNativeFallbackAsync(ChangePlanItem item, CancellationToken ct)
    {
        if (item.ParameterId == "tcp.loopback_large_mtu")
        {
            if (!TryEncodeEnabledDisabled(item.NewValue, out byte lb) || lb == 2)
            {
                return new ApplyItemResult(item.ParameterId, false, $"Invalid loopback MTU value: {item.NewValue}");
            }
            string val = lb == 0 ? "disable" : "enable";
            (int c4, string o4) = await RunHiddenNetshAsync($"int ipv4 set global loopbacklargemtu={val}", ct).ConfigureAwait(false);
            (int c6, string o6) = await RunHiddenNetshAsync($"int ipv6 set global loopbacklargemtu={val}", ct).ConfigureAwait(false);
            return c4 == 0 && c6 == 0
                ? new ApplyItemResult(item.ParameterId, true, $"Loopback Large MTU set to {item.NewValue}.")
                : new ApplyItemResult(item.ParameterId, false, $"Loopback MTU update failed: {o4} {o6}".Trim());
        }

        if (item.ParameterId.StartsWith("nic.", StringComparison.OrdinalIgnoreCase) &&
            item.ParameterId.EndsWith(".doh", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(item.NewValue, "Disabled", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseDohSetting(item.OldValue, out string[] oldServers, out _))
                {
                    foreach (string s in oldServers)
                    {
                        await RunHiddenNetshAsync($"dns delete encryption server={s}", ct).ConfigureAwait(false);
                    }
                }
                return new ApplyItemResult(item.ParameterId, true, "DoH encryption rules removed.");
            }

            if (!TryParseDohSetting(item.NewValue, out string[] servers, out string? templateUrl))
            {
                return new ApplyItemResult(item.ParameterId, false, $"Invalid DoH template configuration: {item.NewValue}");
            }

            foreach (string s in servers)
            {
                (int dc, string dout) = await RunHiddenNetshAsync(
                    $"dns add encryption server={s} dohtemplate={templateUrl} autoupgrade=yes udpfallback=no", ct).ConfigureAwait(false);
                if (dc != 0)
                {
                    return new ApplyItemResult(item.ParameterId, false, $"Failed to configure DoH for {s}: {dout.Trim()}");
                }
            }

            return new ApplyItemResult(item.ParameterId, true, $"Configured Win11 DoH for {string.Join(", ", servers)}.");
        }

        if (item.ParameterId.StartsWith("repair.", StringComparison.OrdinalIgnoreCase))
        {
            return await ApplyStackRepairAsync(item, ct).ConfigureAwait(false);
        }

        string? fallback = BuildTcpNetshFallbackArgs(item.ParameterId, item.NewValue);
        if (string.IsNullOrWhiteSpace(fallback))
        {
            return new ApplyItemResult(item.ParameterId, false, $"Unsupported setting: {item.ParameterId}");
        }

        (int code, string output) = await RunHiddenNetshAsync(fallback!, ct).ConfigureAwait(false);
        return code == 0
            ? new ApplyItemResult(item.ParameterId, true, "Setting applied.")
            : new ApplyItemResult(item.ParameterId, false, $"Apply failed: {output.Trim()}");
    }

    private static (bool Succeeded, string Message) ModifyCimProperty(string wql, string propertyName, object newValue)
    {
        try
        {
#if NET8_0_OR_GREATER
            return NativeWmiClient.ModifyProperty(CimTcpProvider.StandardCimNamespace, wql, propertyName, newValue);
#else
            using var searcher = new ManagementObjectSearcher(CimTcpProvider.StandardCimNamespace, wql);
            ManagementObject? target = searcher.Get().Cast<ManagementObject>().FirstOrDefault();
            if (target is null)
            {
                return (false, $"WMI instance not found for query: {wql}");
            }

            using (target)
            {
                target[propertyName] = newValue;
                target.Put();
                return (true, "OK");
            }
#endif
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static bool TryBuildStackRepairArgs(ChangePlanItem item, out string netshArgs)
    {
        netshArgs = string.Empty;
        if (!string.Equals(item.NewValue.Trim(), "Execute", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        switch (item.ParameterId.ToLowerInvariant())
        {
            case "repair.winsock_reset":
                netshArgs = "winsock reset";
                return true;
            case "repair.tcpip_reset":
                netshArgs = "int ip reset";
                return true;
            default:
                return false;
        }
    }

    private static async Task<ApplyItemResult> ApplyStackRepairAsync(ChangePlanItem item, CancellationToken ct)
    {
        if (string.Equals(item.ParameterId, "repair.adapter_cycle", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(item.NewValue.Trim(), "Execute", StringComparison.OrdinalIgnoreCase))
            {
                return new ApplyItemResult(item.ParameterId, false, "Adapter cycle requires NewValue='Execute'.");
            }

            int nameStart = item.ExactPath.IndexOf("[Name='", StringComparison.Ordinal);
            int nameEnd = nameStart >= 0 ? item.ExactPath.IndexOf("'].Restart", nameStart + 7, StringComparison.Ordinal) : -1;
            if (nameStart < 0 || nameEnd <= nameStart + 7)
            {
                return new ApplyItemResult(item.ParameterId, false, $"Invalid adapter cycle target: {item.ExactPath}");
            }

            string alias = item.ExactPath.Substring(nameStart + 7, nameEnd - (nameStart + 7));
            if (alias.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0)
            {
                return new ApplyItemResult(item.ParameterId, false, "Invalid adapter name for cycle.");
            }

#if NET8_0_OR_GREATER
            string adapterWql = $"SELECT * FROM MSFT_NetAdapter WHERE Name='{EscapeWqlLiteral(alias)}'";
            if (NativeWmiClient.TryInvokeMethod(CimTcpProvider.StandardCimNamespace, adapterWql, "Disable", null, out string disErr))
            {
                await Task.Delay(750, ct).ConfigureAwait(false);
                if (NativeWmiClient.TryInvokeMethod(CimTcpProvider.StandardCimNamespace, adapterWql, "Enable", null, out string enErr))
                {
                    return new ApplyItemResult(item.ParameterId, true, $"Restarted adapter '{alias}' via CIM.");
                }
                Debug.WriteLine($"[FluentNet] CIM adapter enable fallback to netsh: {enErr}");
            }
            else
            {
                Debug.WriteLine($"[FluentNet] CIM adapter disable fallback to netsh: {disErr}");
            }
#endif

            (int cDis, string oDis) = await RunHiddenNetshAsync($"interface set interface name=\"{alias}\" admin=disabled", ct).ConfigureAwait(false);
            if (cDis != 0)
            {
                return new ApplyItemResult(item.ParameterId, false, $"Failed to disable adapter '{alias}': {oDis.Trim()}");
            }
            await Task.Delay(750, ct).ConfigureAwait(false);
            (int cEn, string oEn) = await RunHiddenNetshAsync($"interface set interface name=\"{alias}\" admin=enabled", ct).ConfigureAwait(false);
            return cEn == 0
                ? new ApplyItemResult(item.ParameterId, true, $"Restarted adapter '{alias}'.")
                : new ApplyItemResult(item.ParameterId, false, $"Failed to re-enable adapter '{alias}': {oEn.Trim()}");
        }

        if (!TryBuildStackRepairArgs(item, out string netshArgs))
        {
            return new ApplyItemResult(item.ParameterId, false, $"Unsupported or invalid repair action: {item.ParameterId}");
        }

        (int code, string output) = await RunHiddenNetshAsync(netshArgs, ct).ConfigureAwait(false);
        return code == 0
            ? new ApplyItemResult(item.ParameterId, true, $"Executed 'netsh {netshArgs}' (reboot recommended).")
            : new ApplyItemResult(item.ParameterId, false, $"Repair command failed: {output.Trim()}");
    }

    public static bool TryParseAdapterOffloadCimTarget(
        ChangePlanItem item,
        out string wql,
        out string propName,
        out object encodedValue)
    {
        wql = string.Empty;
        propName = string.Empty;
        encodedValue = false;

        int dotBracket = item.ExactPath.IndexOf("[Name='", StringComparison.Ordinal);
        if (dotBracket <= 0) return false;

        string cimClass = item.ExactPath.Substring(0, dotBracket);
        int nameStart = dotBracket + "[Name='".Length;
        int nameEnd = item.ExactPath.IndexOf("'].", nameStart, StringComparison.Ordinal);
        if (nameEnd <= nameStart) return false;

        string alias = item.ExactPath.Substring(nameStart, nameEnd - nameStart);
        string prop = item.ExactPath.Substring(nameEnd + "'].".Length);

        bool allowedPair = (cimClass, prop) switch
        {
            ("MSFT_NetAdapterLsoSettingData", "IPv4Enabled" or "IPv6Enabled" or "V1IPv4Enabled") => true,
            ("MSFT_NetAdapterUsoSettingData", "IPv4Enabled" or "IPv6Enabled") => true,
            ("MSFT_NetAdapterRssSettingData", "Enabled") => true,
            ("MSFT_NetAdapterRscSettingData", "IPv4Enabled" or "IPv6Enabled") => true,
            ("MSFT_NetAdapterChecksumOffloadSettingData", "IpIPv4Enabled" or "TcpIPv4Enabled" or "UdpIPv4Enabled") => true,
            _ => false
        };
        if (!allowedPair) return false;

        if (cimClass == "MSFT_NetAdapterChecksumOffloadSettingData")
        {
            uint? checksumCode = item.NewValue.Trim().ToLowerInvariant() switch
            {
                "disabled" or "0" => 0u,
                "txenabled" or "1" => 1u,
                "rxenabled" or "2" => 2u,
                "rxtxenabled" or "3" => 3u,
                _ => null
            };
            if (!checksumCode.HasValue) return false;
            encodedValue = checksumCode.Value;
        }
        else
        {
            if (!TryEncodeEnabledDisabled(item.NewValue, out byte b) || b == 2) return false;
            encodedValue = b == 1;
        }

        propName = prop;
        wql = $"SELECT * FROM {cimClass} WHERE Name='{EscapeWqlLiteral(alias)}'";
        return true;
    }

    private static string EscapeWqlLiteral(string input)
        => input.Replace("\\", "\\\\").Replace("'", "\\'");

    private static bool TryMapTcpCimProperty(string parameterId, string value, out string propName, out object encodedValue)
    {
        propName = string.Empty;
        encodedValue = 0;

        switch (parameterId.ToLowerInvariant())
        {
            case "tcp.autotuning":
                if (TryEncodeAutoTuning(value, out byte at)) { propName = "AutoTuningLevelLocal"; encodedValue = at; return true; }
                return false;
            case "tcp.heuristics":
                if (TryEncodeEnabledDisabled(value, out byte heur)) { propName = "ScalingHeuristics"; encodedValue = heur; return true; }
                return false;
            case "tcp.congestion":
                if (TryEncodeCongestion(value, out byte cong)) { propName = "CongestionProvider"; encodedValue = cong; return true; }
                return false;
            case "tcp.ecn":
                if (TryEncodeEnabledDisabled(value, out byte ecn)) { propName = "EcnCapability"; encodedValue = ecn; return true; }
                return false;
            case "tcp.timestamps":
                if (TryEncodeEnabledDisabled(value, out byte ts)) { propName = "Timestamps"; encodedValue = ts; return true; }
                return false;
            case "tcp.fastopen":
                if (TryEncodeEnabledDisabled(value, out byte tfo)) { propName = "FastOpen"; encodedValue = tfo; return true; }
                return false;
            case "tcp.pacing":
                if (TryEncodePacingProfile(value, out byte pacing)) { propName = "PacingProfile"; encodedValue = pacing; return true; }
                return false;
            case "tcp.hystart":
                if (TryEncodeEnabledDisabled(value, out byte hy)) { propName = "HyStart"; encodedValue = hy; return true; }
                return false;
            case "tcp.prr":
                if (TryEncodeEnabledDisabled(value, out byte prr)) { propName = "Prr"; encodedValue = prr; return true; }
                return false;
            case "tcp.nonsackrtt":
                if (TryEncodeEnabledDisabled(value, out byte ns)) { propName = "NonSackRttResiliency"; encodedValue = ns; return true; }
                return false;
            case "tcp.maxsynretx":
                if (uint.TryParse(value, out uint syn) && syn >= 1 && syn <= 8)
                {
                    propName = "MaxSynRetransmissions";
                    encodedValue = syn;
                    return true;
                }
                return false;
            case "tcp.initialrto":
                if (uint.TryParse(value, out uint irto) && irto >= 300 && irto <= 3000)
                {
                    propName = "InitialRtoMs";
                    encodedValue = irto;
                    return true;
                }
                return false;
            case "tcp.minrto":
                if (uint.TryParse(value, out uint mrto) && mrto >= 20 && mrto <= 3000)
                {
                    propName = "MinRtoMs";
                    encodedValue = mrto;
                    return true;
                }
                return false;
            case "tcp.icw":
                if (uint.TryParse(value, out uint icw) && icw >= 2 && icw <= 64)
                {
                    propName = "InitialCongestionWindowMss";
                    encodedValue = icw;
                    return true;
                }
                return false;
            default:
                return false;
        }
    }

    public static string? BuildTcpNetshFallbackArgs(string parameterId, string value)
    {
        string lower = value.Trim().ToLowerInvariant();
        switch (parameterId.ToLowerInvariant())
        {
            case "tcp.autotuning":
                return lower is "disabled" or "highlyrestricted" or "restricted" or "normal" or "experimental"
                    ? $"int tcp set global autotuninglevel={lower}" : null;
            case "tcp.heuristics":
                return lower is "disabled" or "enabled" or "default"
                    ? $"int tcp set heuristics {lower}" : null;
            case "tcp.congestion":
                return lower is "default" or "none" or "ctcp" or "dctcp" or "cubic" or "bbr2"
                    ? $"int tcp set supplemental template=Internet congestionprovider={lower}" : null;
            case "tcp.ecn":
                return lower is "disabled" or "enabled" or "default"
                    ? $"int tcp set global ecncapability={lower}" : null;
            case "tcp.timestamps":
                return lower is "disabled" or "enabled" or "default"
                    ? $"int tcp set global timestamps={lower}" : null;
            case "tcp.maxsynretx":
                return uint.TryParse(lower, out uint syn) && syn >= 1 && syn <= 8
                    ? $"int tcp set global maxsynretransmissions={syn}" : null;
            case "tcp.nonsackrtt":
                return lower is "disabled" or "enabled"
                    ? $"int tcp set global nonsackrttresiliency={lower}" : null;
            case "tcp.initialrto":
                return uint.TryParse(lower, out uint irto) && irto >= 300 && irto <= 3000
                    ? $"int tcp set global initialRto={irto}" : null;
            case "tcp.minrto":
                return uint.TryParse(lower, out uint mrto) && mrto >= 20 && mrto <= 3000
                    ? $"int tcp set supplemental template=Internet minrto={mrto}" : null;
            case "tcp.icw":
                return uint.TryParse(lower, out uint icw) && icw >= 2 && icw <= 64
                    ? $"int tcp set supplemental template=Internet icw={icw}" : null;
            default:
                return null;
        }
    }

    private static bool TryEncodeEnabledDisabled(string value, out byte encoded)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "disabled": case "disable": case "0": encoded = 0; return true;
            case "enabled": case "enable": case "1": encoded = 1; return true;
            case "default": case "2": encoded = 2; return true;
            default: encoded = 0; return false;
        }
    }

    private static bool TryEncodeAutoTuning(string value, out byte encoded)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "disabled": case "0": encoded = 0; return true;
            case "highlyrestricted": case "1": encoded = 1; return true;
            case "restricted": case "2": encoded = 2; return true;
            case "normal": case "3": encoded = 3; return true;
            case "experimental": case "4": encoded = 4; return true;
            default: encoded = 0; return false;
        }
    }

    private static bool TryEncodeCongestion(string value, out byte encoded)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "default": case "0": encoded = 0; return true;
            case "none": case "1": encoded = 1; return true;
            case "ctcp": case "2": encoded = 2; return true;
            case "dctcp": case "4": encoded = 4; return true;
            case "cubic": case "5": encoded = 5; return true;
            case "bbr2": case "6": encoded = 6; return true;
            default: encoded = 0; return false;
        }
    }

    private static bool TryEncodePacingProfile(string value, out byte encoded)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "off": case "0": encoded = 0; return true;
            case "slowstart": case "1": encoded = 1; return true;
            case "initialwindow": case "2": encoded = 2; return true;
            case "always": case "3": encoded = 3; return true;
            default: encoded = 0; return false;
        }
    }

    private static string? ExtractBracketField(string path, string key)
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

    public static bool TryParseDword(string value, out int dword)
    {
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(value.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out uint hex))
        {
            dword = unchecked((int)hex);
            return true;
        }

        if (uint.TryParse(value, out uint dec))
        {
            dword = unchecked((int)dec);
            return true;
        }

        dword = 0;
        return false;
    }

    private static async Task<(int ExitCode, string Output)> RunHiddenNetshAsync(string arguments, CancellationToken ct, int timeoutMs = 15000)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "netsh.exe",
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start netsh.exe");
        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync();

        bool exited = await Task.Run(() => proc.WaitForExit(timeoutMs), ct).ConfigureAwait(false);
        if (!exited)
        {
            try { proc.Kill(); } catch (Exception ex) { Debug.WriteLine($"[FluentNet] Failed to kill timed-out netsh: {ex.Message}"); }
            return (-1, "netsh.exe timed out.");
        }

        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        return (proc.ExitCode, string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout}\n{stderr}");
    }
}
