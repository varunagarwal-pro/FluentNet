using System.Globalization;
using System.Text;
#if NET8_0_OR_GREATER
using System.Text.Json;
using FluentNet.Core.Serialization;
#endif

namespace FluentNet.Core.Services;

public sealed record BenchmarkSnapshot(
    DateTimeOffset CapturedAtUtc,
    string ProbeHost,
    int? PathMtu,
    LatencySweepResult? Latency,
    BufferbloatResult? Bufferbloat,
    IReadOnlyList<string> DnsServers);

public sealed record BenchmarkComparisonReport(
    DateTimeOffset GeneratedAtUtc,
    BenchmarkSnapshot Before,
    BenchmarkSnapshot After,
    double AvgLatencyDeltaMs,
    double JitterDeltaMs,
    int MtuDeltaBytes,
    double LoadedLatencyDeltaMs,
    string Summary);

public static class BenchmarkComparisonService
{
    public static BenchmarkComparisonReport Compare(BenchmarkSnapshot before, BenchmarkSnapshot after)
    {
        double avgDelta = Math.Round((after.Latency?.AvgMs ?? 0) - (before.Latency?.AvgMs ?? 0), 2);
        double jitterDelta = Math.Round((after.Latency?.JitterMs ?? 0) - (before.Latency?.JitterMs ?? 0), 2);
        int mtuDelta = (after.PathMtu ?? 0) - (before.PathMtu ?? 0);
        double loadedDelta = Math.Round((after.Bufferbloat?.LoadedDeltaMs ?? 0) - (before.Bufferbloat?.LoadedDeltaMs ?? 0), 2);

        string summary = string.Format(
            CultureInfo.InvariantCulture,
            "Host {0}: Avg Latency {1:+0.##;-0.##;0} ms, Jitter {2:+0.##;-0.##;0} ms, Path MTU {3:+#;-#;0} B",
            after.ProbeHost,
            avgDelta,
            jitterDelta,
            mtuDelta);

        return new BenchmarkComparisonReport(
            DateTimeOffset.UtcNow,
            before,
            after,
            avgDelta,
            jitterDelta,
            mtuDelta,
            loadedDelta,
            summary);
    }

    public static string ExportMarkdown(BenchmarkComparisonReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# FluentNet Before / After Network Benchmark Comparison");
        sb.AppendLine();
        sb.AppendLine($"- **Generated (UTC):** `{report.GeneratedAtUtc:O}`");
        sb.AppendLine($"- **Probe Host:** `{report.After.ProbeHost}`");
        sb.AppendLine($"- **Summary:** {report.Summary}");
        sb.AppendLine();
        sb.AppendLine("| Metric | Before | After | Delta |");
        sb.AppendLine("|---|---:|---:|---:|");

        string beforeAvg = Fmt(report.Before.Latency?.AvgMs);
        string afterAvg = Fmt(report.After.Latency?.AvgMs);
        string deltaAvg = Fmt(report.AvgLatencyDeltaMs);
        sb.AppendLine($"| Avg Latency (ms) | {beforeAvg} | {afterAvg} | {deltaAvg} |");

        string beforeJit = Fmt(report.Before.Latency?.JitterMs);
        string afterJit = Fmt(report.After.Latency?.JitterMs);
        string deltaJit = Fmt(report.JitterDeltaMs);
        sb.AppendLine($"| Jitter (ms) | {beforeJit} | {afterJit} | {deltaJit} |");

        string beforeMtu = report.Before.PathMtu?.ToString(CultureInfo.InvariantCulture) ?? "N/A";
        string afterMtu = report.After.PathMtu?.ToString(CultureInfo.InvariantCulture) ?? "N/A";
        string deltaMtu = report.MtuDeltaBytes.ToString(CultureInfo.InvariantCulture);
        sb.AppendLine($"| Path MTU (bytes) | {beforeMtu} | {afterMtu} | {deltaMtu} |");

        if (report.Before.Bufferbloat is not null || report.After.Bufferbloat is not null)
        {
            sb.AppendLine($"| Bufferbloat Grade | {report.Before.Bufferbloat?.Grade ?? "N/A"} | {report.After.Bufferbloat?.Grade ?? "N/A"} | {Fmt(report.LoadedLatencyDeltaMs)} ms |");
        }

        sb.AppendLine();
        sb.AppendLine($"- **DNS Before:** {(report.Before.DnsServers.Count > 0 ? string.Join(", ", report.Before.DnsServers) : "DHCP")}");
        sb.AppendLine($"- **DNS After:** {(report.After.DnsServers.Count > 0 ? string.Join(", ", report.After.DnsServers) : "DHCP")}");
        return sb.ToString();
    }

    public static string ExportJson(BenchmarkComparisonReport report)
    {
#if NET8_0_OR_GREATER
        return JsonSerializer.Serialize(report, FluentNetJsonContext.Default.BenchmarkComparisonReport);
#else
        return string.Format(
            CultureInfo.InvariantCulture,
            "{{\n  \"generatedAtUtc\": \"{0:O}\",\n  \"avgLatencyDeltaMs\": {1},\n  \"jitterDeltaMs\": {2},\n  \"mtuDeltaBytes\": {3},\n  \"loadedLatencyDeltaMs\": {4},\n  \"summary\": \"{5}\"\n}}",
            report.GeneratedAtUtc,
            report.AvgLatencyDeltaMs,
            report.JitterDeltaMs,
            report.MtuDeltaBytes,
            report.LoadedLatencyDeltaMs,
            report.Summary.Replace("\"", "\\\""));
#endif
    }

    private static string Fmt(double? value)
        => value.HasValue ? value.Value.ToString("0.##", CultureInfo.InvariantCulture) : "N/A";
}
