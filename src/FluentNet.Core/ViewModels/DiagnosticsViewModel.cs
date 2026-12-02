using FluentNet.Core.Models;
using FluentNet.Core.Services;

namespace FluentNet.Core.ViewModels;

public sealed class DiagnosticsViewModel : ViewModelBase
{
    private readonly IcmpDiagnosticsService _icmp;
    private bool _isRunning;
    private string _targetHosts = "1.1.1.1, 8.8.8.8, www.speedguide.net";
    private string _bdpSummary = string.Empty;
    private string _outputLog = string.Empty;
    private LatencySweepResult? _lastLatencySweep;
    private BufferbloatResult? _lastBufferbloat;
    private BenchmarkSnapshot? _baselineSnapshot;
    private BenchmarkComparisonReport? _lastComparison;

    public DiagnosticsViewModel(IcmpDiagnosticsService? icmp = null)
    {
        _icmp = icmp ?? new IcmpDiagnosticsService();
    }

    public bool IsRunning { get => _isRunning; set => SetProperty(ref _isRunning, value); }
    public string TargetHosts { get => _targetHosts; set => SetProperty(ref _targetHosts, value); }
    public string BdpSummary { get => _bdpSummary; private set => SetProperty(ref _bdpSummary, value); }
    public string OutputLog { get => _outputLog; private set => SetProperty(ref _outputLog, value); }
    public LatencySweepResult? LastLatencySweep { get => _lastLatencySweep; set => SetProperty(ref _lastLatencySweep, value); }
    public BufferbloatResult? LastBufferbloat { get => _lastBufferbloat; set => SetProperty(ref _lastBufferbloat, value); }
    public BenchmarkSnapshot? BaselineSnapshot { get => _baselineSnapshot; private set => SetProperty(ref _baselineSnapshot, value); }
    public BenchmarkComparisonReport? LastComparison { get => _lastComparison; private set => SetProperty(ref _lastComparison, value); }

    public bool TryCalculateBdp(double bandwidthMbps, double latencyMs, int mtu, out BdpResult? result, out string message)
    {
        if (double.IsNaN(bandwidthMbps) || double.IsInfinity(bandwidthMbps) || bandwidthMbps <= 0 || bandwidthMbps > 100_000)
        {
            result = null;
            message = "Enter a valid bandwidth between 0.1 and 100000 Mbps.";
            BdpSummary = message;
            return false;
        }

        if (double.IsNaN(latencyMs) || double.IsInfinity(latencyMs) || latencyMs <= 0 || latencyMs > 60_000)
        {
            result = null;
            message = "Enter a valid RTT latency between 0.1 and 60000 ms.";
            BdpSummary = message;
            return false;
        }

        if (mtu < 68 || mtu > 9000)
        {
            result = null;
            message = "Enter a valid MTU between 68 and 9000 bytes.";
            BdpSummary = message;
            return false;
        }

        result = BdpCalculator.Calculate(bandwidthMbps, BandwidthUnit.Mbps, latencyMs, mtu);
        message = $"BDP: {result.BdpBytes:N0} B  •  MSS: {result.Mss} B  •  RWIN: {result.SuggestedRwinBytes:N0} B (Scale {result.RecommendedScaleFactor})";
        BdpSummary = message;
        return true;
    }

    public BenchmarkSnapshot CaptureBaseline(string targetHost, NetworkAdapterInfo? adapter)
    {
        var snap = new BenchmarkSnapshot(
            DateTimeOffset.UtcNow,
            string.IsNullOrWhiteSpace(targetHost) ? "1.1.1.1" : targetHost.Trim(),
            adapter?.Ipv4Mtu ?? 1500,
            LastLatencySweep,
            LastBufferbloat,
            adapter?.DnsServers ?? Array.Empty<string>());
        BaselineSnapshot = snap;
        return snap;
    }

    public BenchmarkComparisonReport? CompareWithCurrent(string targetHost, NetworkAdapterInfo? adapter)
    {
        if (BaselineSnapshot is null)
        {
            return null;
        }

        var current = new BenchmarkSnapshot(
            DateTimeOffset.UtcNow,
            string.IsNullOrWhiteSpace(targetHost) ? BaselineSnapshot.ProbeHost : targetHost.Trim(),
            adapter?.Ipv4Mtu ?? BaselineSnapshot.PathMtu,
            LastLatencySweep,
            LastBufferbloat,
            adapter?.DnsServers ?? Array.Empty<string>());
        BenchmarkComparisonReport report = BenchmarkComparisonService.Compare(BaselineSnapshot, current);
        LastComparison = report;
        return report;
    }

    public async Task<MtuProbeResult> RunPathMtuAsync(string host, CancellationToken cancellationToken = default)
        => await _icmp.DiscoverLargestMtuAsync(host, cancellationToken: cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<LatencySweepResult>> RunLatencySweepAsync(IEnumerable<string> hosts, int pingsPerHost = 5, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<LatencySweepResult> results = await _icmp.MeasureLatencySweepAsync(hosts, pingsPerHost, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (results.Count > 0)
        {
            LastLatencySweep = results[0];
        }
        return results;
    }

    public void AppendLog(string block)
    {
        OutputLog = string.IsNullOrEmpty(OutputLog) ? block : block + Environment.NewLine + Environment.NewLine + OutputLog;
    }

    public void ClearLog() => OutputLog = string.Empty;
}
