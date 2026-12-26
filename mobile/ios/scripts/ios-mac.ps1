<#
.SYNOPSIS
  Ships mobile/ios (+ shared fixtures and strings) to the Mac mini and runs scripts/mac-build.sh there.
.EXAMPLE
  powershell -File mobile/ios/scripts/ios-mac.ps1 -Action test
  powershell -File mobile/ios/scripts/ios-mac.ps1 -Action test -SimOS 27.0 -XcodebuildArgs '-only-testing:DysonKitTests'
  powershell -File mobile/ios/scripts/ios-mac.ps1 -Action shot -ShotName ios-hosts -ShotArgs '-DysonFakeMode' -ShotOut E:\AIDev\DysonHarness\.dyson\screenshots
  powershell -File mobile/ios/scripts/ios-mac.ps1 -Action install -PasswordFile <path from WriteSecureDataToFile mac_ssh_password>
  powershell -File mobile/ios/scripts/ios-mac.ps1 -Action test -MacDir dyson-ios-479 -SimName 'iPhone 16 Plus'
.NOTES
  The password file is piped to ssh stdin; it never appears on a command line or in output.
  One agent per -MacDir (a folder under the Mac home; it holds the tree, DerivedData and shots) and per simulator.
  Agents running in parallel pass their own -MacDir and -SimName. Only one agent at a time may use the device.
#>
param(
    [Parameter(Mandatory)][ValidateSet('doctor', 'setup', 'test', 'shot', 'device', 'install')][string]$Action,
    [string]$PasswordFile,
    [string]$SimOS = '18.4',
    [string]$SimName = '',
    [string]$XcodebuildArgs = '',
    [string]$ShotName = 'shot',
    [string]$ShotArgs = '-DysonFakeMode',
    [string]$ShotOut = '',
    [string]$MacHost = 'dyson-mac',
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]*$')][string]$MacDir = 'dyson-ios'
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../../..").Path
$tgz = Join-Path $env:TEMP "$MacDir.tgz" # one archive per -MacDir, so parallel agents do not overwrite each other's

& {
    Push-Location $root
    try {
        & tar.exe -czf $tgz --exclude 'DysonRemote.xcodeproj' --exclude 'build' mobile/ios mobile/contract-fixtures mobile/strings mobile/LAYOUT.md
        if ($LASTEXITCODE) { throw "tar failed ($LASTEXITCODE)" }
    } finally { Pop-Location }
    & ssh $MacHost "mkdir -p ~/$MacDir"
    & scp -q $tgz "${MacHost}:$MacDir/src.tgz"
    if ($LASTEXITCODE) { throw "scp failed ($LASTEXITCODE)" }
    & ssh $MacHost "rm -rf ~/$MacDir/src && mkdir -p ~/$MacDir/src && tar -xzf ~/$MacDir/src.tgz -C ~/$MacDir/src 2>/dev/null && find ~/$MacDir/src -name '*.sh' -exec perl -pi -e 's/\r`$//' {} +"
    if ($LASTEXITCODE) { throw "remote extract failed ($LASTEXITCODE)" }
}

function Quote([string]$s) { "'" + ($s -replace "'", "'\''") + "'" }
$envs = "SIM_OS=$(Quote $SimOS) SIM_NAME=$(Quote $SimName) SHOT_NAME=$(Quote $ShotName) SHOT_ARGS=$(Quote $ShotArgs)"
$remote = "$envs bash ~/$MacDir/src/mobile/ios/scripts/mac-build.sh $Action $XcodebuildArgs"

if ($Action -in 'setup', 'device', 'install') {
    if (-not $PasswordFile -or -not (Test-Path $PasswordFile)) {
        Write-Warning "No -PasswordFile: the keychain is not unlocked; signing may fail over SSH."
        '' | & ssh $MacHost $remote
    } else {
        Get-Content -Raw $PasswordFile | & ssh $MacHost $remote
    }
} else {
    & ssh $MacHost $remote
}
$code = $LASTEXITCODE

if ($Action -eq 'shot' -and $code -eq 0 -and $ShotOut) {
    New-Item -ItemType Directory -Force $ShotOut | Out-Null
    & scp -q "${MacHost}:$MacDir/shots/$ShotName.png" (Join-Path $ShotOut "$ShotName.png")
}
exit $code
