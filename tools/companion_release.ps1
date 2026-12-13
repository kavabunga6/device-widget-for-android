#requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'Verify')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Sign')][string]$SigningDirectory,
    [Parameter(Mandatory, ParameterSetName = 'Import')][string]$SignedApk,
    [string]$OutputDirectory,
    [string]$BuildTools
)

# Verification needs only the public APK, the release certificate fingerprint and the Android SDK.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$android = Join-Path $root 'companion-android'
$vendor = Join-Path $root 'vendor'
$apk = Join-Path $vendor 'DeviceWidget-Companion.apk'
$manifest = Join-Path $vendor 'DeviceWidget-Companion.properties'
$expectedSigner = '734219273AF4E772AE82C0F521C42AB34D6EF3BF128960DF55556DB5ECE25D65'
$version = Get-Content -Raw -LiteralPath (Join-Path $android 'version.properties') | ConvertFrom-StringData
if ($version.VERSION_CODE -notmatch '^[1-9][0-9]*$' -or $version.VERSION_NAME -notmatch '^\d+\.\d+\.\d+$') {
    throw 'Invalid Android version.properties.'
}

if (!$BuildTools) {
    $sdk = $env:ANDROID_HOME ? $env:ANDROID_HOME : $env:ANDROID_SDK_ROOT
    if (!$sdk) { throw 'Set ANDROID_HOME or pass -BuildTools with the Android build-tools directory.' }
    $BuildTools = Get-ChildItem -LiteralPath (Join-Path $sdk 'build-tools') -Directory |
        Where-Object { $_.Name -match '^\d+\.\d+\.\d+$' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'lib/apksigner.jar')) } |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (!$BuildTools) { throw 'Android SDK build-tools not found.' }
$signer = Join-Path $BuildTools 'lib/apksigner.jar'
$aapt = Join-Path $BuildTools ($IsWindows ? 'aapt.exe' : 'aapt')

function Confirm-CompanionApk([string]$Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Missing companion APK: $Path" }
    $details = & java -jar $signer verify --verbose --print-certs $Path
    # Build-tools 37 labels the certificate "V2 Signer:" instead of "Signer #1".
    $certificates = @($details -match 'Signer.* certificate SHA-256 digest: ')
    if ($LASTEXITCODE -ne 0 -or $details -notcontains 'Number of signers: 1' -or
        !$certificates.Count -or ($certificates -notmatch " certificate SHA-256 digest: $expectedSigner$")) {
        throw 'Companion must be signed with the original Android release key.'
    }
    $badging = & $aapt dump badging $Path
    $identity = "package: name='dev.androidwidget.companion' versionCode='$($version.VERSION_CODE)' versionName='$($version.VERSION_NAME)'"
    if ($LASTEXITCODE -ne 0 -or !($badging[0].StartsWith($identity)) -or $badging -contains 'application-debuggable') {
        throw "Expected a non-debuggable APK for $identity."
    }
    $hash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    return "VERSION_CODE=$($version.VERSION_CODE)","VERSION_NAME=$($version.VERSION_NAME)","SHA256=$hash"
}

function New-SignedCompanion([string]$Directory, [string]$Destination) {
    if (!$IsWindows) { throw 'DPAPI signing requires Windows. Use -SignedApk to import a signed package.' }
    $source = Join-Path $android 'app/build/outputs/apk/release/app-release-unsigned.apk'
    if (!(Test-Path -LiteralPath $source)) { throw 'Run :app:assembleRelease first.' }
    $store = Join-Path $Directory 'android-widget-release.jks'
    $passwordFile = Join-Path $Directory 'android-widget-release-password.dpapi'
    $secret = ConvertTo-SecureString (Get-Content -LiteralPath $passwordFile -Raw).Trim()
    try {
        # Only apksigner receives the password. Never pass it in command line arguments or to Gradle.
        $info = [Diagnostics.ProcessStartInfo]::new('java')
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        foreach ($arg in @('-jar', $signer, 'sign', '--ks', $store, '--ks-pass', 'env:COMPANION_SIGN_PASSWORD',
            '--key-pass', 'env:COMPANION_SIGN_PASSWORD', '--v4-signing-enabled', 'false', '--out', $Destination, $source)) {
            $info.ArgumentList.Add($arg)
        }
        $info.Environment['COMPANION_SIGN_PASSWORD'] = [Net.NetworkCredential]::new('', $secret).Password
        $process = [Diagnostics.Process]::Start($info)
        try {
            $process.WaitForExit()
            if ($process.ExitCode -ne 0) { throw 'APK signing failed.' }
        }
        finally { $process.Dispose() }
    }
    finally {
        if ($info) { [void]$info.Environment.Remove('COMPANION_SIGN_PASSWORD') }
        $secret.Dispose()
    }
}

if ($PSCmdlet.ParameterSetName -ne 'Verify') {
    $stage = Join-Path $vendor ("companion-" + [Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        if ($SigningDirectory) { New-SignedCompanion $SigningDirectory $stage }
        else { Copy-Item -LiteralPath $SignedApk -Destination $stage }
        $metadata = Confirm-CompanionApk $stage
        [IO.File]::Move($stage, $apk, $true)
        [IO.File]::WriteAllText($manifest, ($metadata -join "`n") + "`n")
    }
    finally {
        if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Force }
    }
}

$metadata = Confirm-CompanionApk $apk
if (($metadata -join ';') -cne ((Get-Content -LiteralPath $manifest) -join ';')) {
    throw 'The verified APK and vendor/DeviceWidget-Companion.properties disagree.'
}
if ($OutputDirectory) {
    $OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
    [void][IO.Directory]::CreateDirectory($OutputDirectory)
    $asset = Join-Path $OutputDirectory "DeviceWidget-Companion-$($version.VERSION_NAME).apk"
    Copy-Item -LiteralPath $apk -Destination $asset -Force
    if ((Get-FileHash -LiteralPath $asset).Hash -ne (Get-FileHash -LiteralPath $apk).Hash) {
        throw 'Release APK copy verification failed.'
    }
}
Write-Host "Verified Device Widget Companion $($version.VERSION_NAME) (code $($version.VERSION_CODE)) $($metadata[2])"
