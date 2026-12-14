# Builds the Ready KVM installer: publishes a self-contained build, then compiles ReadyKVM.iss with Inno Setup 6.
# Usage (from anywhere):  powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
# Output: installer\Output\ReadyKVM-Setup-<version>.exe and its .sha256 (Ready KVM's Download and install checks it).
param([string]$Configuration = "Release")

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root "src\ReadyKvm.App\ReadyKvm.App.csproj"

# The version comes from the app project, so the installer and the app always agree.
$version = ([xml](Get-Content $project -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "No <Version> found in $project" }

$publish = Join-Path $PSScriptRoot "publish"
if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
Write-Host "Publishing Ready KVM $version..."
# No .pdb files: they would carry this PC's folder names into the release.
dotnet publish $project -c $Configuration -r win-x64 --self-contained -o $publish -nologo -v q -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    $command = Get-Command iscc.exe -ErrorAction SilentlyContinue
    if ($command) { $iscc = $command.Source }
}
if (-not $iscc) { throw "Inno Setup 6 was not found. Install it from https://jrsoftware.org/isinfo.php" }

Write-Host "Compiling installer with $iscc..."
& $iscc "/Q" "/DAppVersion=$version" "/DSourceDir=$publish" (Join-Path $PSScriptRoot "ReadyKVM.iss")
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed (exit code $LASTEXITCODE)" }

$setup = Join-Path $PSScriptRoot "Output\ReadyKVM-Setup-$version.exe"
$hash = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant()
[System.IO.File]::WriteAllText("$setup.sha256", "$hash  $(Split-Path $setup -Leaf)`n", [System.Text.UTF8Encoding]::new($false))
Write-Host "Built $setup"
Write-Host "SHA-256 $hash"
