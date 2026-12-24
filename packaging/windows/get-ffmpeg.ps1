<#
.SYNOPSIS
    Puts the FFmpeg programs that ship with the Windows app into a folder.

.DESCRIPTION
    Runs in Windows PowerShell 5.1 and PowerShell 7+. build.ps1 and the Windows CI both use it,
    so the tests run with exactly the programs that users get.

    The download is one fixed release, kept in artifacts\ffmpeg and checked against its SHA-256
    every time before anything is taken out of it.

    To update: change $Tag, $Version and $Sha256 together (the digest is on the release page), the
    same in packaging\linux\get-ffmpeg.sh, then the FFmpeg section of THIRD-PARTY-NOTICES.txt.
    Pick the last build of a month: BtbN deletes the others after two weeks, and these after about two years.

.PARAMETER Destination
    The folder to fill. It is emptied first. The programs go into its bin folder.
#>
[CmdletBinding()]
param([Parameter(Mandatory = $true)] [string] $Destination)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$Tag = 'autobuild-2026-11-30-12-45'
$Version = 'n9.1-7-gb19b76de55'
$Name = "ffmpeg-$Version-win64-gpl-shared-9.1"
$Sha256 = '65b78c3dd8e2885e1ac98f8ff39ae04fde4d88e9373fe30f24b87a4644ff3df4'

# The second is a copy of our own, for when the first is gone. The checksum is the same for both.
$Urls = @(
    "https://github.com/BtbN/FFmpeg-Builds/releases/download/$Tag/$Name.zip",
    "https://github.com/afzalwasfi/convert-ultimator/releases/download/ffmpeg-$Version/$Name.zip"
)

# The two programs, the libraries they share, and the license. No other path from the zip is ever used.
$Files = @('LICENSE.txt') + @('ffmpeg.exe', 'ffprobe.exe', 'avcodec-63.dll', 'avdevice-63.dll', 'avfilter-12.dll',
    'avformat-63.dll', 'avutil-61.dll', 'swresample-7.dll', 'swscale-10.dll' | ForEach-Object { "bin/$_" })

$Root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$Cache = Join-Path $Root 'artifacts\ffmpeg'
$Zip = Join-Path $Cache "$Name.zip"
$Destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)

function Test-Download([string] $Path) {
    return (Test-Path -LiteralPath $Path) -and ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -eq $Sha256)
}

if (-not (Test-Download $Zip)) {
    New-Item -ItemType Directory -Force -Path $Cache | Out-Null
    $part = "$Zip.part"
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $done = $false
    foreach ($url in $Urls) {
        for ($attempt = 1; $attempt -le 3 -and -not $done; $attempt++) {
            if ($attempt -gt 1) { Start-Sleep -Seconds (3 * $attempt) }
            Write-Host "Downloading $url"
            try {
                Invoke-WebRequest -Uri $url -OutFile $part -UseBasicParsing
                $done = Test-Download $part
                if (-not $done) { Write-Host "  It does not have the expected SHA-256 $Sha256." }
            }
            catch {
                Write-Host "  $($_.Exception.Message)"
            }
        }
        if ($done) { break }
    }
    if (-not $done) {
        if (Test-Path -LiteralPath $part) { Remove-Item -LiteralPath $part -Force }
        throw 'FFmpeg could not be downloaded from any of its addresses.'
    }
    Move-Item -LiteralPath $part -Destination $Zip -Force
}

if (Test-Path -LiteralPath $Destination) {
    Remove-Item -LiteralPath $Destination -Recurse -Force
}
New-Item -ItemType Directory -Force -Path (Join-Path $Destination 'bin') | Out-Null

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::OpenRead($Zip)
try {
    foreach ($file in $Files) {
        $entry = $archive.GetEntry("$Name/$file")
        if ($null -eq $entry) {
            throw "$file is not in $Zip."
        }
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $Destination $file))
    }
}
finally {
    $archive.Dispose()
}
Write-Host "FFmpeg is in $Destination"