[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+([-.][0-9A-Za-z.-]+)?$')]
    [string]$Version,
    [switch]$IncludeLinux
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
if (!$Version) {
    $Version = ([xml](Get-Content -LiteralPath (Join-Path $repoRoot "Directory.Build.props") -Raw)).Project.PropertyGroup.Version
}
$artifactRoot = Join-Path $repoRoot "artifacts\releases\$Version"
$packageRoot = Join-Path $artifactRoot "packages"
$sourceRoot = Join-Path $repoRoot "artifacts\compliance\sources"
$localDotnet = Join-Path $repoRoot ".tools\dotnet10\dotnet.exe"
$dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { "dotnet" }
if ($dotnet -eq $localDotnet) {
    $localDotnetHome = Join-Path $repoRoot ".tools\dotnet-home10"
    if (Test-Path -LiteralPath $localDotnetHome) { $env:DOTNET_CLI_HOME = $localDotnetHome }
}

if ($IncludeLinux -and $PSVersionTable.PSVersion -lt [version]'7.3') {
    throw 'Linux cross-packaging needs PowerShell 7.3 or later (System.Formats.Tar).'
}
if (Test-Path -LiteralPath $artifactRoot) {
    throw "Release directory already exists: $artifactRoot. Remove that exact version directory before rebuilding."
}

$sourceHashes = [ordered]@{
    "scrcpy-4.0.tar.gz" = "A62BC2639E1D56B3E7EBAA20D8DEB4947DD02954B3362BDEBE2EF9F7EAE41B00"
    "ffmpeg-8.1.1.tar.xz" = "B6863ADDE98898F42602017462871B5F6333E65AEC803FDD7A6308639C52EDF3"
    "libusb-1.0.29.tar.gz" = "7C2DD39C0B2589236E48C93247C986AE272E27570942B4163CB00A060FCF1B74"
}

foreach ($entry in $sourceHashes.GetEnumerator()) {
    $path = Join-Path $sourceRoot $entry.Key
    if (-not (Test-Path -LiteralPath $path)) {
        throw "Missing corresponding source: $path"
    }
    $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
    if ($actual -ne $entry.Value) {
        throw "SHA-256 mismatch for $($entry.Key): $actual"
    }
}

$scrcpy = Join-Path $repoRoot 'vendor/scrcpy-win64-v4.0.zip'
if ((Get-FileHash -LiteralPath $scrcpy).Hash -ne '75DBEB5B00E6F64292F26F70900AE55CA397786BDFB0B9BBEB481A0549047457') {
    throw 'Unexpected scrcpy 4.0 Windows archive.'
}

# Reuse the same verified APK even when only the desktop version changes.
& (Join-Path $PSScriptRoot "companion_release.ps1") -OutputDirectory $packageRoot

# The Windows host can cross-publish Linux without downloading a separate tool bundle.
# Set POSIX permissions explicitly because the staging files live on NTFS.
function New-LinuxArchive([string]$PublishDirectory, [string]$Archive, [string]$Rid) {
    $hostPath = Join-Path $PublishDirectory 'DeviceWidget'
    $header = [byte[]](Get-Content -LiteralPath $hostPath -AsByteStream -TotalCount 20)
    $machine = if ($Rid -eq 'linux-x64') { 62 } else { 183 }
    if ($header.Length -ne 20 -or [Convert]::ToHexString($header, 0, 6) -ne '7F454C460201' -or
        [BitConverter]::ToUInt16($header, 18) -ne $machine) {
        throw "Unexpected ELF architecture for $Rid."
    }
    $output = [IO.File]::Open($Archive, [IO.FileMode]::CreateNew)
    try {
        $gzip = [IO.Compression.GZipStream]::new($output, [IO.Compression.CompressionLevel]::Optimal, $true)
        try {
            $tar = [System.Formats.Tar.TarWriter]::new($gzip, [System.Formats.Tar.TarEntryFormat]::Ustar, $true)
            try {
                foreach ($file in Get-ChildItem -LiteralPath $PublishDirectory -Recurse -File | Sort-Object FullName) {
                    if ($file.Extension -eq '.pdb') { continue }
                    $path = [IO.Path]::GetRelativePath($PublishDirectory, $file.FullName).Replace('\', '/')
                    $entry = [System.Formats.Tar.UstarTarEntry]::new([System.Formats.Tar.TarEntryType]::RegularFile, "DeviceWidget/$path")
                    $entry.Mode = if ($path -eq 'DeviceWidget') { [Convert]::ToInt32("755", 8) } else { [Convert]::ToInt32("644", 8) }
                    $entry.ModificationTime = $file.LastWriteTimeUtc
                    $entry.DataStream = $file.OpenRead()
                    try { $tar.WriteEntry($entry) } finally { $entry.DataStream.Dispose() }
                }
            } finally { $tar.Dispose() }
        } finally { $gzip.Dispose() }
    } finally { $output.Dispose() }
}

$targets = @('win-x64', 'win-arm64')
if ($IncludeLinux) { $targets += 'linux-x64', 'linux-arm64' }
foreach ($rid in $targets) {
    $publish = Join-Path $artifactRoot "publish\$rid"
    & $dotnet publish (Join-Path $repoRoot 'src/AndroidWidget.Desktop/AndroidWidget.Desktop.csproj') -c Release -r $rid --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false `
        -p:Version=$Version -o $publish
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $rid." }

    $prefix = Join-Path $packageRoot "DeviceWidget-for-Android-$Version-$rid"
    if ($rid.StartsWith('linux-')) {
        New-LinuxArchive $publish "$prefix.tar.gz" $rid
        continue
    }

    $archive = "$prefix.zip"
    $packageItems = Get-ChildItem -LiteralPath $publish |
        Where-Object Extension -ne ".pdb" |
        Select-Object -ExpandProperty FullName
    Compress-Archive -Path $packageItems -DestinationPath $archive -CompressionLevel Optimal

    & (Join-Path $repoRoot "tools\build_windows_installer.ps1") `
        -Version $Version -Rid $rid -PublishDirectory $publish -OutputDirectory $packageRoot
    if ($LASTEXITCODE -ne 0) { throw "Installer build failed for $($target.Rid)." }
}

foreach ($entry in $sourceHashes.GetEnumerator()) {
    Copy-Item -LiteralPath (Join-Path $sourceRoot $entry.Key) -Destination $packageRoot
}
Copy-Item -LiteralPath (Join-Path $repoRoot "LICENSE") -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $repoRoot "THIRD_PARTY_NOTICES.md") -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $repoRoot "SOURCE_OFFER.md") -Destination $packageRoot

$sumLines = Get-ChildItem -LiteralPath $packageRoot -File |
    Where-Object Name -ne "SHA256SUMS.txt" |
    Sort-Object Name |
    ForEach-Object { "{0}  {1}" -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name }
[System.IO.File]::WriteAllText((Join-Path $packageRoot "SHA256SUMS.txt"), ($sumLines -join "`n") + "`n")

Write-Host "Release packages: $packageRoot"
if ($IncludeLinux) { Write-Host "Linux archives require adb and scrcpy on PATH." }
