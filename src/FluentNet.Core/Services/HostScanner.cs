using FluentNet.Core.Models;

namespace FluentNet.Core.Services;

public sealed class HostScanner
{
    private readonly HostDiscoveryService _discovery = new();
    private readonly CimTcpProvider _cim = new();
    private readonly Registry64Provider _registry = new();

    public async Task<HostScanReport> ScanAsync(CancellationToken cancellationToken = default)
    {
        Task<OsEnvironmentInfo> osTask = _discovery.ProbeOsAsync(cancellationToken);
        Task<(IReadOnlyList<NetworkParameterState> Parameters, IReadOnlyDictionary<string, IReadOnlyList<AdapterAdvancedPropertyInfo>> AdapterAdvanced)> cimTask = _cim.ReadAllAsync(cancellationToken);
        Task<IReadOnlyDictionary<string, IReadOnlyList<AdapterOffloadPropertyInfo>>> offloadMapTask = _cim.ReadAdapterOffloadSettingsAsync(cancellationToken);

        await Task.WhenAll(osTask, cimTask, offloadMapTask).ConfigureAwait(false);

        IReadOnlyList<NetworkAdapterInfo> discoveredAdapters = await _discovery
            .DiscoverAdaptersAsync(cimTask.Result.AdapterAdvanced, cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyDictionary<string, IReadOnlyList<AdapterOffloadPropertyInfo>> offloadsByAlias = offloadMapTask.Result;
        List<NetworkAdapterInfo> adapters = discoveredAdapters
            .Select(a => offloadsByAlias.TryGetValue(a.Alias, out IReadOnlyList<AdapterOffloadPropertyInfo>? off)
                ? a with { OffloadProperties = off }
                : a)
            .ToList();

        IReadOnlyList<NetworkParameterState> regParams = await _registry
            .ReadAllAsync(adapters, cancellationToken)
            .ConfigureAwait(false);

        var allParams = new List<NetworkParameterState>(cimTask.Result.Parameters.Count + regParams.Count + adapters.Count * 8);
        allParams.AddRange(cimTask.Result.Parameters);
        allParams.AddRange(regParams);

        foreach (NetworkAdapterInfo nic in adapters.Where(a => a.MediaKind is AdapterMediaKind.Ethernet or AdapterMediaKind.WiFi))
        {
            if (nic.InterfaceIndex > 0)
            {
                allParams.Add(new NetworkParameterState(
                    Id: $"nic.{nic.InterfaceGuid}.mtu",
                    DisplayName: $"[{nic.Alias}] IPv4 MTU",
                    Category: "General",
                    CurrentValue: nic.Ipv4Mtu.ToString(),
                    WindowsDefaultValue: nic.IsPppoe ? "1492" : "1500",
                    ExactPath: $"MSFT_NetIPInterface[ifIndex={nic.InterfaceIndex}].NlMtu",
                    SourceKind: ParameterSourceKind.Cim,
                    SupportStatus: ParameterSupportStatus.Supported,
                    RequiresReboot: false,
                    Description: "Maximum packet size in bytes (1500 Ethernet/Wi-Fi, 1492 PPPoE)"));

                string currentDns = nic.DnsServers is { Count: > 0 }
                    ? string.Join(",", nic.DnsServers.Where(d => d.IndexOf(':') < 0).Take(2))
                    : "DHCP";
                if (string.IsNullOrWhiteSpace(currentDns)) currentDns = "DHCP";

                allParams.Add(new NetworkParameterState(
                    Id: $"nic.{nic.InterfaceGuid}.dns",
                    DisplayName: $"[{nic.Alias}] IPv4 DNS Servers",
                    Category: "DNS",
                    CurrentValue: currentDns,
                    WindowsDefaultValue: "DHCP",
                    ExactPath: $"MSFT_NetClientDnsServerAddress[ifIndex={nic.InterfaceIndex}].ServerAddresses",
                    SourceKind: ParameterSourceKind.Cim,
                    SupportStatus: ParameterSupportStatus.Supported,
                    RequiresReboot: false,
                    Description: "IPv4 DNS resolvers for this adapter (comma-separated or DHCP)"));
            }

            allParams.AddRange(BuildAdapterOffloadParameters(nic, offloadsByAlias));

            foreach (AdapterAdvancedPropertyInfo prop in nic.AdvancedProperties)
            {
                allParams.Add(new NetworkParameterState(
                    Id: $"drv.{nic.InterfaceGuid}.{prop.RegistryKeyword}",
                    DisplayName: $"[{nic.Alias}] {prop.DisplayName}",
                    Category: "Driver",
                    CurrentValue: prop.DisplayValue,
                    WindowsDefaultValue: prop.DisplayValue,
                    ExactPath: $"MSFT_NetAdapterAdvancedPropertySettingData[Name='{nic.Alias}',RegistryKeyword='{prop.RegistryKeyword}']",
                    SourceKind: ParameterSourceKind.DriverAdvancedProperty,
                    SupportStatus: ParameterSupportStatus.Supported,
                    RequiresReboot: false,
                    Description: $"NIC driver property ({prop.RegistryKeyword})"));
            }
        }

        return new HostScanReport(
            ScannedAtUtc: DateTimeOffset.UtcNow,
            OsInfo: osTask.Result,
            Adapters: adapters,
            Parameters: allParams);
    }

    public static IReadOnlyList<NetworkParameterState> BuildAdapterOffloadParameters(
        NetworkAdapterInfo nic,
        IReadOnlyDictionary<string, IReadOnlyList<AdapterOffloadPropertyInfo>> offloadsByAlias)
    {
        if (!offloadsByAlias.TryGetValue(nic.Alias, out IReadOnlyList<AdapterOffloadPropertyInfo>? props) || props.Count == 0)
        {
            return Array.Empty<NetworkParameterState>();
        }

        var list = new List<NetworkParameterState>(props.Count);
        foreach (AdapterOffloadPropertyInfo p in props)
        {
            list.Add(new NetworkParameterState(
                Id: $"nic.{nic.InterfaceGuid}.offload.{p.Key}",
                DisplayName: $"[{nic.Alias}] {p.DisplayName}",
                Category: "Offload",
                CurrentValue: p.CurrentValue,
                WindowsDefaultValue: p.CurrentValue,
                ExactPath: $"{p.CimClass}[Name='{nic.Alias}'].{p.PropertyName}",
                SourceKind: ParameterSourceKind.Cim,
                SupportStatus: ParameterSupportStatus.Supported,
                RequiresReboot: false,
                Description: $"Per-adapter CIM offload ({p.CimClass}.{p.PropertyName})"));
        }
        return list;
    }
}
