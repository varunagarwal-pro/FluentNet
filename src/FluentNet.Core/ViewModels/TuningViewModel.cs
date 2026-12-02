using FluentNet.Core.Models;
using FluentNet.Core.Services;

namespace FluentNet.Core.ViewModels;

public sealed class TuningViewModel : ViewModelBase
{
    private readonly ProfileEngine _profileEngine;
    private readonly DiffEngine _diffEngine;
    private readonly Dictionary<string, string> _customOverrides = new(StringComparer.OrdinalIgnoreCase);

    private ProfileKind _activeProfile = ProfileKind.RecommendedOptimal;
    private int _speedMbps = 100;
    private bool _preserveLowLatencyRsc;
    private IReadOnlyList<ChangePlanItem> _pendingDiffs = Array.Empty<ChangePlanItem>();
    private int _alignmentPercent = 100;
    private string _alignmentSummary = "Aligned";

    public TuningViewModel(ProfileEngine? profileEngine = null, DiffEngine? diffEngine = null)
    {
        _profileEngine = profileEngine ?? new ProfileEngine();
        _diffEngine = diffEngine ?? new DiffEngine();
    }

    public ProfileKind ActiveProfile
    {
        get => _activeProfile;
        private set => SetProperty(ref _activeProfile, value);
    }

    public int SpeedMbps
    {
        get => _speedMbps;
        private set => SetProperty(ref _speedMbps, value);
    }

    public bool PreserveLowLatencyRsc
    {
        get => _preserveLowLatencyRsc;
        set => SetProperty(ref _preserveLowLatencyRsc, value);
    }

    public IReadOnlyDictionary<string, string> CustomOverrides => _customOverrides;

    public IReadOnlyList<ChangePlanItem> PendingDiffs
    {
        get => _pendingDiffs;
        private set
        {
            if (SetProperty(ref _pendingDiffs, value))
            {
                OnPropertyChanged(nameof(HasPendingChanges));
                OnPropertyChanged(nameof(PendingCount));
            }
        }
    }

    public int PendingCount => _pendingDiffs.Count;
    public bool HasPendingChanges => _pendingDiffs.Count > 0;
    public int AlignmentPercent { get => _alignmentPercent; private set => SetProperty(ref _alignmentPercent, value); }
    public string AlignmentSummary { get => _alignmentSummary; private set => SetProperty(ref _alignmentSummary, value); }

    public IReadOnlyDictionary<string, string> ApplyProfile(
        HostScanReport report,
        ProfileKind kind,
        NetworkAdapterInfo? selectedAdapter,
        bool includeBbr2Guard)
    {
        ActiveProfile = kind;
        IReadOnlyDictionary<string, string> target = kind == ProfileKind.Custom
            ? _customOverrides
            : _profileEngine.BuildTargetValues(kind, report, selectedAdapter, includeBbr2Guard);

        if (kind != ProfileKind.Custom)
        {
            _customOverrides.Clear();
            foreach (KeyValuePair<string, string> kv in target)
            {
                _customOverrides[kv.Key] = kv.Value;
            }
        }

        RecomputeAlignment(report);
        return target;
    }

    public void SetOverride(HostScanReport? report, string parameterKey, string value)
    {
        _customOverrides[parameterKey] = value;
        if (string.Equals(parameterKey, "tcp.congestion", StringComparison.OrdinalIgnoreCase) && report is not null)
        {
            _customOverrides["tcp.loopback_large_mtu"] =
                string.Equals(value, "BBR2", StringComparison.OrdinalIgnoreCase) && report.OsInfo.RequiresBbr2LoopbackGuard
                    ? "Disabled"
                    : "Enabled";
        }

        ActiveProfile = ProfileKind.Custom;
        if (report is not null)
        {
            RecomputeAlignment(report);
        }
    }

    public IReadOnlyDictionary<string, string> ApplySpeedTier(HostScanReport? report, int mbps)
    {
        SpeedMbps = Math.Max(10, mbps);
        bool keepRscOff = ActiveProfile == ProfileKind.GamingLowLatency ||
                          (_customOverrides.TryGetValue("offload.rsc", out string? rsc) &&
                           string.Equals(rsc, "Disabled", StringComparison.OrdinalIgnoreCase));
        IReadOnlyDictionary<string, string> overrides = _profileEngine.BuildSpeedTierOverrides(SpeedMbps, keepRscOff);
        foreach (KeyValuePair<string, string> kv in overrides)
        {
            _customOverrides[kv.Key] = kv.Value;
        }

        ActiveProfile = ProfileKind.Custom;
        if (report is not null)
        {
            RecomputeAlignment(report);
        }
        return overrides;
    }

    public void RecomputeAlignment(HostScanReport report)
    {
        IReadOnlyList<ChangePlanItem> diffs = _diffEngine.ComputeDiff(report, _customOverrides);
        PendingDiffs = diffs;

        int totalChecked = Math.Max(1, _customOverrides.Count);
        int aligned = Math.Max(0, totalChecked - diffs.Count);
        AlignmentPercent = (int)Math.Round(aligned * 100.0 / totalChecked);
        AlignmentSummary = diffs.Count == 0
            ? $"100% Aligned ({ActiveProfile})"
            : $"{AlignmentPercent}% • {diffs.Count} {(diffs.Count == 1 ? "Change" : "Changes")}";
    }
}
