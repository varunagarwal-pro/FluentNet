using FluentNet.Core.Models;
using FluentNet.Core.Services;

namespace FluentNet.Core.ViewModels;

public sealed class OverviewViewModel : ViewModelBase
{
    private readonly HostScanner _scanner;
    private readonly Queue<double> _sparklineSamples = new(32);

    private HostScanReport? _lastReport;
    private bool _isScanning;
    private bool _showAllAdapters;
    private string _osSummary = "Scanning...";
    private string _cpuSummary = string.Empty;
    private string _primaryAdapterName = "None Active";
    private string _primaryLinkSummary = "No active link";
    private string _congestionSummary = "CUBIC";
    private string _bbrGuardSummary = "Standard Windows Stack";
    private string _overviewMeta = "Scanning your live network settings...";

    public OverviewViewModel(HostScanner? scanner = null)
    {
        _scanner = scanner ?? new HostScanner();
    }

    public HostScanReport? LastReport
    {
        get => _lastReport;
        private set => SetProperty(ref _lastReport, value);
    }

    public bool IsScanning
    {
        get => _isScanning;
        private set => SetProperty(ref _isScanning, value);
    }

    public bool ShowAllAdapters
    {
        get => _showAllAdapters;
        set
        {
            if (SetProperty(ref _showAllAdapters, value))
            {
                OnPropertyChanged(nameof(VisibleAdapters));
            }
        }
    }

    public string OsSummary { get => _osSummary; private set => SetProperty(ref _osSummary, value); }
    public string CpuSummary { get => _cpuSummary; private set => SetProperty(ref _cpuSummary, value); }
    public string PrimaryAdapterName { get => _primaryAdapterName; private set => SetProperty(ref _primaryAdapterName, value); }
    public string PrimaryLinkSummary { get => _primaryLinkSummary; private set => SetProperty(ref _primaryLinkSummary, value); }
    public string CongestionSummary { get => _congestionSummary; private set => SetProperty(ref _congestionSummary, value); }
    public string BbrGuardSummary { get => _bbrGuardSummary; private set => SetProperty(ref _bbrGuardSummary, value); }
    public string OverviewMeta { get => _overviewMeta; private set => SetProperty(ref _overviewMeta, value); }

    public IReadOnlyList<NetworkAdapterInfo> VisibleAdapters => FilterAdapters(_lastReport, _showAllAdapters);

    public async Task<HostScanReport> ScanAsync(CancellationToken cancellationToken = default)
    {
        IsScanning = true;
        OverviewMeta = "Scanning your live network settings...";
        try
        {
            HostScanReport report = await _scanner.ScanAsync(cancellationToken).ConfigureAwait(false);
            ApplyReport(report);
            return report;
        }
        finally
        {
            IsScanning = false;
        }
    }

    public void ApplyReport(HostScanReport report)
    {
        LastReport = report;
        OsEnvironmentInfo os = report.OsInfo;
        OsSummary = $"{os.ProductName} {os.DisplayVersion}";
        CpuSummary = $"Build {os.BuildNumber} • {os.PhysicalCoreCount}C / {os.LogicalProcessorCount}T";

        NetworkAdapterInfo? primary = report.Adapters.FirstOrDefault(a => a.IsUp);
        PrimaryAdapterName = primary?.Alias ?? "None Active";
        PrimaryLinkSummary = primary is not null
            ? $"{primary.LinkSpeedMbps} Mbps • MTU {primary.Ipv4Mtu}"
            : "No active link";

        string cong = report.Parameters.FirstOrDefault(p => p.Id == "tcp.congestion")?.CurrentValue ?? "CUBIC";
        string? tfo = report.Parameters.FirstOrDefault(p => p.Id == "tcp.fastopen")?.CurrentValue;
        CongestionSummary = cong;
        BbrGuardSummary = os.RequiresBbr2LoopbackGuard
            ? (tfo is not null ? $"24H2+ Guard Ready • TFO: {tfo}" : "24H2+ BBR2 Guard Ready")
            : (tfo is not null ? $"TCP Fast Open: {tfo}" : "Standard Windows Stack");

        OverviewMeta = $"{report.Parameters.Count} live network settings inspected  •  Automatic backup before every change";
        _sparklineSamples.Clear();
        OnPropertyChanged(nameof(VisibleAdapters));
    }

    public void RecordThroughputSample(double totalBytesPerSec)
    {
        _sparklineSamples.Enqueue(Math.Max(0, totalBytesPerSec));
        while (_sparklineSamples.Count > 30)
        {
            _sparklineSamples.Dequeue();
        }
        OnPropertyChanged(nameof(SparklinePointCount));
    }

    public int SparklinePointCount => _sparklineSamples.Count;

    public IReadOnlyList<(double X, double Y)> ComputeSparklineCoordinates(double width = 160.0, double height = 14.0)
    {
        if (_sparklineSamples.Count < 2)
        {
            return Array.Empty<(double X, double Y)>();
        }

        double max = Math.Max(1024.0, _sparklineSamples.Max());
        int count = _sparklineSamples.Count;
        var points = new List<(double X, double Y)>(count);
        int i = 0;
        foreach (double val in _sparklineSamples)
        {
            double x = (i * width) / Math.Max(1, count - 1);
            double y = height - Math.Min(height, (val / max) * height);
            points.Add((x, y));
            i++;
        }
        return points;
    }

    public static IReadOnlyList<NetworkAdapterInfo> FilterAdapters(HostScanReport? report, bool showAll)
    {
        if (report is null) return Array.Empty<NetworkAdapterInfo>();
        return report.Adapters
            .Where(a => showAll || !HostDiscoveryService.IsGhostSecondaryAdapter(a))
            .ToList();
    }
}
