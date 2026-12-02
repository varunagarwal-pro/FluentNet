using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace FluentNet.Core.Services;

public sealed record MtuProbeResult(string Host, int LargestPayloadBytes, int LargestMtu, bool Succeeded, string StatusMessage);

public sealed record LatencySweepResult(string Host, int Sent, int Received, double PacketLossPercent, double MinMs, double AvgMs, double MaxMs, double JitterMs);

public sealed record TraceHopResult(int Hop, string Address, long RoundTripMs, string Status);

public sealed record BufferbloatResult(
    string ProbeHost,
    double IdleMedianMs,
    double IdleP95Ms,
    double LoadedMedianMs,
    double LoadedP95Ms,
    double LoadedDeltaMs,
    double ThroughputMbps,
    string Grade,
    string Summary);

public sealed class IcmpDiagnosticsService
{
    private const byte IpFlagDontFragment = 0x02;
    private const uint IpSuccess = 0;
    private const uint IpPacketTooBig = 11009;
    private const uint IpReqTimedOut = 11010;
    private const uint IpTtlExpiredTransit = 11013;

    [StructLayout(LayoutKind.Sequential)]
    private struct IpOptionInformation
    {
        public byte Ttl;
        public byte Tos;
        public byte Flags;
        public byte OptionsSize;
        public IntPtr OptionsData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IpOptionInformation32
    {
        public byte Ttl;
        public byte Tos;
        public byte Flags;
        public byte OptionsSize;
        public uint OptionsData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IcmpEchoReply32
    {
        public uint Address;
        public uint Status;
        public uint RoundTripTime;
        public ushort DataSize;
        public ushort Reserved;
        public uint Data;
        public IpOptionInformation32 Options;
    }

    public static int ReplyStructSizeBytes => Marshal.SizeOf<IcmpEchoReply32>();

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern IntPtr IcmpCreateFile();

    [DllImport("iphlpapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IcmpCloseHandle(IntPtr icmpHandle);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint IcmpSendEcho(
        IntPtr icmpHandle,
        uint destinationAddress,
        byte[] requestData,
        ushort requestSize,
        ref IpOptionInformation requestOptions,
        byte[] replyBuffer,
        uint replySize,
        uint timeout);

    public Task<MtuProbeResult> DiscoverLargestMtuAsync(
        string host,
        int minPayload = 500,
        int maxPayload = 1472,
        int timeoutMs = 1500,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            if (!TryResolveIpv4(host, out uint destAddr))
            {
                return new MtuProbeResult(host, 0, 0, false, "DNS resolution to IPv4 failed.");
            }

            IntPtr handle = IcmpCreateFile();
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                return new MtuProbeResult(host, 0, 0, false, "Failed to open ICMP handle.");
            }

            try
            {
                int low = minPayload;
                int high = maxPayload;
                int bestPayload = -1;

                while (low <= high)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int mid = low + ((high - low) / 2);
                    (uint status, _) = SendSingleEcho(handle, destAddr, mid, ttl: 128, dontFragment: true, timeoutMs);

                    if (status == IpSuccess)
                    {
                        bestPayload = mid;
                        low = mid + 1;
                    }
                    else
                    {
                        high = mid - 1;
                    }
                }

                if (bestPayload < 0)
                {
                    return new MtuProbeResult(host, 0, 0, false, "Host did not respond to DF ICMP probes.");
                }

                int mtu = bestPayload + 28;
                return new MtuProbeResult(host, bestPayload, mtu, true, $"Largest non-fragmented payload {bestPayload} bytes (MTU = {mtu}).");
            }
            finally
            {
                IcmpCloseHandle(handle);
            }
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<LatencySweepResult>> MeasureLatencySweepAsync(
        IEnumerable<string> hosts,
        int pingsPerHost = 4,
        int payloadBytes = 32,
        int timeoutMs = 1500,
        CancellationToken cancellationToken = default)
    {
        Task<LatencySweepResult>[] tasks = hosts
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => Task.Run(() => ProbeHostLatency(h.Trim(), pingsPerHost, payloadBytes, timeoutMs, cancellationToken), cancellationToken))
            .ToArray();

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<TraceHopResult>> TraceRouteAsync(
        string host,
        int maxHops = 30,
        int timeoutMs = 1500,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<TraceHopResult>>(() =>
        {
            var hops = new List<TraceHopResult>();
            if (!TryResolveIpv4(host, out uint destAddr))
            {
                hops.Add(new TraceHopResult(1, "*", 0, "DNS resolution failed"));
                return hops;
            }

            IntPtr handle = IcmpCreateFile();
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                hops.Add(new TraceHopResult(1, "*", 0, "ICMP handle failed"));
                return hops;
            }

            try
            {
                int clampedHops = Math.Max(1, Math.Min(maxHops, 255));
                for (int ttl = 1; ttl <= clampedHops; ttl++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    (uint status, uint rtt, uint replyAddr) = SendSingleEchoWithAddress(handle, destAddr, 32, (byte)ttl, false, timeoutMs);
                    string addrStr = replyAddr == 0 ? "*" : new IPAddress(replyAddr).ToString();
                    string statusText = status switch
                    {
                        IpSuccess => "Reached",
                        IpTtlExpiredTransit => "Transit",
                        IpReqTimedOut => "TimedOut",
                        _ => $"Status {status}"
                    };

                    hops.Add(new TraceHopResult(ttl, addrStr, rtt, statusText));
                    if (status == IpSuccess && replyAddr == destAddr)
                    {
                        break;
                    }
                }

                return hops;
            }
            finally
            {
                IcmpCloseHandle(handle);
            }
        }, cancellationToken);
    }

    private static (uint Status, uint RttMs, uint ReplyAddress) SendSingleEchoWithAddress(
        IntPtr handle,
        uint destAddr,
        int payloadSize,
        byte ttl,
        bool dontFragment,
        int timeoutMs)
    {
        int safePayload = Math.Max(0, Math.Min(payloadSize, 65500));
        byte[] payload = new byte[safePayload];
        var opts = new IpOptionInformation
        {
            Ttl = ttl,
            Flags = dontFragment ? IpFlagDontFragment : (byte)0
        };

        int replyStructSize = Marshal.SizeOf<IcmpEchoReply32>();
        byte[] replyBuffer = new byte[replyStructSize + payload.Length + 64];

        uint count = IcmpSendEcho(handle, destAddr, payload, (ushort)payload.Length, ref opts, replyBuffer, (uint)replyBuffer.Length, (uint)Math.Max(1, timeoutMs));
        if (count == 0)
        {
            return (IpReqTimedOut, 0, 0);
        }

        GCHandle pinned = GCHandle.Alloc(replyBuffer, GCHandleType.Pinned);
        try
        {
            IcmpEchoReply32 reply = Marshal.PtrToStructure<IcmpEchoReply32>(pinned.AddrOfPinnedObject());
            return (reply.Status, reply.RoundTripTime, reply.Address);
        }
        finally
        {
            pinned.Free();
        }
    }

    private static LatencySweepResult ProbeHostLatency(
        string host,
        int pingsPerHost,
        int payloadBytes,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        int count = Math.Max(1, pingsPerHost);
        if (!TryResolveIpv4(host, out uint destAddr))
        {
            return new LatencySweepResult(host, count, 0, 100.0, 0, 0, 0, 0);
        }

        IntPtr handle = IcmpCreateFile();
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            return new LatencySweepResult(host, count, 0, 100.0, 0, 0, 0, 0);
        }

        try
        {
            var rtts = new List<double>(count);
            for (int i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (uint status, uint rtt) = SendSingleEcho(handle, destAddr, payloadBytes, ttl: 128, dontFragment: false, timeoutMs);
                if (status == IpSuccess)
                {
                    rtts.Add(rtt);
                }
            }

            if (rtts.Count == 0)
            {
                return new LatencySweepResult(host, count, 0, 100.0, 0, 0, 0, 0);
            }

            double min = rtts.Min();
            double max = rtts.Max();
            double avg = rtts.Average();
            double jitter = rtts.Count > 1
                ? rtts.Zip(rtts.Skip(1), (a, b) => Math.Abs(b - a)).Average()
                : 0.0;
            double loss = ((count - rtts.Count) * 100.0) / count;

            return new LatencySweepResult(host, count, rtts.Count, Math.Round(loss, 1), min, Math.Round(avg, 2), max, Math.Round(jitter, 2));
        }
        finally
        {
            IcmpCloseHandle(handle);
        }
    }

    private static (uint Status, uint RttMs) SendSingleEcho(
        IntPtr handle,
        uint destAddr,
        int payloadSize,
        byte ttl,
        bool dontFragment,
        int timeoutMs)
    {
        (uint status, uint rtt, _) = SendSingleEchoWithAddress(handle, destAddr, payloadSize, ttl, dontFragment, timeoutMs);
        return (status, rtt);
    }

    private static bool TryResolveIpv4(string host, out uint address)
    {
        address = 0;
        try
        {
            if (IPAddress.TryParse(host, out IPAddress? parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
            {
                address = BitConverter.ToUInt32(parsed.GetAddressBytes(), 0);
                return true;
            }

            IPAddress[] ips = Dns.GetHostAddresses(host);
            IPAddress? ipv4 = ips.FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork);
            if (ipv4 is null)
            {
                return false;
            }

            address = BitConverter.ToUInt32(ipv4.GetAddressBytes(), 0);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FluentNet] DNS resolution failed for '{host}': {ex.Message}");
            return false;
        }
    }

    private static readonly HttpClient BufferbloatHttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static string GradeBufferbloat(double loadedDeltaMs)
    {
        if (loadedDeltaMs < 5.0) return "A+";
        if (loadedDeltaMs < 15.0) return "A";
        if (loadedDeltaMs < 30.0) return "B";
        if (loadedDeltaMs < 60.0) return "C";
        if (loadedDeltaMs < 150.0) return "D";
        return "F";
    }

    public static BufferbloatResult ComputeBufferbloatResult(
        string probeHost,
        IReadOnlyList<double> idleRtts,
        IReadOnlyList<double> loadedRtts,
        long bytesTransferred,
        double elapsedSeconds)
    {
        if (idleRtts.Count == 0 || loadedRtts.Count == 0)
        {
            return new BufferbloatResult(probeHost, 0, 0, 0, 0, 0, 0, "N/A", "Insufficient ICMP replies during idle or loaded phase.");
        }

        double idleMedian = Percentile(idleRtts, 0.50);
        double idleP95 = Percentile(idleRtts, 0.95);
        double loadedMedian = Percentile(loadedRtts, 0.50);
        double loadedP95 = Percentile(loadedRtts, 0.95);
        double delta = Math.Round(Math.Max(0.0, loadedMedian - idleMedian), 2);
        double mbps = Math.Round((bytesTransferred * 8.0) / (Math.Max(0.1, elapsedSeconds) * 1_000_000.0), 2);
        string grade = GradeBufferbloat(delta);
        string summary = $"Bufferbloat Grade {grade}: Idle {idleMedian:0.#}ms (P95 {idleP95:0.#}ms) -> Loaded {loadedMedian:0.#}ms (P95 {loadedP95:0.#}ms), +{delta:0.#}ms delta @ {mbps:0.#} Mbps.";
        return new BufferbloatResult(probeHost, Math.Round(idleMedian, 2), Math.Round(idleP95, 2), Math.Round(loadedMedian, 2), Math.Round(loadedP95, 2), delta, mbps, grade, summary);
    }

    public async Task<BufferbloatResult> MeasureBufferbloatAsync(
        string probeHost = "1.1.1.1",
        string? loadUrl = null,
        int idlePings = 8,
        int durationSeconds = 5,
        int parallelStreams = 3,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveIpv4(probeHost, out uint destAddr))
        {
            return new BufferbloatResult(probeHost, 0, 0, 0, 0, 0, 0, "N/A", "DNS resolution to IPv4 failed.");
        }

        string effectiveUrl = string.IsNullOrWhiteSpace(loadUrl)
            ? "https://speed.cloudflare.com/__down?bytes=15000000"
            : loadUrl!;
        if (!Uri.TryCreate(effectiveUrl, UriKind.Absolute, out Uri? loadUri) || loadUri.Scheme != Uri.UriSchemeHttps)
        {
            return new BufferbloatResult(probeHost, 0, 0, 0, 0, 0, 0, "N/A", "Invalid HTTPS load URL.");
        }

        var idleRtts = new List<double>();
        var loadedRtts = new List<double>();

        await Task.Run(() =>
        {
            IntPtr handle = IcmpCreateFile();
            if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return;
            try
            {
                int count = Math.Max(3, idlePings);
                for (int i = 0; i < count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    (uint status, uint rtt) = SendSingleEcho(handle, destAddr, 32, 128, false, 1000);
                    if (status == IpSuccess) idleRtts.Add(rtt);
                }
            }
            finally
            {
                IcmpCloseHandle(handle);
            }
        }, cancellationToken).ConfigureAwait(false);

        if (idleRtts.Count == 0)
        {
            return new BufferbloatResult(probeHost, 0, 0, 0, 0, 0, 0, "N/A", "No idle ICMP replies from probe host.");
        }

        long totalBytes = 0;
        var sw = Stopwatch.StartNew();
        using var phaseCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        phaseCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(2, Math.Min(durationSeconds, 15))));

        Task icmpLoadTask = Task.Run(async () =>
        {
            IntPtr handle = IcmpCreateFile();
            if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return;
            try
            {
                while (!phaseCts.IsCancellationRequested)
                {
                    (uint status, uint rtt) = SendSingleEcho(handle, destAddr, 32, 128, false, 1000);
                    if (status == IpSuccess) loadedRtts.Add(rtt);
                    try { await Task.Delay(150, phaseCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
            finally
            {
                IcmpCloseHandle(handle);
            }
        });

        int streams = Math.Max(1, Math.Min(parallelStreams, 4));
        Task[] dlTasks = Enumerable.Range(0, streams).Select(_ => Task.Run(async () =>
        {
            byte[] buf = new byte[65536];
            try
            {
                using HttpResponseMessage resp = await BufferbloatHttpClient.GetAsync(loadUri, HttpCompletionOption.ResponseHeadersRead, phaseCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return;
                using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                while (!phaseCts.IsCancellationRequested)
                {
                    int read = await stream.ReadAsync(buf, 0, buf.Length, phaseCts.Token).ConfigureAwait(false);
                    if (read <= 0) break;
                    Interlocked.Add(ref totalBytes, read);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when timed load phase ends
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[FluentNet] Bufferbloat stream ended: {ex.Message}");
            }
        })).ToArray();

        await Task.WhenAll(dlTasks.Append(icmpLoadTask)).ConfigureAwait(false);
        sw.Stop();
        cancellationToken.ThrowIfCancellationRequested();

        return ComputeBufferbloatResult(probeHost, idleRtts, loadedRtts, totalBytes, sw.Elapsed.TotalSeconds);
    }

    private static double Percentile(IReadOnlyList<double> values, double percentile)
    {
        double[] sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 1) return sorted[0];
        double idx = percentile * (sorted.Length - 1);
        int lo = (int)Math.Floor(idx);
        int hi = (int)Math.Ceiling(idx);
        return lo == hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo);
    }
}
