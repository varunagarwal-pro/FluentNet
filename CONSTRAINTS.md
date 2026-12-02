# 🛡️ FluentNet — Quality & UI Constraints (`CONSTRAINTS.md`)

![Project](https://img.shields.io/badge/Sentinel--Labs-FluentNet-0A66C2?style=flat-square)
![Status](https://img.shields.io/badge/Status-Active-brightgreen?style=flat-square)
![Version](https://img.shields.io/badge/Version-0.5.0-blue?style=flat-square)

> [!IMPORTANT]
> Last reviewed: `2026-12-02` (`v0.5.0`). All constraints below are mandatory floor gates and regression-checked on every change.

## ✅ Floor (Always Enforced)
- Zero compiler errors and zero compiler/AOT/trim warnings in `FluentNet.*` code.
- Zero unimplemented stubs, empty `catch {}` blocks that swallow failures, or suppressed checks.
- Strictly 64-bit (`x64` / `ARM64`); `AnyCPU` / `x86` prohibited.
- `.NET 10` NativeAOT targets (`Core`, `Cli`, `App`) must use `NativeWmiClient` COM vtables; `Microsoft.Management.Infrastructure` is prohibited (`IL3050`/`IL3053` AOT failure).
- Both UI heads (`FluentNet.App` and `FluentNet.Classic`) launch `asInvoker`; only `FluentNet.Cli` handles elevation.
- `evidence_gate.py scan --git-changed` must report `0 ERROR, 0 WARN, 0 suppressed`.

## 🧪 Enforced With Automated Tests & Gates

| Dimension | Rule | Checked By | Runs At |
|---|---|---|---|
| **Build & Tests** | `53/53` passing unit, ViewModel, security, enhancement & UI regression tests (`Core`, `ViewModels`, `UiAndEngine`, `Update`, `SecurityAndIntegrity`, `Enhancements`) | `dotnet test src/FluentNet.Tests/FluentNet.Tests.csproj -c Release` | every task |
| **Dual-Head Parity** | `.NET 4.8` WPF (`FluentNet.Classic`) & `.NET 10` WinUI 3 (`FluentNet.App`) both compile cleanly into isolated `D:\Program\FluentNet` folders | `tools/Publish-Local.ps1` | every change |
| **NativeAOT WMI Safety** | Zero `Microsoft.Management.Infrastructure` references; live WMI/CIM reads & mutations run via `NativeWmiClient` (`FluentNet.Cli inspect` verified) | `UiAndEngineRegressionTests.ApplyEngine_UsesNlMtu_NotNlMtuBytes_And_ZeroPowerShell` & `EnhancementsTests.CimTcpProvider_NativeWmiQuery_ReadsLiveTcpAndAdapterData` | every test run |
| **Scrollbar Safety** | No `ScrollViewer` vertical scrollbar may overlap buttons/badges (`Padding`/`Margin` right `>= 18`, header toolbar fixed outside `ScrollViewer`) | `UiAndEngineRegressionTests.MainWindowXaml_ScrollViewers_ReserveRightSpace_And_KeepHeaderActionsFixed` | every test run |
| **Dialog Width & Apply Label** | Multi-column `ContentDialog` overrides `ContentDialogMaxWidth >= 820` and sets elevated primary action label to `"Apply"` | `UiAndEngineRegressionTests.DiffDialog_UsesDedicatedWideReviewDialog_WithOverriddenMaxWidth` | every test run |
| **Icon Craftsmanship** | App icon (`AppIcon.ico` / `fluentnet-icon.png`) uses the user-approved dark-navy rounded squircle wave silhouette on a transparent RGBA canvas | `UiAndEngineRegressionTests.AppIcon_HasTransparentBackground` | every test run |
| **Clean Adapter Discovery** | Zero NDIS/WFP/Filter Driver/WAN Miniport noise in adapter lists | `UiAndEngineRegressionTests.HostDiscoveryService_FiltersFilterDriversAndDisconnectedVirtualAdapters` | every test run |
| **Security & Integrity** | HKLM subkey allowlist, WQL/PS escaping, SHA-256 verified JSON snapshots, and GitHub HTTPS/`SHA256SUMS.txt` update verification | `SecurityAndIntegrityTests` & `UpdateServiceTests` | every test run |
| **Static Scanner** | Zero stubs, zero placeholders, zero suppressed findings | `python D:\SentinelLabs\tools\evidence_gate.py scan --git-changed` | every task |
