using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using FluentNet.Core.Models;
using FluentNet.Core.Services;

namespace FluentNet.Classic;

public partial class MainWindow : Window
{
    private readonly HostScanner _scanner = new();
    private readonly ProfileEngine _profileEngine = new();
    private readonly DiffEngine _diffEngine = new();
    private readonly ApplyEngine _applyEngine = new();
    private readonly SnapshotManager _snapshotManager = new();
    private readonly IcmpDiagnosticsService _icmp = new();
    private readonly DnsOptimizerService _dns = new();
    private readonly UpdateService _updater = new();
    private readonly string _appVersion;

    private HostScanReport? _lastReport;
    private Dictionary<string, string> _customOverrides = new(StringComparer.OrdinalIgnoreCase);
    private List<AdapterAdvancedPropertyInfo> _driverPropsForNic = new();
    private CancellationTokenSource? _diagCts;
    private bool _syncing;

    public MainWindow()
    {
        InitializeComponent();
        _appVersion = UpdateService.GetInstalledVersion(typeof(MainWindow).Assembly);
        ClassicVersionText.Text = $"v{_appVersion} • MIT Open Source";
        string mode = ElevationLauncher.IsProcessElevated() ? "Administrator" : "Standard";
        Title = $"FluentNet Classic (x64 Portable • {mode}) v{_appVersion} — by {AppLinks.DeveloperName}";
        PopulateDnsPresets();
        Loaded += async (_, _) => await RunScanAsync();
        Closed += (_, _) =>
        {
            _diagCts?.Cancel();
            _diagCts?.Dispose();
        };
    }

    private void PopulateDnsPresets()
    {
        var items = new List<string>();
        foreach (DnsPreset preset in DnsOptimizerService.Presets)
        {
            items.Add($"{preset.Name} ({preset.PrimaryIpv4} / {preset.SecondaryIpv4})");
        }
        items.Add("DHCP (Automatic)");
        DnsPresetCombo.ItemsSource = items;
        if (items.Count > 0) DnsPresetCombo.SelectedIndex = 0;
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        DashboardPanel.Visibility = tag == "dashboard" ? Visibility.Visible : Visibility.Collapsed;
        GeneralPanel.Visibility = tag == "general" ? Visibility.Visible : Visibility.Collapsed;
        AdvancedPanel.Visibility = tag == "advanced" ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticsPanel.Visibility = tag == "diagnostics" ? Visibility.Visible : Visibility.Collapsed;
        SnapshotsPanel.Visibility = tag == "snapshots" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "snapshots") SnapshotsList.ItemsSource = _snapshotManager.ListSnapshotFiles().ToList();
    }

    private async Task RunScanAsync()
    {
        StatusText.Text = "Scanning host (OS, true CPU cores, NICs, native CIM/WMI, 64-bit Registry)...";
        try
        {
            _lastReport = await _scanner.ScanAsync();
            OsEnvironmentInfo os = _lastReport.OsInfo;
            HostSummaryText.Text = $"{os.ProductName} {os.DisplayVersion} (Build {os.BuildNumber})  •  {os.PhysicalCoreCount}C / {os.LogicalProcessorCount}T  •  BBR2: {(os.SupportsBbr2 ? "Supported" : "No")}";

            List<NetworkAdapterInfo> visible = _lastReport.Adapters
                .Where(a => !HostDiscoveryService.IsGhostSecondaryAdapter(a))
                .ToList();

            AdaptersGrid.ItemsSource = visible.Select(a => new
            {
                a.Alias,
                a.MediaKind,
                StatusText = a.IsUp ? "UP" : "DOWN",
                SpeedText = $"{a.LinkSpeedMbps} Mbps",
                a.Ipv4Mtu,
                Ipv4Display = a.Ipv4Address ?? "Not connected",
                a.Description
            }).ToList();

            AdapterCombo.ItemsSource = visible.Select(a => $"{a.Alias} ({a.LinkSpeedMbps} Mbps)").ToList();
            if (visible.Count > 0 && (AdapterCombo.SelectedIndex < 0 || AdapterCombo.SelectedIndex >= visible.Count))
            {
                _syncing = true;
                AdapterCombo.SelectedIndex = 0;
                MtuBox.Text = visible[0].Ipv4Mtu.ToString();
                PppoeCheck.IsChecked = visible[0].IsPppoe;
                _syncing = false;
            }

            ApplyProfileToControls(GetActiveProfile());
            int pending = _diffEngine.ComputeDiff(_lastReport, _customOverrides).Count;
            string alignText = pending == 0 ? "All settings aligned" : $"{pending} pending {(pending == 1 ? "change" : "changes")}";
            StatusText.Text = $"Ready: {visible.Count} adapter(s), {_lastReport.Parameters.Count} live parameters • {alignText}.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Scan failed: {ex.Message}";
        }
    }

    private void ApplyProfileToControls(ProfileKind kind)
    {
        if (_lastReport is null) return;
        NetworkAdapterInfo? nic = GetSelectedAdapter();
        bool bbr2 = CmbCongestion.SelectedItem is ComboBoxItem ci && ci.Content?.ToString() == "BBR2";
        IReadOnlyDictionary<string, string> target = kind == ProfileKind.Custom
            ? _customOverrides
            : _profileEngine.BuildTargetValues(kind, _lastReport, nic, kind != ProfileKind.WindowsDefault && kind != ProfileKind.Current && bbr2);

        if (kind != ProfileKind.Custom)
        {
            _customOverrides = target.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        }

        _syncing = true;
        SelectCombo(CmbAutoTuning, Get("tcp.autotuning", "Normal"));
        SelectCombo(CmbHeuristics, Get("tcp.heuristics", "Disabled"));
        SelectCombo(CmbCongestion, Get("tcp.congestion", "CUBIC"));
        SelectCombo(CmbEcn, Get("tcp.ecn", "Disabled"));
        SelectCombo(CmbRss, Get("offload.rss", "Enabled"));
        SelectCombo(CmbRsc, Get("offload.rsc", "Enabled"));
        SelectCombo(CmbTimestamps, Get("tcp.timestamps", "Disabled"));
        SelectCombo(CmbTtl, Get("reg.default_ttl", "64"));
        SelectCombo(CmbAckFreq, Get("reg.nagle.ack_freq", "NotSet"));
        SelectCombo(CmbNoDelay, Get("reg.nagle.nodelay", "NotSet"));
        SelectCombo(CmbDelAck, Get("reg.nagle.delack_ticks", "NotSet"));
        SelectCombo(CmbInitialRto, Get("tcp.initialrto", "NotSet"));
        SelectCombo(CmbMaxSynRetx, Get("tcp.maxsynretx", "NotSet"));
        SelectCombo(CmbTimedWait, Get("reg.timed_wait_delay", "NotSet"));
        SelectCombo(CmbNetThrottling, Get("reg.network_throttling", "0xffffffff"));
        SelectCombo(CmbSysResp, Get("reg.system_responsiveness", "0"));
        SelectCombo(CmbFastOpen, Get("tcp.fastopen", "Enabled"));
        SelectCombo(CmbPacing, Get("tcp.pacing", "Off"));
        SelectCombo(CmbMaxUserPort, Get("reg.max_user_port", "NotSet"));
        SelectCombo(CmbAfdFastSend, Get("reg.afd_fast_send", "NotSet"));
        PopulateDriverPropertiesForNic(nic);
        _syncing = false;

        DiffGrid.ItemsSource = _diffEngine.ComputeDiff(_lastReport, _customOverrides, includeUnchanged: true);

        string Get(string k, string fb) => _customOverrides.TryGetValue(k, out string? v) ? v : fb;
    }

    private void PopulateDriverPropertiesForNic(NetworkAdapterInfo? nic)
    {
        _driverPropsForNic = nic?.AdvancedProperties?
            .Where(p => p.ValidDisplayValues is { Count: > 0 })
            .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList() ?? new List<AdapterAdvancedPropertyInfo>();

        DriverPropKeyCombo.ItemsSource = _driverPropsForNic
            .Select(p => $"{p.DisplayName} ({p.RegistryKeyword})")
            .ToList();
        if (_driverPropsForNic.Count > 0)
        {
            DriverPropKeyCombo.SelectedIndex = 0;
            SyncDriverPropValues(nic!, _driverPropsForNic[0]);
        }
        else
        {
            DriverPropValueCombo.ItemsSource = null;
        }
    }

    private void SyncDriverPropValues(NetworkAdapterInfo nic, AdapterAdvancedPropertyInfo prop)
    {
        DriverPropValueCombo.ItemsSource = prop.ValidDisplayValues;
        string key = $"drv.{nic.InterfaceGuid}.{prop.RegistryKeyword}";
        string targetVal = _customOverrides.TryGetValue(key, out string? ov) ? ov : prop.DisplayValue;
        int idx = -1;
        if (prop.ValidDisplayValues is not null)
        {
            for (int i = 0; i < prop.ValidDisplayValues.Count; i++)
            {
                if (string.Equals(prop.ValidDisplayValues[i], targetVal, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
        }
        DriverPropValueCombo.SelectedIndex = idx >= 0 ? idx : 0;
    }

    private void DriverPropKeyCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        NetworkAdapterInfo? nic = GetSelectedAdapter();
        int idx = DriverPropKeyCombo.SelectedIndex;
        if (nic is null || idx < 0 || idx >= _driverPropsForNic.Count) return;
        _syncing = true;
        SyncDriverPropValues(nic, _driverPropsForNic[idx]);
        _syncing = false;
    }

    private void DriverPropValueCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        NetworkAdapterInfo? nic = GetSelectedAdapter();
        int idx = DriverPropKeyCombo.SelectedIndex;
        if (nic is null || idx < 0 || idx >= _driverPropsForNic.Count) return;
        if (DriverPropValueCombo.SelectedItem is not string val) return;

        AdapterAdvancedPropertyInfo prop = _driverPropsForNic[idx];
        _customOverrides[$"drv.{nic.InterfaceGuid}.{prop.RegistryKeyword}"] = val;
        _syncing = true;
        RadCustom.IsChecked = true;
        _syncing = false;
        ApplyProfileToControls(ProfileKind.Custom);
    }

    private static void SelectCombo(ComboBox box, string value)
    {
        for (int i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is ComboBoxItem item && string.Equals(item.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedIndex = i;
                return;
            }
        }
    }

    private ProfileKind GetActiveProfile()
    {
        if (RadDefault.IsChecked == true) return ProfileKind.WindowsDefault;
        if (RadCurrent.IsChecked == true) return ProfileKind.Current;
        if (RadGaming.IsChecked == true) return ProfileKind.GamingLowLatency;
        if (RadCustom.IsChecked == true) return ProfileKind.Custom;
        return ProfileKind.RecommendedOptimal;
    }

    private NetworkAdapterInfo? GetSelectedAdapter()
    {
        if (_lastReport is null) return null;
        List<NetworkAdapterInfo> visible = _lastReport.Adapters
            .Where(a => !HostDiscoveryService.IsGhostSecondaryAdapter(a))
            .ToList();
        if (AdapterCombo.SelectedIndex >= 0 && AdapterCombo.SelectedIndex < visible.Count)
            return visible[AdapterCombo.SelectedIndex];
        return visible.FirstOrDefault(a => a.IsUp) ?? _lastReport.Adapters.FirstOrDefault(a => a.IsUp);
    }

    private void ProfileRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncing || _lastReport is null) return;
        ApplyProfileToControls(GetActiveProfile());
    }

    private void InteractiveSetting_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || sender is not ComboBox box || box.Tag is not string key) return;
        if (box.SelectedItem is ComboBoxItem item && item.Content?.ToString() is { } val)
        {
            _customOverrides[key] = val;
            if (key == "tcp.congestion" && _lastReport is not null)
            {
                _customOverrides["tcp.loopback_large_mtu"] =
                    string.Equals(val, "BBR2", StringComparison.OrdinalIgnoreCase) && _lastReport.OsInfo.RequiresBbr2LoopbackGuard
                        ? "Disabled"
                        : "Enabled";
            }

            _syncing = true;
            RadCustom.IsChecked = true;
            _syncing = false;
            ApplyProfileToControls(ProfileKind.Custom);
        }
    }

    private void SpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SpeedLabelText is null) return;
        int mbps = (int)e.NewValue;
        int mtu = int.TryParse(MtuBox?.Text, out int parsedMtu) && parsedMtu >= 576 ? parsedMtu : 1500;
        BdpResult bdp = BdpCalculator.Calculate(mbps, BandwidthUnit.Mbps, 40, mtu);
        string speedStr = mbps >= 1000 ? $"{mbps / 1000.0:0.#} Gbps" : $"{mbps} Mbps";
        if (_lastReport is not null && !_syncing)
        {
            bool preserveRsc = GetActiveProfile() == ProfileKind.GamingLowLatency ||
                               (_customOverrides.TryGetValue("offload.rsc", out string? rscVal) &&
                                string.Equals(rscVal, "Disabled", StringComparison.OrdinalIgnoreCase));
            IReadOnlyDictionary<string, string> tierOverrides = _profileEngine.BuildSpeedTierOverrides(mbps, preserveRsc);
            foreach (KeyValuePair<string, string> kvp in tierOverrides)
            {
                _customOverrides[kvp.Key] = kvp.Value;
            }
            _syncing = true;
            RadCustom.IsChecked = true;
            _syncing = false;
            ApplyProfileToControls(ProfileKind.Custom);
            SpeedLabelText.Text = $"{speedStr}  •  {tierOverrides.Count} settings tuned  •  RWIN {bdp.SuggestedRwinBytes / 1024.0:N0} KB";
        }
        else
        {
            SpeedLabelText.Text = $"{speedStr}  •  RWIN {bdp.SuggestedRwinBytes / 1024.0:N0} KB";
        }
    }

    private void MtuBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        NetworkAdapterInfo? nic = GetSelectedAdapter();
        if (nic is null) return;
        if (int.TryParse(MtuBox.Text.Trim(), out int mtu) && mtu >= 576 && mtu <= 9000)
        {
            if (mtu != nic.Ipv4Mtu)
            {
                _customOverrides[$"nic.{nic.InterfaceGuid}.mtu"] = mtu.ToString();
                _syncing = true;
                RadCustom.IsChecked = true;
                _syncing = false;
                ApplyProfileToControls(ProfileKind.Custom);
            }
        }
        else
        {
            MtuBox.Text = nic.Ipv4Mtu.ToString();
            StatusText.Text = "Invalid MTU (expected 576–9000).";
        }
    }

    private void AdapterCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        NetworkAdapterInfo? nic = GetSelectedAdapter();
        if (nic is null) return;
        _syncing = true;
        MtuBox.Text = nic.Ipv4Mtu.ToString();
        PppoeCheck.IsChecked = nic.IsPppoe;
        _syncing = false;
        ApplyProfileToControls(GetActiveProfile());
    }

    private void PppoeCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        MtuBox.Text = PppoeCheck.IsChecked == true ? "1492" : "1500";
        NetworkAdapterInfo? nic = GetSelectedAdapter();
        if (nic is not null)
        {
            _customOverrides[$"nic.{nic.InterfaceGuid}.mtu"] = MtuBox.Text;
            _syncing = true;
            RadCustom.IsChecked = true;
            _syncing = false;
            ApplyProfileToControls(ProfileKind.Custom);
        }
    }

    private void RecommendedSettings_Click(object sender, RoutedEventArgs e)
    {
        RadOptimal.IsChecked = true;
        ApplyProfileToControls(ProfileKind.RecommendedOptimal);
        StatusText.Text = "Recommended settings loaded. Review and click Apply to enforce them.";
    }

    private void ResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        RadDefault.IsChecked = true;
        ApplyProfileToControls(ProfileKind.WindowsDefault);
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e) => await RunScanAsync();

    private async void PreviewSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_lastReport is null) return;
        IReadOnlyList<ChangePlanItem> diffs = _diffEngine.ComputeDiff(_lastReport, _customOverrides);
        if (diffs.Count == 0)
        {
            StatusText.Text = "No changes needed: current settings already match your selection.";
            return;
        }

        string profileName = GetActiveProfile().ToString();
        await ShowDiffAndApplyAsync(diffs, profileName);
    }

    private async Task ShowDiffAndApplyAsync(IReadOnlyList<ChangePlanItem> diffs, string profileName)
    {
        var dlg = new DiffPreviewWindow(profileName, diffs) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        if (dlg.SelectedAction == DiffModalAction.ExportScripts)
        {
            ExportScripts(diffs, profileName);
            return;
        }

        if (dlg.SelectedAction == DiffModalAction.ApplyUac)
        {
            await ApplyChangesNativeOrElevatedAsync(diffs, profileName);
        }
    }

    private async Task ApplyChangesNativeOrElevatedAsync(IReadOnlyList<ChangePlanItem> diffs, string profileName)
    {
        if (_lastReport is null) return;

        var manifest = new SnapshotManifest(
            $"snap-{DateTime.UtcNow:yyyyMMdd-HHmmss}",
            DateTimeOffset.UtcNow,
            _lastReport.OsInfo.BuildNumber.ToString(),
            profileName,
            diffs);

        if (ElevationLauncher.IsProcessElevated())
        {
            StatusText.Text = $"Applying {diffs.Count} change(s) directly via native .NET...";
            ApplyReport report = await _applyEngine.ApplyPlanWithVerifiedSnapshotAsync(_snapshotManager, manifest);
            await RunScanAsync();

            if (report.AllSucceeded)
            {
                StatusText.Text = $"Applied {diffs.Count} setting(s) natively via .NET (snapshot saved).";
            }
            else
            {
                string failed = string.Join(" | ", report.Results.Where(r => !r.Succeeded).Take(3).Select(r => $"{r.ParameterId}: {r.Message}"));
                StatusText.Text = $"Partial failure: {failed}";
            }
            return;
        }

        string? cli = ElevationLauncher.ResolveCliPath();
        if (cli is null)
        {
            StatusText.Text = "FluentNet.Cli.exe not found beside FluentNet.Classic.exe — run as Administrator or export .ps1/.reg.";
            return;
        }

        string tempPlan = Path.Combine(Path.GetTempPath(), $"fluentnet-plan-{Guid.NewGuid():N}.json");
        File.WriteAllText(tempPlan, SnapshotManager.SerializeManifest(manifest));
        try
        {
            StatusText.Text = $"Requesting UAC to apply {diffs.Count} change(s) natively...";
            int code = await Task.Run(() => ElevationLauncher.RunElevatedCli(cli, $"apply --plan \"{tempPlan}\" --snapshot-dir \"{_snapshotManager.SnapshotDirectory}\"", hideWindow: true));
            await RunScanAsync();
            StatusText.Text = code == 0
                ? $"Applied {diffs.Count} setting(s) via native .NET worker (pre-change snapshot saved)."
                : $"Elevated worker exited with code {code}.";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            StatusText.Text = "UAC prompt cancelled — no changes were made.";
        }
        finally
        {
            try { if (File.Exists(tempPlan)) File.Delete(tempPlan); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[FluentNet] Temp plan cleanup skipped: {ex.Message}"); }
        }
    }

    private void ExportScripts_Click(object sender, RoutedEventArgs e)
    {
        if (_lastReport is null) return;
        ExportScripts(_diffEngine.ComputeDiff(_lastReport, _customOverrides), GetActiveProfile().ToString());
    }

    private void ExportScripts(IReadOnlyList<ChangePlanItem> diffs, string profileName)
    {
        string outDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "FluentNet-Exports");
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        try
        {
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, $"FluentNet_{profileName}_{stamp}_Apply.ps1"), ScriptExporter.ExportPowerShellApplyScript(diffs, profileName));
            File.WriteAllText(Path.Combine(outDir, $"FluentNet_{profileName}_{stamp}_Apply.reg"), ScriptExporter.ExportRegistryFile(diffs));
            File.WriteAllText(Path.Combine(outDir, $"FluentNet_{profileName}_{stamp}_Revert.ps1"), ScriptExporter.ExportPowerShellRevertScript(diffs, profileName));
            File.WriteAllText(Path.Combine(outDir, $"FluentNet_{profileName}_{stamp}_Revert.reg"), ScriptExporter.ExportRegistryRevertFile(diffs));
            StatusText.Text = $"Exported Apply & Revert .ps1/.reg to {outDir}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Export failed: {ex.Message}";
        }
    }

    private void CalcBdp_Click(object sender, RoutedEventArgs e)
    {
        if (double.TryParse(BdpBwBox.Text, out double bw) && bw > 0 &&
            double.TryParse(BdpMsBox.Text, out double ms) && ms > 0 &&
            int.TryParse(BdpMtuBox.Text, out int mtu) && mtu > 40)
        {
            BdpResult r = BdpCalculator.Calculate(bw, BandwidthUnit.Mbps, ms, mtu);
            BdpResultText.Text = $"BDP: {r.BdpBytes:N0} B | MSS: {r.Mss} B | RWIN: {r.SuggestedRwinBytes:N0} B (Scale {r.RecommendedScaleFactor})";
        }
        else
        {
            BdpResultText.Text = "Enter valid positive numbers for Bandwidth, Latency (ms), and MTU (> 40).";
        }
    }

    private async void RunMtu_Click(object sender, RoutedEventArgs e)
    {
        string host = HostsBox.Text.Split(',')[0].Trim();
        await RunDiagAsync(async ct => (await _icmp.DiscoverLargestMtuAsync(host, cancellationToken: ct)).StatusMessage);
    }

    private async void RunLatency_Click(object sender, RoutedEventArgs e)
    {
        string[] hosts = HostsBox.Text.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
        await RunDiagAsync(async ct =>
        {
            IReadOnlyList<LatencySweepResult> list = await _icmp.MeasureLatencySweepAsync(hosts, cancellationToken: ct);
            return string.Join(Environment.NewLine, list.Select(r => $"{r.Host,-22} Loss:{r.PacketLossPercent}% Min:{r.MinMs}ms Avg:{r.AvgMs}ms Max:{r.MaxMs}ms Jitter:{r.JitterMs}ms"));
        });
    }

    private async void RunTrace_Click(object sender, RoutedEventArgs e)
    {
        string host = HostsBox.Text.Split(',')[0].Trim();
        await RunDiagAsync(async ct =>
        {
            IReadOnlyList<TraceHopResult> hops = await _icmp.TraceRouteAsync(host, cancellationToken: ct);
            return string.Join(Environment.NewLine, hops.Select(h => $"Hop {h.Hop,2}: {h.Address,-16} {h.RoundTripMs,4} ms ({h.Status})"));
        });
    }

    private async Task RunDiagAsync(Func<CancellationToken, Task<string>> action)
    {
        _diagCts?.Cancel();
        _diagCts?.Dispose();
        _diagCts = new CancellationTokenSource();
        StopBtn.IsEnabled = true;
        try
        {
            string res = await action(_diagCts.Token);
            DiagBox.Text = res + Environment.NewLine + Environment.NewLine + DiagBox.Text;
        }
        catch (OperationCanceledException)
        {
            DiagBox.Text = "[Cancelled]" + Environment.NewLine + DiagBox.Text;
        }
        catch (Exception ex)
        {
            DiagBox.Text = $"[Error] {ex.Message}" + Environment.NewLine + DiagBox.Text;
        }
        finally
        {
            StopBtn.IsEnabled = false;
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => _diagCts?.Cancel();
    private void Copy_Click(object sender, RoutedEventArgs e) { if (!string.IsNullOrWhiteSpace(DiagBox.Text)) { Clipboard.SetText(DiagBox.Text); StatusText.Text = "Diagnostic output copied to clipboard."; } }
    private void Clear_Click(object sender, RoutedEventArgs e) => DiagBox.Text = string.Empty;

    private async void BenchmarkDns_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            DnsStatusText.Text = "Benchmarking public DNS resolvers (TCP/53)...";
            IReadOnlyList<DnsBenchmarkResult> results = await _dns.BenchmarkResolversAsync();
            var lines = results.Select(r => r.Reachable
                ? $"  {r.Preset.Name,-12} {r.Preset.PrimaryIpv4,-16} {r.LatencyMs:0.0} ms"
                : $"  {r.Preset.Name,-12} {r.Preset.PrimaryIpv4,-16} unreachable");
            DiagBox.Text = $"[DNS Benchmark]\r\n{string.Join("\r\n", lines)}\r\n\r\n" + DiagBox.Text;

            DnsBenchmarkResult? fastest = results.FirstOrDefault(r => r.Reachable);
            if (fastest is not null)
            {
                DnsStatusText.Text = $"Fastest: {fastest.Preset.Name} ({fastest.LatencyMs:0.0} ms)";
                for (int i = 0; i < DnsOptimizerService.Presets.Count; i++)
                {
                    if (string.Equals(DnsOptimizerService.Presets[i].Name, fastest.Preset.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        DnsPresetCombo.SelectedIndex = i;
                        break;
                    }
                }
            }
            else
            {
                DnsStatusText.Text = "No DNS presets were reachable.";
            }
        }
        catch (Exception ex)
        {
            DnsStatusText.Text = $"DNS benchmark failed: {ex.Message}";
        }
    }

    private async void ApplyDns_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            NetworkAdapterInfo? nic = GetSelectedAdapter();
            if (nic is null)
            {
                StatusText.Text = "Select an adapter in General Settings first.";
                return;
            }

            int idx = DnsPresetCombo.SelectedIndex;
            bool includeIpv6AndDoh = ChkClassicIpv6Doh.IsChecked == true;
            IReadOnlyList<ChangePlanItem> items;
            string label;
            if (idx >= 0 && idx < DnsOptimizerService.Presets.Count)
            {
                DnsPreset preset = DnsOptimizerService.Presets[idx];
                bool includeDoh = includeIpv6AndDoh && (_lastReport?.OsInfo.IsWindows11 ?? true);
                items = DnsOptimizerService.BuildDnsPlanItems(nic, preset, includeIpv6AndDoh, includeDoh);
                label = $"DNS ({preset.Name})";
            }
            else
            {
                var list = new List<ChangePlanItem>
                {
                    new(
                        ParameterId: $"nic.{nic.InterfaceGuid}.dns",
                        DisplayName: $"[{nic.Alias}] IPv4 DNS (DHCP)",
                        OldValue: nic.DnsServers is { Count: > 0 } ? string.Join(",", nic.DnsServers.Where(d => d.IndexOf(':') < 0)) : "DHCP",
                        NewValue: "DHCP",
                        WindowsDefaultValue: "DHCP",
                        ExactPath: $"MSFT_NetClientDnsServerAddress[ifIndex={nic.InterfaceIndex}].ServerAddresses",
                        SourceKind: ParameterSourceKind.Cim,
                        RequiresReboot: false)
                };
                if (includeIpv6AndDoh)
                {
                    list.Add(new ChangePlanItem(
                        ParameterId: $"nic.{nic.InterfaceGuid}.dns6",
                        DisplayName: $"[{nic.Alias}] IPv6 DNS (DHCP)",
                        OldValue: nic.DnsServers is { Count: > 0 } ? string.Join(",", nic.DnsServers.Where(d => d.IndexOf(':') >= 0)) : "DHCP",
                        NewValue: "DHCP",
                        WindowsDefaultValue: "DHCP",
                        ExactPath: $"MSFT_NetClientDnsServerAddress[ifIndex={nic.InterfaceIndex},AddressFamily=23].ServerAddresses",
                        SourceKind: ParameterSourceKind.Cim,
                        RequiresReboot: false));
                }
                items = list;
                label = "DNS (DHCP)";
            }
            await ShowDiffAndApplyAsync(items, label);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"DNS apply failed: {ex.Message}";
        }
    }

    private void RefreshSnaps_Click(object sender, RoutedEventArgs e) => SnapshotsList.ItemsSource = _snapshotManager.ListSnapshotFiles().ToList();

    private async void SnapshotsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        await InspectSelectedSnapshotAsync();
    }

    private async void InspectSnap_Click(object sender, RoutedEventArgs e)
    {
        await InspectSelectedSnapshotAsync();
    }

    private async Task InspectSelectedSnapshotAsync()
    {
        if (SnapshotsList.SelectedItem is not string snapPath)
        {
            SnapshotInspectBox.Text = "Select a snapshot to inspect.";
            return;
        }

        try
        {
            SnapshotManifest? snap = await _snapshotManager.LoadSnapshotAsync(snapPath);
            if (snap is null)
            {
                SnapshotInspectBox.Text = "Unable to parse snapshot manifest.";
                return;
            }

            bool verified = await _snapshotManager.VerifySnapshotAsync(snapPath, snap.Items.Count);
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Snapshot: {snap.SnapshotId}");
            sb.AppendLine($"Created:  {snap.CreatedAtUtc:yyyy-MM-dd HH:mm:ss} UTC");
            sb.AppendLine($"Profile:  {snap.ProfileName}  |  OS Build: {snap.OsBuild}");
            sb.AppendLine($"SHA-256:  {(verified ? "Verified" : "Unverified / No sidecar")}");
            sb.AppendLine($"Items:    {snap.Items.Count}");
            sb.AppendLine(new string('-', 56));
            foreach (ChangePlanItem item in snap.Items)
            {
                sb.AppendLine($"{item.DisplayName}: {item.OldValue} -> {item.NewValue}");
                sb.AppendLine($"  Path: {item.ExactPath}");
            }
            SnapshotInspectBox.Text = sb.ToString();
        }
        catch (Exception ex)
        {
            SnapshotInspectBox.Text = $"Inspect failed: {ex.Message}";
        }
    }

    private void DeleteSnap_Click(object sender, RoutedEventArgs e)
    {
        if (SnapshotsList.SelectedItem is not string snapPath) return;
        if (MessageBox.Show(this, $"Delete snapshot?\n{snapPath}", "Confirm Delete Snapshot", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            _snapshotManager.DeleteSnapshot(snapPath);
            SnapshotsList.ItemsSource = _snapshotManager.ListSnapshotFiles().ToList();
            SnapshotInspectBox.Text = "Snapshot deleted.";
            StatusText.Text = "Snapshot deleted.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Delete snapshot failed: {ex.Message}";
        }
    }

    private async void RollbackSnap_Click(object sender, RoutedEventArgs e)
    {
        if (SnapshotsList.SelectedItem is not string snapPath) return;

        try
        {
            if (ElevationLauncher.IsProcessElevated())
            {
                SnapshotManifest? snap = await _snapshotManager.LoadSnapshotAsync(snapPath);
                if (snap is null || snap.Items.Count == 0) return;
                List<ChangePlanItem> revert = snap.Items.Select(i => i with { OldValue = i.NewValue, NewValue = i.OldValue }).ToList();
                ApplyReport res = await _applyEngine.ApplyPlanAsync(revert);
                StatusText.Text = res.AllSucceeded ? "Rollback complete (native .NET)." : "Rollback finished with errors.";
                await RunScanAsync();
                return;
            }

            string? cli = ElevationLauncher.ResolveCliPath();
            if (cli is null)
            {
                StatusText.Text = "FluentNet.Cli.exe not found beside FluentNet.Classic.exe — run as Administrator to roll back.";
                return;
            }

            int code = await Task.Run(() => ElevationLauncher.RunElevatedCli(cli, $"rollback --snapshot \"{snapPath}\"", hideWindow: true));
            StatusText.Text = code == 0 ? "Rollback complete." : $"Rollback exited with code {code}.";
            await RunScanAsync();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            StatusText.Text = "UAC prompt cancelled — rollback aborted.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Rollback failed: {ex.Message}";
        }
    }

    private void OpenGitHub_Click(object sender, RoutedEventArgs e)
    {
        AppLinks.OpenInBrowser(AppLinks.GitHubRepo);
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StatusText.Text = "Checking GitHub Releases for FluentNet updates...";
            UpdateCheckResult res = await _updater.CheckForUpdatesAsync(_appVersion, UpdateEdition.ClassicWpf);
            StatusText.Text = res.StatusMessage;

            if (res.Status == UpdateCheckStatus.UpdateAvailable)
            {
                MessageBoxResult answer = MessageBox.Show(
                    this,
                    $"{res.StatusMessage}\n\nClick YES to download & verify the latest zip package, or NO to open GitHub Releases.",
                    $"FluentNet v{res.LatestVersion} Available",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Information);

                if (answer == MessageBoxResult.Yes && !string.IsNullOrWhiteSpace(res.AssetDownloadUrl))
                {
                    UpdateDownloadResult dl = await _updater.DownloadReleasePackageAsync(res);
                    StatusText.Text = dl.Message;
                    if (dl.Succeeded && !string.IsNullOrWhiteSpace(dl.LocalFilePath))
                    {
                        AppLinks.OpenFolder(Path.GetDirectoryName(dl.LocalFilePath)!);
                    }
                }
                else if (answer == MessageBoxResult.No)
                {
                    AppLinks.OpenInBrowser(res.ReleasePageUrl);
                }
            }
            else
            {
                MessageBox.Show(
                    this,
                    $"{res.StatusMessage}\n\nDeveloper: {AppLinks.DeveloperName} ({AppLinks.OrganizationName})\nGitHub: {AppLinks.GitHubRepo}",
                    "FluentNet — Version Check & Credits",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Update check failed: {ex.Message}";
        }
    }
}
