param(
    [string]$TargetDir = "D:\Program\FluentNet",
    [ValidateSet("", "patch", "minor", "major")]
    [string]$Bump = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path $PSScriptRoot -Parent
$env:Path = [System.Environment]::GetEnvironmentVariable("Path", "Machine") + ";" + [System.Environment]::GetEnvironmentVariable("Path", "User")

if (-not [string]::IsNullOrWhiteSpace($Bump)) {
    & "$PSScriptRoot\Bump-Version.ps1" -Part $Bump
}

$classicDir = Join-Path $TargetDir "Classic"
$cliStageDir = Join-Path $repoRoot "temp\publish-cli-x64"
New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null
New-Item -ItemType Directory -Path $classicDir -Force | Out-Null

Write-Host "[1/4] Running FluentNet.Tests..." -ForegroundColor Cyan
dotnet test "$repoRoot\src\FluentNet.Tests\FluentNet.Tests.csproj" -c Release
if ($LASTEXITCODE -ne 0) { throw "Tests failed." }

Write-Host "[2/4] Publishing FluentNet.App (WinUI 3 NativeAOT, x64) -> $TargetDir" -ForegroundColor Cyan
dotnet publish "$repoRoot\src\FluentNet.App\FluentNet.App.csproj" -c Release -p:Platform=x64 -o $TargetDir
if ($LASTEXITCODE -ne 0) { throw "FluentNet.App publish failed." }

Write-Host "[3/4] Publishing FluentNet.Cli (NativeAOT, x64) -> $cliStageDir" -ForegroundColor Cyan
dotnet publish "$repoRoot\src\FluentNet.Cli\FluentNet.Cli.csproj" -c Release -p:Platform=x64 -r win-x64 --self-contained true -o $cliStageDir
if ($LASTEXITCODE -ne 0) { throw "FluentNet.Cli publish failed." }

Write-Host "[4/4] Building FluentNet.Classic (.NET 4.8 WPF, x64) -> $classicDir" -ForegroundColor Cyan
dotnet build "$repoRoot\src\FluentNet.Classic\FluentNet.Classic.csproj" -c Release -p:Platform=x64 -o $classicDir
if ($LASTEXITCODE -ne 0) { throw "FluentNet.Classic build failed." }

Copy-Item (Join-Path $cliStageDir "FluentNet.Cli.exe") (Join-Path $TargetDir "FluentNet.Cli.exe") -Force
Copy-Item (Join-Path $cliStageDir "FluentNet.Cli.exe") (Join-Path $classicDir "FluentNet.Cli.exe") -Force

Write-Host "Published isolated FluentNet editions to $TargetDir (App + Cli) and $classicDir (Classic + Cli)" -ForegroundColor Green
Get-ChildItem $TargetDir -Recurse -Filter "*.exe" | Select-Object FullName, Length, LastWriteTime
