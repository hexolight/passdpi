# Builds the single-file release for one system:
#   win-x64                  -> artifacts\PassDPI-<version>-win-x64.exe
#   linux-x64 / linux-arm64  -> artifacts\PassDPI-<version>-linux-x64 (and -linux-arm64)
#   osx-arm64 / osx-x64      -> artifacts\PassDPI-<version>-macos-arm64.zip (and -macos-x64.zip): PassDPI.app
# plus a .sha256 file next to each. The trimmed service is published first and embedded into the app; the
# installer extracts it.
#
# Signing is optional and only happens when its settings are in the environment (CI reads them from secrets):
#   Windows  PASSDPI_SIGN_PFX (path to a .pfx code-signing certificate), PASSDPI_SIGN_PASSWORD
#            -> the service and the app are Authenticode-signed and timestamped (signtool).
#   macOS    PASSDPI_MAC_IDENTITY ("Developer ID Application: Name (TEAMID)", in the keychain)
#            -> hardened-runtime signature; with PASSDPI_APPLE_ID, PASSDPI_APPLE_TEAM_ID and
#               PASSDPI_APPLE_APP_PASSWORD also notarized by Apple and stapled.
# Without them the Windows build is unsigned and the macOS bundle is ad-hoc signed (codesign -s -) when built
# on a Mac: Apple silicon refuses to run unsigned code, and an ad-hoc signature is not a Developer ID, so
# Gatekeeper still asks once.
# Usage: pwsh -File build/publish.ps1 [-Version 0.3.0] [-Runtime linux-x64]
param([string]$Version = "", [string]$Runtime = "win-x64")
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

function Sign-Windows([string]$file) {
    if (-not $env:PASSDPI_SIGN_PFX) { return }
    $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $signtool) { throw "signtool.exe not found (install the Windows SDK)" }
    & $signtool.FullName sign /f $env:PASSDPI_SIGN_PFX /p $env:PASSDPI_SIGN_PASSWORD /fd SHA256 `
        /tr http://timestamp.digicert.com /td SHA256 /d "PassDPI" /du "https://github.com/hexolight/passdpi" $file
    if ($LASTEXITCODE) { throw "signtool failed for $file" }
    & $signtool.FullName verify /pa $file
    if ($LASTEXITCODE) { throw "signature check failed for $file" }
}

function Sign-Mac([string]$path, [string]$entitlements) {
    if (-not $env:PASSDPI_MAC_IDENTITY) { return }
    codesign --force --options runtime --timestamp --entitlements $entitlements --sign $env:PASSDPI_MAC_IDENTITY $path
    if ($LASTEXITCODE) { throw "codesign failed for $path" }
}

if ($Runtime -notin @("win-x64", "linux-x64", "linux-arm64", "osx-arm64", "osx-x64")) { throw "unsupported runtime $Runtime" }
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
# Signed before it is embedded: the installer writes these exact bytes to the install folder.
if ($isWin) { Sign-Windows $svcExe }
if ($Runtime.StartsWith("osx") -and $IsMacOS) { Sign-Mac $svcExe (Join-Path $root "build/macos/service.entitlements") }

dotnet publish src/PassDpi.App -c Release -o $appOut -nologo "-p:EmbedServicePath=$svcExe" @props
if ($LASTEXITCODE) { throw "app publish failed" }

if ($Runtime.StartsWith("osx")) {
    $arch = $Runtime.Substring(4)
    $bundle = Join-Path $art "obj\$Runtime\PassDPI.app"
    if (Test-Path $bundle) { Remove-Item $bundle -Recurse -Force }
    $macos = New-Item -ItemType Directory -Force (Join-Path $bundle "Contents/MacOS")
    $res = New-Item -ItemType Directory -Force (Join-Path $bundle "Contents/Resources")
    Copy-Item (Join-Path $appOut "PassDPI") (Join-Path $macos "PassDPI")

    # .icns with the icon's 256 px PNG as its one image ('ic08').
    $ico = [IO.File]::ReadAllBytes((Join-Path $root "src/PassDpi.App/Assets/passdpi.ico"))
    $png = $null; $best = 0
    for ($i = 0; $i -lt [BitConverter]::ToUInt16($ico, 4); $i++) {
        $e = 6 + 16 * $i
        $size = if ($ico[$e] -eq 0) { 256 } else { $ico[$e] }
        $len = [BitConverter]::ToInt32($ico, $e + 8); $off = [BitConverter]::ToInt32($ico, $e + 12)
        if ($size -gt $best -and $ico[$off] -eq 0x89 -and $ico[$off + 1] -eq 0x50) { $best = $size; $png = $ico[$off..($off + $len - 1)] }
    }
    if ($png) {
        function BE([int]$n) { $b = [BitConverter]::GetBytes($n); [Array]::Reverse($b); $b }
        $icns = [Text.Encoding]::ASCII.GetBytes("icns") + (BE (16 + $png.Length)) +
                [Text.Encoding]::ASCII.GetBytes("ic08") + (BE (8 + $png.Length)) + $png
        [IO.File]::WriteAllBytes((Join-Path $res "passdpi.icns"), [byte[]]$icns)
    }

    $plist = @"
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleIdentifier</key><string>com.hexolight.passdpi.app</string>
    <key>CFBundleName</key><string>PassDPI</string>
    <key>CFBundleDisplayName</key><string>PassDPI</string>
    <key>CFBundleExecutable</key><string>PassDPI</string>
    <key>CFBundleIconFile</key><string>passdpi</string>
    <key>CFBundlePackageType</key><string>APPL</string>
    <key>CFBundleShortVersionString</key><string>$Version</string>
    <key>CFBundleVersion</key><string>$Version</string>
    <key>LSMinimumSystemVersion</key><string>12.0</string>
    <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
"@
    # UTF-8 without BOM and LF line ends, on Windows PowerShell 5.1 too.
    [IO.File]::WriteAllText((Join-Path $bundle "Contents/Info.plist"), $plist.Replace("`r`n", "`n") + "`n")

    $out = Join-Path $art "PassDPI-$Version-macos-$arch.zip"
    if (Test-Path $out) { Remove-Item $out -Force }
    if ($IsMacOS) {
        chmod 755 (Join-Path $macos "PassDPI")
        if ($env:PASSDPI_MAC_IDENTITY) {
            Sign-Mac $bundle (Join-Path $root "build/macos/app.entitlements")
        } else {
            codesign --force --deep --sign - $bundle
            if ($LASTEXITCODE) { throw "codesign failed" }
        }
        ditto -c -k --keepParent $bundle $out   # keeps the executable bit and the signature
        if ($LASTEXITCODE) { throw "ditto failed" }

        if ($env:PASSDPI_MAC_IDENTITY -and $env:PASSDPI_APPLE_ID) {
            # Apple checks the signed app for malware and records the result; stapling attaches that ticket
            # so Gatekeeper accepts the app without asking, even offline.
            xcrun notarytool submit $out --apple-id $env:PASSDPI_APPLE_ID --team-id $env:PASSDPI_APPLE_TEAM_ID `
                --password $env:PASSDPI_APPLE_APP_PASSWORD --wait
            if ($LASTEXITCODE) { throw "notarization failed" }
            xcrun stapler staple $bundle
            if ($LASTEXITCODE) { throw "stapling failed" }
            Remove-Item $out -Force
            ditto -c -k --keepParent $bundle $out
            if ($LASTEXITCODE) { throw "ditto failed" }
        }
    } else {
        Write-Warning "Not on macOS: the bundle is unsigned and zipped without Unix permissions (for inspection only)."
        Compress-Archive -Path $bundle -DestinationPath $out
    }
} else {
    $out = Join-Path $art "PassDPI-$Version-$Runtime$ext"
    Copy-Item (Join-Path $appOut "PassDPI$ext") $out -Force
    if ($isWin) { Sign-Windows $out }
}
$hash = (Get-FileHash $out -Algorithm SHA256).Hash
"$hash  $(Split-Path $out -Leaf)" | Set-Content "$out.sha256" -Encoding ascii

"Created $out ($([math]::Round((Get-Item $out).Length / 1MB, 2)) MB, service $([math]::Round((Get-Item $svcExe).Length / 1MB, 2)) MB embedded)"
"SHA256 $hash"
