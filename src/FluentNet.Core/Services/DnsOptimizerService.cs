using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using FluentNet.Core.Models;

namespace FluentNet.Core.Services;

public sealed record DnsPreset(
    string Name,
    string Tagline,
    string PrimaryIpv4,
    string SecondaryIpv4,
    string PrimaryIpv6 = "",
    string SecondaryIpv6 = "",
    string DohTemplate = "");

public sealed record DnsBenchmarkResult(
    DnsPreset Preset,
    double LatencyMs,
    bool Reachable,
    string StatusText);

/// <summary>
/// Native .NET DNS resolver benchmarking, Win32 dnsapi.dll cache flushing, and iphlpapi.dll ARP cache flushing.
/// </summary>
public sealed class DnsOptimizerService
{
    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DnsFlushResolverCacheNative();

    [DllImport("iphlpapi.dll", EntryPoint = "FlushIpNetTable")]
    private static extern uint FlushIpNetTableNative(uint dwIfIndex);

    public static IReadOnlyList<DnsPreset> Presets { get; } = new[]
    {
        new DnsPreset("Cloudflare", "Fastest privacy-first DNS", "1.1.1.1", "1.0.0.1", "2606:4700:4700::1111", "2606:4700:4700::1001", "https://cloudflare-dns.com/dns-query"),
        new DnsPreset("Google Public DNS", "Global Anycast reliability", "8.8.8.8", "8.8.4.4", "2001:4860:4860::8888", "2001:4860:4860::8844", "https://dns.google/dns-query"),
        new DnsPreset("Quad9 Security", "Malware & threat blocking", "9.9.9.9", "149.112.112.112", "2620:fe::fe", "2620:fe::9", "https://dns.quad9.net/dns-query"),
        new DnsPreset("AdGuard DNS", "Built-in ad & tracker filter", "94.140.14.14", "94.140.15.15", "2a10:50c0::ad1:ff", "2a10:50c0::ad2:ff", "https://dns.adguard-dns.com/dns-query"),
        new DnsPreset("OpenDNS", "Cisco enterprise filtering", "208.67.222.222", "208.67.220.220", "2620:119:35::35", "2620:119:53::53", "https://doh.opendns.com/dns-query")
    };

    public static IReadOnlyList<ChangePlanItem> BuildDnsPlanItems(
        NetworkAdapterInfo nic,
        DnsPreset preset,
        bool includeIpv6 = false,
        bool includeDoh = false)
    {
        var items = new List<ChangePlanItem>(3);
        string currentIpv4 = nic.DnsServers is { Count: > 0 }
            ? string.Join(",", nic.DnsServers.Where(d => d.IndexOf(':') < 0).Take(2))
            : "DHCP";
        if (string.IsNullOrWhiteSpace(currentIpv4)) currentIpv4 = "DHCP";

        string ipv4Target = string.IsNullOrWhiteSpace(preset.SecondaryIpv4)
            ? preset.PrimaryIpv4
            : $"{preset.PrimaryIpv4},{preset.SecondaryIpv4}";

        items.Add(new ChangePlanItem(
            ParameterId: $"nic.{nic.InterfaceGuid}.dns",
            DisplayName: $"[{nic.Alias}] IPv4 DNS ({preset.Name})",
            OldValue: currentIpv4,
            NewValue: ipv4Target,
            WindowsDefaultValue: "DHCP",
            ExactPath: $"MSFT_NetClientDnsServerAddress[ifIndex={nic.InterfaceIndex}].ServerAddresses",
            SourceKind: ParameterSourceKind.Cim,
            RequiresReboot: false));

        if (includeIpv6 && !string.IsNullOrWhiteSpace(preset.PrimaryIpv6))
        {
            string currentIpv6 = nic.DnsServers is { Count: > 0 }
                ? string.Join(",", nic.DnsServers.Where(d => d.IndexOf(':') >= 0).Take(2))
                : "DHCP";
            if (string.IsNullOrWhiteSpace(currentIpv6)) currentIpv6 = "DHCP";

            string ipv6Target = string.IsNullOrWhiteSpace(preset.SecondaryIpv6)
                ? preset.PrimaryIpv6
                : $"{preset.PrimaryIpv6},{preset.SecondaryIpv6}";

            items.Add(new ChangePlanItem(
                ParameterId: $"nic.{nic.InterfaceGuid}.dns6",
                DisplayName: $"[{nic.Alias}] IPv6 DNS ({preset.Name})",
                OldValue: currentIpv6,
                NewValue: ipv6Target,
                WindowsDefaultValue: "DHCP",
                ExactPath: $"MSFT_NetClientDnsServerAddress[ifIndex={nic.InterfaceIndex},AddressFamily=23].ServerAddresses",
                SourceKind: ParameterSourceKind.Cim,
                RequiresReboot: false));
        }

        if (includeDoh && !string.IsNullOrWhiteSpace(preset.DohTemplate))
        {
            var dohIps = new List<string> { preset.PrimaryIpv4 };
            if (!string.IsNullOrWhiteSpace(preset.SecondaryIpv4)) dohIps.Add(preset.SecondaryIpv4);
            if (includeIpv6 && !string.IsNullOrWhiteSpace(preset.PrimaryIpv6)) dohIps.Add(preset.PrimaryIpv6);
            if (includeIpv6 && !string.IsNullOrWhiteSpace(preset.SecondaryIpv6)) dohIps.Add(preset.SecondaryIpv6);

            items.Add(new ChangePlanItem(
                ParameterId: $"nic.{nic.InterfaceGuid}.doh",
                DisplayName: $"[{nic.Alias}] DNS-over-HTTPS ({preset.Name})",
                OldValue: "Disabled",
                NewValue: $"{string.Join(",", dohIps)}|{preset.DohTemplate}",
                WindowsDefaultValue: "Disabled",
                ExactPath: $"MSFT_DNSClientDohServerAddress[ifIndex={nic.InterfaceIndex}].DohTemplate",
                SourceKind: ParameterSourceKind.Netsh,
                RequiresReboot: false));
        }

        return items;
    }

    public static bool FlushDnsCache()
    {
        try
        {
            return DnsFlushResolverCacheNative();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FluentNet] FlushDnsCache failed: {ex.Message}");
            return false;
        }
    }

    public static bool FlushArpCache(int interfaceIndex)
    {
        if (interfaceIndex <= 0) return false;
        try
        {
            return FlushIpNetTableNative((uint)interfaceIndex) == 0;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FluentNet] FlushArpCache failed: {ex.Message}");
            return false;
        }
    }

    public static async Task<(bool Succeeded, string Message)> RenewDhcpLeaseAsync(CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "ipconfig.exe",
                Arguments = "/renew",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return (false, "Could not start DHCP renewal.");
            Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> errTask = proc.StandardError.ReadToEndAsync();
            bool exited = await Task.Run(() => proc.WaitForExit(10000), ct).ConfigureAwait(false);
            if (!exited)
            {
                try { proc.Kill(); } catch (Exception ex) { Debug.WriteLine($"[FluentNet] Failed to kill ipconfig: {ex.Message}"); }
                return (false, "DHCP renewal timed out.");
            }
            await Task.WhenAll(outTask, errTask).ConfigureAwait(false);
            return proc.ExitCode == 0
                ? (true, "DHCP lease renewed.")
                : (false, "DHCP renewal did not complete (adapter may use a static IP).");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<IReadOnlyList<DnsBenchmarkResult>> BenchmarkResolversAsync(
        int timeoutMs = 1500,
        CancellationToken cancellationToken = default)
    {
        Task<DnsBenchmarkResult>[] tasks = Presets
            .Select(p => ProbeDnsAsync(p, timeoutMs, cancellationToken))
            .ToArray();

        DnsBenchmarkResult[] results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results
            .OrderByDescending(r => r.Reachable)
            .ThenBy(r => r.LatencyMs)
            .ToList();
    }

    private static async Task<DnsBenchmarkResult> ProbeDnsAsync(DnsPreset preset, int timeoutMs, CancellationToken ct)
    {
        var samples = new List<double>(3);
        for (int i = 0; i < 3; i++)
        {
            ct.ThrowIfCancellationRequested();
            double? ms = await MeasureTcpConnectMsAsync(preset.PrimaryIpv4, 53, timeoutMs, ct).ConfigureAwait(false);
            if (ms.HasValue) samples.Add(ms.Value);
        }

        if (samples.Count == 0)
        {
            return new DnsBenchmarkResult(preset, 9999, false, "Timed out");
        }

        double avg = Math.Round(samples.Average(), 1);
        return new DnsBenchmarkResult(preset, avg, true, $"{avg:0.0} ms");
    }

    public static async Task<double?> MeasureTcpConnectMsAsync(string host, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            var sw = Stopwatch.StartNew();
            Task connectTask = client.ConnectAsync(host, port);
            Task delayTask = Task.Delay(timeoutMs, ct);
            Task winner = await Task.WhenAny(connectTask, delayTask).ConfigureAwait(false);
            sw.Stop();

            if (winner == connectTask && !connectTask.IsFaulted && client.Connected)
            {
                return sw.Elapsed.TotalMilliseconds;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FluentNet] TCP/53 DNS probe failed for {host}: {ex.Message}");
        }

        return null;
    }

    public static string GradeLatencySweep(LatencySweepResult result)
    {
        if (result.Received == 0 || result.PacketLossPercent >= 10) return "F";
        if (result.PacketLossPercent > 2) return "D";
        if (result.AvgMs <= 20 && result.JitterMs <= 3 && result.PacketLossPercent == 0) return "A+";
        if (result.AvgMs <= 45 && result.JitterMs <= 8 && result.PacketLossPercent == 0) return "A";
        if (result.AvgMs <= 80 && result.JitterMs <= 15) return "B";
        return "C";
    }
}
