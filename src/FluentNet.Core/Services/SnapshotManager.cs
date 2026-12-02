using System.Globalization;
using System.IO;
using System.Text;
using FluentNet.Core.Models;
#if NET8_0_OR_GREATER
using System.Text.Json;
using FluentNet.Core.Serialization;
#endif

namespace FluentNet.Core.Services;

public sealed record SnapshotSummary(
    string FilePath,
    string FileName,
    string SnapshotId,
    string ProfileName,
    string OsBuild,
    DateTimeOffset CreatedAtUtc,
    int ChangeCount);

public sealed class SnapshotManager
{
    public string SnapshotDirectory { get; }

    public SnapshotManager(string? customDirectory = null)
    {
        SnapshotDirectory = customDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FluentNet",
            "Snapshots");
    }

    public static bool IsSafeSnapshotId(string? snapshotId)
    {
        if (snapshotId is null || string.IsNullOrWhiteSpace(snapshotId) || snapshotId.Length > 128) return false;
        if (snapshotId == "." || snapshotId.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
        foreach (char c in snapshotId)
        {
            if (!(char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.'))
            {
                return false;
            }
        }
        return true;
    }

    public async Task<string> SaveSnapshotAsync(SnapshotManifest manifest, CancellationToken cancellationToken = default)
    {
        if (!IsSafeSnapshotId(manifest.SnapshotId))
        {
            throw new ArgumentException($"Unsafe SnapshotId rejected: '{manifest.SnapshotId}'.", nameof(manifest));
        }

        Directory.CreateDirectory(SnapshotDirectory);
        string fullDir = Path.GetFullPath(SnapshotDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string filePath = Path.GetFullPath(Path.Combine(fullDir, $"{manifest.SnapshotId}.json"));
        if (!filePath.StartsWith(fullDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Snapshot path escapes SnapshotDirectory.", nameof(manifest));
        }

        string json = SerializeManifest(manifest);
#if NET8_0_OR_GREATER
        await File.WriteAllTextAsync(filePath, json, cancellationToken).ConfigureAwait(false);
#else
        await Task.Run(() => File.WriteAllText(filePath, json, Encoding.UTF8), cancellationToken).ConfigureAwait(false);
#endif
        return filePath;
    }

    public async Task<bool> VerifySnapshotAsync(string filePath, int expectedItemCount, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        SnapshotManifest? loaded = await LoadSnapshotAsync(filePath, cancellationToken).ConfigureAwait(false);
        return loaded is not null && loaded.Items.Count == expectedItemCount;
    }

    public async Task<SnapshotManifest?> LoadSnapshotAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath)) return null;
#if NET8_0_OR_GREATER
        string json = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, FluentNetJsonContext.Default.SnapshotManifest);
#else
        string json = await Task.Run(() => File.ReadAllText(filePath, Encoding.UTF8), cancellationToken).ConfigureAwait(false);
        return ParseManifestFallback(json);
#endif
    }

    public bool DeleteSnapshot(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        File.Delete(filePath);
        return true;
    }

    public IReadOnlyList<string> ListSnapshotFiles()
    {
        if (!Directory.Exists(SnapshotDirectory))
        {
            return Array.Empty<string>();
        }

        return Directory.GetFiles(SnapshotDirectory, "*.json")
            .OrderByDescending(File.GetCreationTimeUtc)
            .ToList();
    }

    public async Task<IReadOnlyList<SnapshotSummary>> ListSnapshotSummariesAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> files = ListSnapshotFiles();
        var list = new List<SnapshotSummary>(files.Count);
        foreach (string path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                SnapshotManifest? snap = await LoadSnapshotAsync(path, cancellationToken).ConfigureAwait(false);
                if (snap is not null)
                {
                    list.Add(new SnapshotSummary(
                        FilePath: path,
                        FileName: Path.GetFileName(path),
                        SnapshotId: snap.SnapshotId,
                        ProfileName: snap.ProfileName,
                        OsBuild: snap.OsBuild,
                        CreatedAtUtc: snap.CreatedAtUtc,
                        ChangeCount: snap.Items.Count));
                    continue;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Diagnostics.Debug.WriteLine($"[FluentNet] Failed to parse snapshot '{path}': {ex.Message}");
            }

            list.Add(new SnapshotSummary(
                FilePath: path,
                FileName: Path.GetFileName(path),
                SnapshotId: Path.GetFileNameWithoutExtension(path),
                ProfileName: "Snapshot",
                OsBuild: "Unknown",
                CreatedAtUtc: new DateTimeOffset(File.GetCreationTimeUtc(path), TimeSpan.Zero),
                ChangeCount: 0));
        }

        return list;
    }

    public static string SerializeManifest(SnapshotManifest manifest)
    {
#if NET8_0_OR_GREATER
        return JsonSerializer.Serialize(manifest, FluentNetJsonContext.Default.SnapshotManifest);
#else
        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine($"  \"snapshotId\": \"{Esc(manifest.SnapshotId)}\",");
        sb.AppendLine($"  \"createdAtUtc\": \"{manifest.CreatedAtUtc:O}\",");
        sb.AppendLine($"  \"osBuild\": \"{Esc(manifest.OsBuild)}\",");
        sb.AppendLine($"  \"profileName\": \"{Esc(manifest.ProfileName)}\",");
        sb.AppendLine("  \"items\": [");
        for (int i = 0; i < manifest.Items.Count; i++)
        {
            ChangePlanItem it = manifest.Items[i];
            string comma = i < manifest.Items.Count - 1 ? "," : string.Empty;
            sb.AppendLine("    {");
            sb.AppendLine($"      \"parameterId\": \"{Esc(it.ParameterId)}\",");
            sb.AppendLine($"      \"displayName\": \"{Esc(it.DisplayName)}\",");
            sb.AppendLine($"      \"oldValue\": \"{Esc(it.OldValue)}\",");
            sb.AppendLine($"      \"newValue\": \"{Esc(it.NewValue)}\",");
            sb.AppendLine($"      \"windowsDefaultValue\": \"{Esc(it.WindowsDefaultValue)}\",");
            sb.AppendLine($"      \"exactPath\": \"{Esc(it.ExactPath)}\",");
            sb.AppendLine($"      \"sourceKind\": \"{it.SourceKind}\",");
            sb.AppendLine($"      \"requiresReboot\": {(it.RequiresReboot ? "true" : "false")}");
            sb.AppendLine($"    }}{comma}");
        }
        sb.AppendLine("  ]");
        sb.AppendLine("}");
        return sb.ToString();
#endif
    }

#if !NET8_0_OR_GREATER
    private static string Esc(string? s)
        => (s ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
#endif

    public static SnapshotManifest? ParseManifestFallback(string json)
    {
        string id = ExtractStr(json, "snapshotId") ?? "unknown";
        string createdStr = ExtractStr(json, "createdAtUtc") ?? string.Empty;
        _ = DateTimeOffset.TryParse(createdStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset created);
        string osBuild = ExtractStr(json, "osBuild") ?? "Unknown";
        string profile = ExtractStr(json, "profileName") ?? "Unknown";

        var items = new List<ChangePlanItem>();
        int itemsIdx = json.IndexOf("\"items\"", StringComparison.OrdinalIgnoreCase);
        if (itemsIdx >= 0)
        {
            int pos = json.IndexOf('[', itemsIdx);
            while (pos >= 0 && pos < json.Length)
            {
                int objStart = FindNextCharOutsideStrings(json, '{', pos);
                if (objStart < 0) break;
                int objEnd = FindMatchingBrace(json, objStart);
                if (objEnd < 0) break;
                string block = json.Substring(objStart, objEnd - objStart + 1);
                string? pid = ExtractStr(block, "parameterId");
                if (!string.IsNullOrWhiteSpace(pid))
                {
                    _ = Enum.TryParse(ExtractStr(block, "sourceKind") ?? "Registry", true, out ParameterSourceKind sk);
                    bool reboot = block.IndexOf("\"requiresReboot\": true", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  block.IndexOf("\"requiresReboot\":true", StringComparison.OrdinalIgnoreCase) >= 0;
                    items.Add(new ChangePlanItem(
                        pid!,
                        ExtractStr(block, "displayName") ?? pid!,
                        ExtractStr(block, "oldValue") ?? string.Empty,
                        ExtractStr(block, "newValue") ?? string.Empty,
                        ExtractStr(block, "windowsDefaultValue") ?? string.Empty,
                        ExtractStr(block, "exactPath") ?? string.Empty,
                        sk,
                        reboot));
                }
                pos = objEnd + 1;
            }
        }

        return new SnapshotManifest(id, created == default ? DateTimeOffset.UtcNow : created, osBuild, profile, items);
    }

    private static string? ExtractStr(string json, string key)
    {
        string token = $"\"{key}\"";
        int idx = json.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        int colon = json.IndexOf(':', idx + token.Length);
        if (colon < 0) return null;
        int q1 = json.IndexOf('"', colon + 1);
        if (q1 < 0) return null;
        var sb = new StringBuilder();
        for (int i = q1 + 1; i < json.Length; i++)
        {
            char c = json[i];
            if (c == '\\' && i + 1 < json.Length)
            {
                char next = json[++i];
                sb.Append(next == 'n' ? '\n' : next == 'r' ? '\r' : next == 't' ? '\t' : next);
            }
            else if (c == '"')
            {
                return sb.ToString();
            }
            else
            {
                sb.Append(c);
            }
        }
        return null;
    }

    private static int FindNextCharOutsideStrings(string json, char target, int start)
    {
        bool inString = false;
        for (int i = start; i < json.Length; i++)
        {
            char c = json[i];
            if (inString)
            {
                if (c == '\\') { i++; continue; }
                if (c == '"') inString = false;
            }
            else
            {
                if (c == '"') inString = true;
                else if (c == ']') return -1;
                else if (c == target) return i;
            }
        }
        return -1;
    }

    private static int FindMatchingBrace(string json, int openBraceIdx)
    {
        int depth = 0;
        bool inString = false;
        for (int i = openBraceIdx; i < json.Length; i++)
        {
            char c = json[i];
            if (inString)
            {
                if (c == '\\') { i++; continue; }
                if (c == '"') inString = false;
            }
            else
            {
                if (c == '"') inString = true;
                else if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
        }
        return -1;
    }
}
