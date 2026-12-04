# Builds the Linux download: a self-contained "readykvm" program (no .NET needed on the Linux PC) packed with
# its installer into ReadyKVM-<version>-linux-x64.tar.gz.
# Usage (from anywhere):  powershell -ExecutionPolicy Bypass -File linux\build-package.ps1
# Output: linux\Output\ReadyKVM-<version>-linux-x64.tar.gz
param([string]$Configuration = "Release")

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root "src\ReadyKvm.Linux\ReadyKvm.Linux.csproj"

$version = ([xml](Get-Content $project -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "No <Version> found in $project" }

$name = "ReadyKVM-$version-linux-x64"
$publish = Join-Path $PSScriptRoot "publish"
$stage = Join-Path $publish $name
$output = Join-Path $PSScriptRoot "Output"
if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
New-Item -ItemType Directory -Force $stage, $output | Out-Null

Write-Host "Publishing Ready KVM $version for Linux..."
dotnet publish $project -c $Configuration -r linux-x64 --self-contained -nologo -v q `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=None `
    -o (Join-Path $publish "bin")
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# The program, and the native libraries its window draws with (kept beside it rather than unpacked at each start).
Copy-Item (Join-Path $publish "bin\readykvm") $stage
Get-ChildItem (Join-Path $publish "bin") -Filter *.so | Copy-Item -Destination $stage
foreach ($file in "install.sh", "readykvm.service", "readykvm.desktop", "README.txt") {
    Copy-Item (Join-Path $PSScriptRoot $file) $stage
}
foreach ($icon in "readykvm.png", "readykvm.svg") {
    Copy-Item (Join-Path $root "src\ReadyKvm.App\Assets\$icon") $stage
}
# The app menu icon at each size menus and panels ask for (made by tools\make-icon.ps1).
# (Beside the rest: the package has no folders.)
Copy-Item (Join-Path $PSScriptRoot "icons/readykvm-*.png") $stage

$tarball = Join-Path $output "$name.tar.gz"
dotnet run (Join-Path $PSScriptRoot "make-tarball.cs") -- $stage $tarball
if ($LASTEXITCODE -ne 0) { throw "Packing failed" }
Write-Host "Built $tarball"
