using FluentNet.Core.Models;
using FluentNet.Core.Services;

namespace FluentNet.Core.ViewModels;

public sealed class DnsViewModel : ViewModelBase
{
    private readonly DnsOptimizerService _dns;
    private IReadOnlyList<DnsBenchmarkResult> _benchmarkResults = Array.Empty<DnsBenchmarkResult>();
    private DnsPreset? _selectedPreset;
    private bool _includeIpv6AndDoh;
    private bool _isBenchmarking;
    private string _statusMessage = "Ready to benchmark or apply DNS presets.";

    public DnsViewModel(DnsOptimizerService? dns = null)
    {
        _dns = dns ?? new DnsOptimizerService();
        _selectedPreset = DnsOptimizerService.Presets.FirstOrDefault();
    }

    public IReadOnlyList<DnsPreset> Presets => DnsOptimizerService.Presets;

    public DnsPreset? SelectedPreset
    {
        get => _selectedPreset;
        set => SetProperty(ref _selectedPreset, value);
    }

    public bool IncludeIpv6AndDoh
    {
        get => _includeIpv6AndDoh;
        set => SetProperty(ref _includeIpv6AndDoh, value);
    }

    public bool IsBenchmarking
    {
        get => _isBenchmarking;
        private set => SetProperty(ref _isBenchmarking, value);
    }

    public IReadOnlyList<DnsBenchmarkResult> BenchmarkResults
    {
        get => _benchmarkResults;
        private set => SetProperty(ref _benchmarkResults, value);
    }

    public DnsPreset? FastestPreset => _benchmarkResults.FirstOrDefault(r => r.Reachable)?.Preset;

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public async Task<IReadOnlyList<DnsBenchmarkResult>> BenchmarkAsync(CancellationToken cancellationToken = default)
    {
        IsBenchmarking = true;
        StatusMessage = "Benchmarking public DNS resolvers (TCP/53)...";
        try
        {
            IReadOnlyList<DnsBenchmarkResult> results = await _dns.BenchmarkResolversAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            BenchmarkResults = results;
            DnsBenchmarkResult? fastest = results.FirstOrDefault(r => r.Reachable);
            if (fastest is not null)
            {
                SelectedPreset = fastest.Preset;
                StatusMessage = $"Fastest resolver: {fastest.Preset.Name} ({fastest.LatencyMs:0.0} ms)";
            }
            else
            {
                StatusMessage = "No DNS presets responded within timeout.";
            }
            OnPropertyChanged(nameof(FastestPreset));
            return results;
        }
        finally
        {
            IsBenchmarking = false;
        }
    }

    public IReadOnlyList<ChangePlanItem> BuildPlanForAdapter(NetworkAdapterInfo adapter, OsEnvironmentInfo? osInfo, DnsPreset? presetOverride = null)
    {
        DnsPreset? preset = presetOverride ?? SelectedPreset;
        if (preset is null)
        {
            return Array.Empty<ChangePlanItem>();
        }

        bool includeDoh = IncludeIpv6AndDoh && (osInfo?.IsWindows11 ?? true);
        return DnsOptimizerService.BuildDnsPlanItems(adapter, preset, IncludeIpv6AndDoh, includeDoh);
    }
}
