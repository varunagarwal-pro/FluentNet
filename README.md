<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/fluentnet-banner.png" />
    <source media="(prefers-color-scheme: light)" srcset="assets/fluentnet-banner-light.png" />
    <img src="assets/fluentnet-banner.png" alt="FluentNet — Modern 64-Bit Windows TCP/IP & Network Optimization Suite" width="100%" />
  </picture>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Version-0.5.0-2ea44f?style=for-the-badge" alt="Version 0.5.0" />
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-10%20%7C%204.8-512BD4?style=for-the-badge&logo=dotnet" alt=".NET 10 | 4.8" /></a>
  <a href="https://learn.microsoft.com/windows/apps/winui/winui3/"><img src="https://img.shields.io/badge/UI-WinUI%203%20%7C%20WPF-0078D4?style=for-the-badge&logo=windows" alt="WinUI 3 | WPF" /></a>
  <img src="https://img.shields.io/badge/Arch-x64%20%7C%20arm64-2ea44f?style=for-the-badge" alt="x64 | arm64" />
  <img src="https://img.shields.io/badge/Telemetry-Zero%20%7C%20No%20Bloat-red?style=for-the-badge" alt="Zero Telemetry" />
  <a href="docs/ARCHITECTURE.md"><img src="https://img.shields.io/badge/Docs-Architecture-0969da?style=for-the-badge" alt="Architecture Docs" /></a>
</p>

# ⚡ FluentNet

**FluentNet** is a modern, open-source, strictly **64-bit** (`x64` / `arm64`) Windows 10 & Windows 11 TCP/IP, DNS, and network adapter optimization suite—engineered from scratch as a clean-room successor to SpeedGuide's classic **SG TCP Optimizer**.

---

## 🎯 Why FluentNet Over Legacy TCP Optimizer?

| Capability | Classic SG TCP Optimizer | FluentNet (`v0.5.0`) |
|---|---|---|
| **Architecture & Runtime** | 32-bit x86, legacy Win32/ICMP.dll | Strictly **64-bit** (`x64` / `arm64`), `.NET 10` NativeAOT + `.NET 4.8` portable edition |
| **OS & Stack Awareness** | WinXP/7 era static RWIN, `TCP Chimney`, `NetDMA`, Win9x `VxD\MSTCP`, IE `FeatureControl` | Modern Windows 10/11 stack: `CUBIC`, `CTCP`, `BBR2` (with Win11 24H2+ `loopbacklargemtu` guard), `TCP Fast Open`, `RSS`/`RSC`/`LSOv2`/`USO`, `AFD`, IPv6/DoH, per-NIC driver & offload properties |
| **Execution Engine** | Slow per-setting `powershell.exe` / `netsh` spawns | Parallel **NativeAOT COM vtable WMI (`NativeWmiClient` over `ROOT\StandardCimv2`)** on `.NET 10` (`System.Management` on `.NET 4.8`) & **64-bit Registry** writes with zero PowerShell spawns |
| **Privilege Model** | Requires full admin elevation at launch | Runs **`asInvoker` (unelevated)** for scanning, diagnostics, DNS/bufferbloat benchmarking, and script export; elevates **on-demand** only for Apply/Rollback |
| **Change Safety** | Blind registry/netsh writes | Transparent **Diff Preview** (`Current → Proposed`, `Windows Default`, exact CIM/Registry path, reboot flag), **SHA-256 verified JSON snapshots**, **HKLM allowlist enforcement**, and **1-click rollback** |
| **Live Telemetry & Diagnostics** | Static adapter text | **Live RX/TX throughput sparkline**, concurrent **DNS & IPv6/DoH setup**, **Bufferbloat loaded-latency grading**, **Before/After benchmark export**, and **Winsock/TCP stack repair** |
| **Privacy & Updates** | Closed-source binary | 100% open source, zero telemetry, zero ads (**strictly opt-in** startup GitHub release check verified via `SHA256SUMS.txt`) |

---

## ✨ Key Features

### 🖥️ Live Host Overview & Telemetry
- **Parallel Host-Scan Engine:** Probes OS build, CPU topology, active NICs, WMI/CIM TCP templates (`MSFT_NetTCPSetting`), global & per-adapter offloads, driver properties, and 64-bit Registry concurrently off the UI thread.
- **Real-Time NIC Sparkline:** Samples live RX/TX throughput every 2 seconds on the active adapter with a rolling 30-point sparkline and link speed/MTU status.
- **Smart Adapter Filtering & Theme Support:** Surfaces active physical Ethernet and Wi-Fi adapters cleanly on Overview with toggleable virtual/tunnel visibility, full Light/Dark theme-aware brush resolution (`settings.json`), and global `Ctrl+F` search across all parameters and adapters.

### ⚙️ Speed-Aware, Offload & Per-NIC Tuning
- **Adaptive Profiles:** Switch between `Windows Default`, `Current`, `Recommended Optimal` (host-scanned), `Gaming / Low-Latency` (with optional `preserveLowLatencyRsc`), and `Custom`—or click **Recommended Settings** on Overview for a 1-click preset load.
- **Live Connection Speed Slider:** Drag from `10 Mbps` to `2500 Mbps` to auto-tune modern Windows TCP/IP parameters (`InitialRTO`, `MaxSynRetransmissions`, `Pacing`, `AFD FastSendDatagramThreshold`, `TcpTimedWaitDelay`, `NetworkThrottlingIndex`, `SystemResponsiveness`) for your bandwidth tier.
- **MTU, TCP & Per-Adapter Offload CIM Controls:** Native `MSFT_NetIPInterface.NlMtu` (IPv4 & IPv6 `AddressFamily=23`) updates, `TCP Auto-Tuning`, `Scaling Heuristics`, `Congestion Control` (`CUBIC` / `CTCP` / `BBR2`), `ECN`, `Timestamps`, `TCP Fast Open`, `HyStart`, `PRR`, `ICW`, global `RSS`/`RSC`, plus **Per-Adapter Offload CIM Controls** (`LSOv2 IPv4/IPv6`, `Checksum Offload IPv4`, `USO IPv4/IPv6`, `RSS`, `RSC IPv4/IPv6`).
- **Per-NIC Driver & Nagle Tuning:** Dynamically surfaces driver-exposed `NetAdapterAdvancedProperty` keys (`*InterruptModeration`, `*EEE`, `*FlowControl`, `*NumRssQueues`, `*JumboPacket`) alongside per-interface Nagle controls (`TcpAckFrequency`, `TCPNoDelay`, `TcpDelAckTicks`).
- **Save & Load Custom Profiles:** Export and reload reusable `.json` profiles locally under `%LocalApplicationData%\FluentNet\Profiles`.

### 🌐 DNS, IPv6/DoH, Repair & Diagnostics
- **Concurrent DNS Benchmark, IPv6 & Win11 DoH Switcher:** Benchmarks curated public resolvers (Cloudflare, Google, Quad9, AdGuard, OpenDNS) concurrently over TCP/53 and applies IPv4 DNS, optional **IPv6 DNS (`AddressFamily=23`)**, and **Windows 11 DNS-over-HTTPS (`netsh dns add encryption`)** via CIM/`netsh`.
- **Bufferbloat Loaded-Latency & Benchmark Comparison:** Runs idle vs. loaded RTT measurements with throughput and `A+`–`F` bufferbloat grading, plus **Before/After Benchmark Baseline** capture and **Markdown / JSON report export** (`BenchmarkComparisonService`).
- **TCP/IP Stack Repair & Quick Reset:** Native Win32 `dnsapi.dll` **DNS cache flush**, `iphlpapi.dll` **ARP table flush**, **DHCP lease renewal**, **Winsock reset (`netsh winsock reset`)**, **TCP/IP reset (`netsh int ip reset`)**, and **CIM/`netsh` Adapter Restart**.
- **Async ICMP Diagnostics:** Non-blocking binary-search **Path MTU Discovery** (`DF` bit), concurrent **multi-target latency/jitter/loss sweeps** with `A+`–`F` connection grading, **traceroute**, and a **BDP / RWIN calculator**.

### 🛡️ Snapshots, Rollback & Security Guardrails
- **Diff Review Dialog:** Every change is staged in a wide diff modal (`Current → Proposed`, `Windows Default`, exact CIM/Registry path, reboot badge) with clear **`Apply`** (when elevated) or **`Apply Changes (UAC)`** (when unelevated) action labels.
- **Verified Snapshot Manager:** Automatically saves and SHA-256 verifies timestamped JSON backups before every apply; enforces canonical snapshot IDs, strict HKLM subkey allowlists, parameter input validation, and 1-click rollback.
- **Paired Script Export & Verified Updates:** Export paired auditable `_Apply` / `_Revert` `.ps1` and `.reg` files to your Desktop; startup update checks remain **opt-in (disabled by default)** in `%LocalApplicationData%\FluentNet\settings.json` and fail closed unless HTTPS GitHub assets match `SHA256SUMS.txt`.

---

## 🏗️ Architecture

FluentNet uses a **dual-head 64-bit architecture** sharing a single NativeAOT-ready core engine:

| Component | Target | Purpose |
|---|---|---|
| **`FluentNet.Core`** | `.NET 10` (`x64;arm64`) | Parallel Host Scanner, NativeAOT COM vtable WMI (`NativeWmiClient`), 64-bit Registry provider, 5 MVVM ViewModels (`Overview`, `Tuning`, `Dns`, `Diagnostics`, `Snapshots`), DNS/IPv6/DoH optimizer, BDP/Bufferbloat & Benchmark comparator, Diff engine, verified JSON snapshots, paired `.ps1`/`.reg` exporter, and `iphlpapi.dll` ICMP probes. |
| **`FluentNet.App`** | `.NET 10` **WinUI 3** (Unpackaged, NativeAOT) | Flagship Windows 11 Fluent UI (Mica, `NavigationView`, Light/Dark theme-aware brushes, toast notifications, live sparkline, `ReviewChangesDialog`). |
| **`FluentNet.Classic`** | **`.NET 4.8` WPF** (`x64`, Zero-NuGet) | Lightweight, zero-dependency portable `.exe` with full interactive Advanced controls (Nagle/RTO/QoS/Driver properties), DNS benchmark/IPv6+DoH switcher, and Snapshot inspect/delete (`System.Management` WMI backend). |
| **`FluentNet.Cli`** | `.NET 10` (`x64;arm64`, NativeAOT) | Headless CLI (`inspect`, `export`, `apply`, `rollback`) & on-demand UAC-elevated worker bundled beside both UI heads. |
| **`FluentNet.Tests`** | `.NET 10` (`xUnit`) | `53` automated tests covering core math/profiles, MVVM ViewModels, UI layout & regressions, `UpdateService` SemVer/checksums, security boundaries, and `v0.4.x`–`v0.5.0` enhancements. |

> [!NOTE]
> `Publish-Local.ps1` deploys isolated editions to `D:\Program\FluentNet\` (`FluentNet.exe` + `FluentNet.Cli.exe`) and `D:\Program\FluentNet\Classic\` (`FluentNet.Classic.exe` + `FluentNet.Cli.exe`). GitHub Releases (`v*` tags) bundle `FluentNet.Cli.exe` inside every zip archive alongside standard `SHA256SUMS.txt`.

📖 **Read the full technical specification in [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) and version policy in [`docs/VERSIONING.md`](docs/VERSIONING.md).**

---

## 🛠️ Building from Source

```powershell
# Run all 53 unit, ViewModel, security & regression tests
dotnet test src/FluentNet.Tests/FluentNet.Tests.csproj -c Release

# Build Classic Portable Edition (.NET 4.8 WPF, x64)
dotnet build src/FluentNet.Classic/FluentNet.Classic.csproj -c Release -p:Platform=x64

# Publish WinUI 3 Flagship (Unpackaged NativeAOT, x64)
dotnet publish src/FluentNet.App/FluentNet.App.csproj -c Release -p:Platform=x64

# Bump version (optional -Bump patch|minor|major) and publish all binaries to D:\Program\FluentNet
powershell -NoProfile -ExecutionPolicy Bypass -File tools/Publish-Local.ps1
```

---

## 🤝 Contributing & Governance

- Pull requests auto-trigger **CodeRabbit** AI reviews (`.coderabbit.yaml`) and **GitHub Actions CI** (`ci.yml`, `codeql.yml`).
- Use the provided [Bug Report](.github/ISSUE_TEMPLATE/bug_report.yml), [Feature Request](.github/ISSUE_TEMPLATE/feature_request.yml), and [Pull Request](.github/PULL_REQUEST_TEMPLATE.md) templates.

## Developers & Co-Developers

- **Developer:** Varun Agarwal ([@varunagarwal-pro](https://github.com/varunagarwal-pro))
- **Co-Developers:** Gemini, Claude, GitHub Copilot
