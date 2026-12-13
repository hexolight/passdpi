# Builds the single-file release for one system:
#   win-x64                  -> artifacts\PassDPI-<version>-win-x64.exe
#   linux-x64 / linux-arm64  -> artifacts\PassDPI-<version>-linux-x64 (and -linux-arm64)
# plus a .sha256 file next to each. The trimmed service is published first and embedded into the app; the
# installer extracts it.
# Usage: pwsh -File build/publish.ps1 [-Version 0.3.0] [-Runtime linux-x64]
param([string]$Version = "", [string]$Runtime = "win-x64")
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

if ($Runtime -notin @("win-x64", "linux-x64", "linux-arm64")) { throw "unsupported runtime $Runtime" }
$isWin = $Runtime.StartsWith("win")
$ext = if ($isWin) { ".exe" } else { "" }

$props = @("-r", $Runtime)
if ($Version) { $props += "-p:Version=$Version" } else {
    $Version = ([xml](Get-Content "$root\Directory.Build.props")).Project.PropertyGroup.Version
}

$art = Join-Path $root "artifacts"
$svcOut = Join-Path $art "obj\$Runtime\service"
$appOut = Join-Path $art "obj\$Runtime\app"
foreach ($d in $svcOut, $appOut) { if (Test-Path $d) { Remove-Item $d -Recurse -Force } }

dotnet publish src/PassDpi.Service -c Release -o $svcOut -nologo @props
if ($LASTEXITCODE) { throw "service publish failed" }
$svcExe = Join-Path $svcOut "PassDpi.Service$ext"

dotnet publish src/PassDpi.App -c Release -o $appOut -nologo "-p:EmbedServicePath=$svcExe" @props
if ($LASTEXITCODE) { throw "app publish failed" }

$out = Join-Path $art "PassDPI-$Version-$Runtime$ext"
Copy-Item (Join-Path $appOut "PassDPI$ext") $out -Force
$hash = (Get-FileHash $out -Algorithm SHA256).Hash
"$hash  $(Split-Path $out -Leaf)" | Set-Content "$out.sha256" -Encoding ascii

"Created $out ($([math]::Round((Get-Item $out).Length / 1MB, 2)) MB, service $([math]::Round((Get-Item $svcExe).Length / 1MB, 2)) MB embedded)"
"SHA256 $hash"
