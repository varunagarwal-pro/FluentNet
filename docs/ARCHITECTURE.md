# 🏗️ FluentNet — System Architecture

![Project](https://img.shields.io/badge/Sentinel--Labs-FluentNet-0A66C2?style=flat-square)
![Status](https://img.shields.io/badge/Status-Active-brightgreen?style=flat-square)
![Version](https://img.shields.io/badge/Version-0.5.0-blue?style=flat-square)

> [!IMPORTANT]
> **Document Authority:** Canonical architecture specification for **FluentNet** (`D:\SentinelLabs\FluentNet\`).  
> **Target Platforms:** Windows 10 (Build 19041+) & Windows 11 (`x64` & `arm64`)  
> **Architecture Standard:** 64-bit only, multi-core async concurrency, zero telemetry, zero snake-oil.

---

## 🧭 1. Design Philosophy & Core Invariants

**FluentNet** is a ground-up, clean-room rebuild of SpeedGuide's classic SG TCP Optimizer for modern Windows 10 and Windows 11. It replaces legacy 32-bit x86 MFC/PowerShell-spawning patterns with a **strictly 64-bit, parallel, OS-aware architecture**:

1. **Zero UI-Thread Blocking:** All host scans, CIM/WMI queries, Registry reads, Path MTU binary searches, and multi-target ICMP sweeps execute off the UI thread using `Task.WhenAll`, `Parallel.ForEachAsync`, and `CancellationToken`.
2. **Least-Privilege (`asInvoker`) by Default:** Both UI heads launch unelevated. Reading live state, running diagnostics, calculating BDP, and exporting `.ps1`/`.reg` scripts require **no UAC prompt**.
3. **Mandatory Pre-Change Snapshot & Rollback:** Every mutation writes and verifies a timestamped JSON snapshot before touching a single Registry key, CIM property, or `netsh` setting.
4. **Transparent Diff Gate:** Users always inspect `Current → Proposed` alongside `Windows Default`, the exact underlying path/command, and reboot impact before applying.
5. **No Legacy Snake-Oil:** Deprecated Win9x/XP/IE/Win8 settings (`VxD\MSTCP`, IE `FeatureControl`, `TCP Chimney Offload`, `NetDMA`, static `GlobalMaxTcpWindowSize`, `ICMP.DLL`) are excluded.

---

## 🧩 2. Dual-Head Solution Topology

```mermaid
graph TD
    subgraph "UI Heads (asInvoker / Unelevated)"
        APP["FluentNet.App<br/>WinUI 3 (.NET 10, NativeAOT, x64;arm64)<br/>Unpackaged Windows 11 Fluent UI"]
        CLASSIC["FluentNet.Classic<br/>WPF (.NET 4.8, x64, Zero-NuGet)<br/>Portable Single-EXE Edition"]
    end

    subgraph "Shared 64-Bit Engine"
        CORE["FluentNet.Core (.NET 10)<br/>Shared via linked .cs files to Classic<br/>• HostScanner, CimTcpProvider & 5 MVVM ViewModels<br/>• NativeWmiClient (COM vtables on .NET 8+ / WMI on net48)<br/>• Registry64Provider & ApplyEngine (HKLM Allowlist)<br/>• ProfileEngine, BdpCalculator & DnsOptimizerService<br/>• IcmpDiagnosticsService (Path MTU, Sweep, Traceroute, Bufferbloat)<br/>• SnapshotManager (SHA-256), ScriptExporter & BenchmarkComparisonService"]
    end

    subgraph "Privileged Execution & Verification"
        CLI["FluentNet.Cli (.NET 10 NativeAOT)<br/>Headless CLI & On-Demand UAC (runas) Worker"]
        TESTS["FluentNet.Tests (xUnit, 53 Tests)<br/>Core, ViewModels, UI Regression, Update, Security & Enhancement Tests"]
    end

    APP --> CORE
    CLASSIC -. linked .cs .-> CORE
    CLI --> CORE
    TESTS --> CORE
    APP -- "ShellExecuteEx (runas) on Apply/Rollback" --> CLI
    CLASSIC -- "ShellExecuteEx (runas) on Apply/Rollback" --> CLI
```

| Project | Target Framework | Architecture | Role |
|---|---|---|---|
| **`FluentNet.Core`** | `net10.0-windows10.0.19041.0` | `x64;arm64` | NativeAOT-safe (`System.Text.Json` source-gen, `NativeWmiClient` COM vtables, blittable P/Invoke) engine + 5 UI-agnostic MVVM ViewModels (`ViewModels/`). |
| **`FluentNet.App`** | `net10.0-windows10.0.19041.0` | `x64;arm64` | Flagship WinUI 3 Unpackaged (`WindowsPackageType=None`, `SelfContained=true`, `PublishAot=true`, excluding `WindowsAppSDK.AI`/`ML`) with Light/Dark theme-aware brushes. |
| **`FluentNet.Classic`** | `net48` (`UseWPF=true`) | `x64` | Zero-dependency portable WPF `.exe` with full interactive Advanced/Driver, DNS Benchmark/DoH, and Snapshot Inspect/Delete parity (`System.Management` `#else` WMI path). |
| **`FluentNet.Cli`** | `net10.0-windows10.0.19041.0` | `x64;arm64` | NativeAOT headless CLI (`inspect`, `export`, `apply`, `rollback`) and on-demand UAC-elevated worker bundled beside both UI heads. |
| **`FluentNet.Tests`** | `net10.0-windows10.0.19041.0` | `x64` | `53` automated `xUnit` tests (`CoreEngineTests`, `ViewModelsTests`, `UiAndEngineRegressionTests`, `UpdateServiceTests`, `SecurityAndIntegrityTests`, `EnhancementsTests`). |

---

## ⚙️ 3. Native Windows Stack Integration (Replacing `powershell.exe` Spawns)

Instead of launching `powershell.exe` per setting, `FluentNet.Core` interacts directly with Windows subsystems:

1. **Direct NativeAOT WMI COM Vtables (`ROOT\StandardCimv2` via `NativeWmiClient`):**
   - Replaces `Microsoft.Management.Infrastructure` (whose dynamic delegate thunks fail with `IL3050`/`IL3053` under `PublishAot=true`) on `.NET 8+` with zero-warning direct COM calls (`IWbemLocator`, `IWbemServices`, `IEnumWbemClassObject`, `IWbemClassObject`) while `FluentNet.Classic` (`net48`) keeps `System.Management`.
   - `MSFT_NetTCPSetting` (read `Internet`, `InternetCustom`, `Datacenter`, `DatacenterCustom`, `Compat`)
   - `MSFT_NetOffloadGlobalSetting` (`ReceiveSideScaling`, `ReceiveSegmentCoalescing`)
   - **Per-Adapter Offload & DNS CIM Classes:** `MSFT_NetAdapterLsoSettingData`, `MSFT_NetAdapterChecksumOffloadSettingData`, `MSFT_NetAdapterRssSettingData`, `MSFT_NetAdapterRscSettingData`, `MSFT_NetAdapterUsoSettingData`, `MSFT_NetClientDnsServerAddress` (`AddressFamily=2` IPv4 & `23` IPv6), and `MSFT_DNSClientDohServerAddress`
   - `MSFT_NetAdapterAdvancedPropertySettingData` (driver-exposed `*InterruptModeration`, `*EEE`, `*FlowControl`, `*NumRssQueues`, `*JumboPacket`, etc.)
2. **`netsh` Supplemental, DoH & Repair Layer:**
   - Handles read-only Windows Client CIM properties (`netsh int tcp set supplemental template=<T> congestionprovider=<CUBIC|CTCP|BBR2>`), **Win11 DoH Auto-Upgrade** (`netsh dns add encryption server=<IP> dohtemplate=<HTTPS_URL> autoupgrade=yes udpfallback=no`), and **Stack Repair** (`winsock reset`, `int ip reset`, CIM/`netsh` adapter disable/enable).
   - **Win11 24H2/25H2 BBR2 Safety Guard:** Automatically pairs `BBR2` with `netsh int ipv4/ipv6 set global loopbacklargemtu=disable` to prevent localhost/loopback stalls.
3. **Hardened 64-Bit Registry & Snapshot Gate (`ApplyEngine`, `SnapshotManager`):**
   - **HKLM Subkey Allowlist (`IsAllowedRegistrySubKey`) & Strict Escaping (`TryEncode*`, WQL/PS escaping):** Permits writes only to documented networking subkeys (`Tcpip\Parameters`, `Interfaces\{GUID}`, `Multimedia\SystemProfile`, `Policies\Microsoft\Windows\Psched`, `Tcpip\QoS`, `AFD\Parameters`, `Dnscache\Parameters`).
   - **SHA-256 Verified Rollback (`VerifySnapshotAsync`) & Canonical IDs (`IsSafeSnapshotId`):** Pre-apply plans verify snapshot integrity on disk before mutating OS state; paired `_Apply`/`_Revert` `.ps1` and `.reg` scripts preserve exact revert commands.
4. **Native ICMP (`iphlpapi.dll`) & Bufferbloat Engine (`IcmpDiagnosticsService`):**
   - Uses `IcmpCreateFile` / `IcmpSendEcho` (28-byte 64-bit `IcmpEchoReply32` ABI struct) / `IcmpCloseHandle` with `IP_FLAG_DF` for Path MTU binary search (68–1500+ bytes), multi-target latency/jitter sweeps, traceroute, and **Bufferbloat loaded-latency testing** (`MeasureBufferbloatAsync`).
5. **Benchmarks, Settings & Verified Updates (`BenchmarkComparisonService`, `UpdateService`):**
   - Captures Before/After benchmark snapshots and exports Markdown & JSON delta reports.
   - Persists preferences in `%LocalApplicationData%\FluentNet\settings.json` (`AppSettingsDocument`; startup update check defaults to `false` / opt-in). `UpdateService` validates HTTPS GitHub hosts, SemVer prerelease precedence, and fails closed against `SHA256SUMS.txt`.

---

## 📡 4. 6-Signal Host-Scan & Adaptive Recommendation Pipeline

1. **OS Build & Edition Probe:** Gates Win10 vs Win11 22H2/24H2/25H2 features (`BBR2`, `FastOpen`, `LoopbackLargeMtu`).
2. **CPU Topology Probe:** Physical core count for RSS queue recommendations.
3. **Active NIC & Media Probe:** Distinguishes Wired Ethernet, Wi-Fi, and VPN/Virtual adapters, link speed, IPv4/IPv6, MTU, and driver-supported advanced properties.
4. **Optional Live Path MTU / Baseline RTT Probe:** Detects PPPoE (`1492`) and feeds BDP/RWIN calculations.
5. **State Drift Audit:** Compares live settings against `Windows Default` and `Recommended Optimal`.
6. **Auditable Change Plan:** Emits exact `Current → Proposed` diffs, reboot flags, and exportable `.ps1`/`.reg` scripts.

---

## 🚀 5. End-to-End Execution, Packaging & UI Workflow

- **5-Step Flow:** `Launch (asInvoker)` → `Parallel Host Scan` → `Profile / Per-NIC Offload / DNS & Diagnostics` → `Diff Preview Modal ("Apply" / "Apply Changes (UAC)", paired _Apply/_Revert export)` → `Verified JSON Snapshot + Elevated Cli Apply / 1-Click Rollback`.
- **UI Surfaces:** `Overview`, `General Settings` (including per-adapter offload CIM controls), `Advanced Settings` (grouped expanders, Gaming low-latency RSC toggle, dynamic NIC driver properties), `Diagnostics & DNS` (IPv4 + IPv6 DNS, Win11 DoH, Bufferbloat test, Before/After benchmark compare/export, Stack Repair toolkit), `Snapshots & Restore`, `Settings` (Theme & Opt-in Updates), and `ReviewChangesDialog` (`>= 820px` width).
- **Local & CI Packaging (`v0.5.0`):** `tools/Publish-Local.ps1` deploys isolated `App + Cli` (`D:\Program\FluentNet\`) and `Classic + Cli` (`D:\Program\FluentNet\Classic\`); `.github/workflows/release.yml` bundles `FluentNet.Cli.exe` into every zip release with standard `SHA256SUMS.txt`.
