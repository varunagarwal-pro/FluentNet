# 🏷️ FluentNet — Unified SemVer Versioning Policy

![Project](https://img.shields.io/badge/Sentinel--Labs-FluentNet-0A66C2?style=flat-square)
![Version](https://img.shields.io/badge/Current%20Version-0.4.1-blue?style=flat-square)

> [!IMPORTANT]
> **Single Source of Truth:** [`version.txt`](../version.txt) → [`src/Directory.Build.props`](../src/Directory.Build.props)  
> **Format:** `MAJOR.MINOR.PATCH` (e.g. `0.1.0` → `0.1.1` → `0.2.0` → `1.0.0`, current: `0.4.1`)

---

## 🔢 1. How Versioning Works

Every project in `src/` (`FluentNet.Core`, `FluentNet.App`, `FluentNet.Classic`, `FluentNet.Cli`) reads [`version.txt`](../version.txt) automatically at build time via [`src/Directory.Build.props`](../src/Directory.Build.props):

- `<Version>` = `MAJOR.MINOR.PATCH`
- `<AssemblyVersion>` = `MAJOR.MINOR.PATCH.0`
- `<FileVersion>` = `MAJOR.MINOR.PATCH.0`

There are **zero** hardcoded version numbers in `.csproj` files—eliminating version drift across editions.

---

## 🚀 2. Mandatory Agent Auto-Bump Rule

AI agents working on `FluentNet` **MUST** bump [`version.txt`](../version.txt) automatically after any code or packaging change (without waiting for the user to ask) before running [`tools/Publish-Local.ps1`](../tools/Publish-Local.ps1):

| Change Type | Bump Part | Example |
|---|---|---|
| Bug fix, UI tweak, refactor, docs/CI update affecting shipped assets | `patch` | `0.1.0` → `0.1.1` |
| New feature, new diagnostic, new parameter/profile support | `minor` | `0.1.1` → `0.2.0` |
| Breaking CLI/snapshot schema or major architectural milestone | `major` | `0.2.0` → `1.0.0` |

### 🧰 Automated Bump Command
```powershell
# Option 1: Bump patch (default), minor, or major in version.txt:
powershell -ExecutionPolicy Bypass -File tools/Bump-Version.ps1 -Part patch

# Option 2: Bump and publish all binaries to D:\Program\FluentNet in one step:
powershell -ExecutionPolicy Bypass -File tools/Publish-Local.ps1 -Bump patch

# Or publish current version.txt without bumping:
powershell -ExecutionPolicy Bypass -File tools/Publish-Local.ps1
```
