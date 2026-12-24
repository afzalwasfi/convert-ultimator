<#
.SYNOPSIS
    Puts the FFmpeg programs that ship with the Windows app into a folder.

.DESCRIPTION
    Runs in Windows PowerShell 5.1 and PowerShell 7+. build.ps1 and the Windows CI both use it,
    so the tests run with exactly the programs that users get.

    The download is one fixed release, kept in artifacts\ffmpeg and checked against its SHA-256
    every time before anything is taken out of it.

    To update: change $Name, $Url and $Sha256 together (the digest is on the release page), then
    the FFmpeg section of THIRD-PARTY-NOTICES.txt.

.PARAMETER Destination
    The folder to fill. It is emptied first.
#>
[CmdletBinding()]
param([Parameter(Mandatory = $true)] [string] $Destination)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$Name = 'ffmpeg-9.1-essentials_build'
$Url = "https://github.com/GyanD/codexffmpeg/releases/download/9.1/$Name.zip"
$Sha256 = 'b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd'

# The name in the zip, and the name it ships under. No other path from the zip is ever used.
$Files = @(
    @("$Name/bin/ffmpeg.exe", 'ffmpeg.exe'),
    @("$Name/bin/ffprobe.exe", 'ffprobe.exe'),
    @("$Name/LICENSE", 'LICENSE.txt'),
    @("$Name/README.txt", 'README.txt')
)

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
    Write-Host "Downloading $Url"
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    for ($attempt = 1; ; $attempt++) {
        try {
            Invoke-WebRequest -Uri $Url -OutFile $part -UseBasicParsing
            break
        }
        catch {
            if ($attempt -ge 3) { throw }
            Start-Sleep -Seconds (5 * $attempt)
        }
    }
    if (-not (Test-Download $part)) {
        Remove-Item -LiteralPath $part -Force
        throw "$Url does not have the expected SHA-256 $Sha256."
    }
    Move-Item -LiteralPath $part -Destination $Zip -Force
}

if (Test-Path -LiteralPath $Destination) {
    Remove-Item -LiteralPath $Destination -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $Destination | Out-Null

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::OpenRead($Zip)
try {
    foreach ($file in $Files) {
        $entry = $archive.GetEntry($file[0])
        if ($null -eq $entry) {
            throw "$($file[0]) is not in $Zip."
        }
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $Destination $file[1]))
    }
}
finally {
    $archive.Dispose()
}
Write-Host "FFmpeg is in $Destination"