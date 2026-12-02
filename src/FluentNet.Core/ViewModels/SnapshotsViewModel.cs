using FluentNet.Core.Models;
using FluentNet.Core.Services;

namespace FluentNet.Core.ViewModels;

public sealed record SnapshotEntryInfo(
    string FilePath,
    string SnapshotId,
    string ProfileName,
    int ChangeCount,
    string OsBuild,
    DateTimeOffset CreatedAtUtc,
    bool IsVerified);

public sealed class SnapshotsViewModel : ViewModelBase
{
    private readonly SnapshotManager _snapshotManager;
    private IReadOnlyList<SnapshotEntryInfo> _snapshots = Array.Empty<SnapshotEntryInfo>();
    private SnapshotEntryInfo? _selectedSnapshot;
    private SnapshotManifest? _inspectedManifest;
    private string _statusMessage = "Snapshots ready.";

    public SnapshotsViewModel(SnapshotManager? snapshotManager = null)
    {
        _snapshotManager = snapshotManager ?? new SnapshotManager();
    }

    public string SnapshotDirectory => _snapshotManager.SnapshotDirectory;
    public IReadOnlyList<SnapshotEntryInfo> Snapshots { get => _snapshots; private set => SetProperty(ref _snapshots, value); }
    public SnapshotEntryInfo? SelectedSnapshot { get => _selectedSnapshot; set => SetProperty(ref _selectedSnapshot, value); }
    public SnapshotManifest? InspectedManifest { get => _inspectedManifest; private set => SetProperty(ref _inspectedManifest, value); }
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }

    public async Task<IReadOnlyList<SnapshotEntryInfo>> RefreshAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> files = _snapshotManager.ListSnapshotFiles();
        var entries = new List<SnapshotEntryInfo>(files.Count);
        foreach (string path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SnapshotManifest? manifest = await _snapshotManager.LoadSnapshotAsync(path, cancellationToken).ConfigureAwait(false);
            if (manifest is null) continue;
            bool verified = await _snapshotManager.VerifySnapshotAsync(path, manifest.Items.Count, cancellationToken).ConfigureAwait(false);
            entries.Add(new SnapshotEntryInfo(
                path,
                manifest.SnapshotId,
                manifest.ProfileName,
                manifest.Items.Count,
                manifest.OsBuild,
                manifest.CreatedAtUtc,
                verified));
        }

        Snapshots = entries;
        StatusMessage = $"{entries.Count} snapshot(s) loaded.";
        return entries;
    }

    public async Task<SnapshotManifest?> InspectAsync(string filePath, CancellationToken cancellationToken = default)
    {
        SnapshotManifest? manifest = await _snapshotManager.LoadSnapshotAsync(filePath, cancellationToken).ConfigureAwait(false);
        InspectedManifest = manifest;
        StatusMessage = manifest is null
            ? "Could not parse snapshot manifest."
            : $"Loaded {manifest.SnapshotId} ({manifest.Items.Count} item(s)).";
        return manifest;
    }

    public async Task DeleteAsync(string filePath, CancellationToken cancellationToken = default)
    {
        _snapshotManager.DeleteSnapshot(filePath);
        if (string.Equals(SelectedSnapshot?.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
        {
            SelectedSnapshot = null;
            InspectedManifest = null;
        }
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        StatusMessage = "Snapshot deleted.";
    }

    public static IReadOnlyList<ChangePlanItem> BuildRevertPlan(SnapshotManifest manifest)
    {
        return manifest.Items
            .Select(i => i with { OldValue = i.NewValue, NewValue = i.OldValue })
            .ToList();
    }
}
