<#
.SYNOPSIS
    Builds the Windows release of Convert Ultimator: FFmpeg, tests, publish, installer, portable zip and checksums.

.DESCRIPTION
    Runs in Windows PowerShell 5.1 and PowerShell 7+.
    Output goes to dist\:
      ConvertUltimator-Setup-<version>-win-x64.exe
      ConvertUltimator-<version>-win-x64-portable.zip
      SHA256SUMS-windows.txt

.PARAMETER Version
    Version to stamp on the build. Defaults to <Version> in Directory.Build.props.

.PARAMETER Configuration
    Build configuration. Defaults to Release.

.PARAMETER SkipTests
    Skip "dotnet test".

.NOTES
    The exe's product version is stamped with the commit it was built from, such as
    1.2.3+<commit>. The commit comes from git (on PATH or in %ProgramFiles%\Git), or from
    GITHUB_SHA in GitHub Actions. Uncommitted changes add ".dirty" and a warning, so a local
    build never claims to be a commit it isn't. In a tag build on GitHub Actions the tree
    must be clean and HEAD must be the tagged commit.

.EXAMPLE
    .\build.ps1
    .\build.ps1 -Version 1.2.0 -SkipTests
#>
[CmdletBinding()]
param(
    [string] $Version,
    [string] $Configuration = 'Release',
    [switch] $SkipTests
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$Root = $PSScriptRoot
$PropsFile = Join-Path $Root 'Directory.Build.props'
$AppProject = Join-Path $Root 'src\ConvertUltimator.App\ConvertUltimator.App.csproj'
$IssFile = Join-Path $Root 'installer\ConvertUltimator.iss'
$LicenseFile = Join-Path $Root 'LICENSE'
$NoticesFile = Join-Path $Root 'THIRD-PARTY-NOTICES.txt'
$PublishDir = Join-Path $Root 'publish\win-x64'
$DistDir = Join-Path $Root 'dist'
$FfmpegScript = Join-Path $Root 'packaging\windows\get-ffmpeg.ps1'
$FfmpegDir = Join-Path $Root 'artifacts\ffmpeg\win-x64'
$Runtime = 'win-x64'
$ExeName = 'ConvertUltimator.exe'

function Write-Step([string] $Message) {
    Write-Host ''
    Write-Host "==> $Message" -ForegroundColor Cyan
}

function Stop-Build([string] $Message) {
    Write-Host "ERROR: $Message" -ForegroundColor Red
    exit 1
}

function Invoke-Native([string] $FilePath, [string[]] $Arguments, [string] $What) {
    Write-Host "> $FilePath $($Arguments -join ' ')" -ForegroundColor DarkGray
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) {
        Stop-Build "$What failed with exit code $LASTEXITCODE."
    }
}

function Get-PropsVersion {
    if (-not (Test-Path -LiteralPath $PropsFile)) {
        Stop-Build "Directory.Build.props not found at $PropsFile."
    }
    [xml] $props = Get-Content -LiteralPath $PropsFile -Raw
    $node = $props.SelectSingleNode('/Project/PropertyGroup/Version')
    if ($null -eq $node -or [string]::IsNullOrWhiteSpace($node.InnerText)) {
        Stop-Build 'No <Version> found in Directory.Build.props. Pass -Version.'
    }
    return $node.InnerText.Trim()
}

function Test-DotnetHasSdk([string] $Path) {
    # A runtime-only install answers "dotnet --list-sdks" with nothing.
    # No stderr redirect: in Windows PowerShell 5.1 that turns any stderr line into a terminating error.
    $sdks = & $Path --list-sdks
    return ($LASTEXITCODE -eq 0) -and (@($sdks | Where-Object { $_ -match '^\d' }).Count -gt 0)
}

function Find-Dotnet {
    $candidates = @()
    $cmd = Get-Command 'dotnet' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $cmd) {
        $candidates += $cmd.Source
    }
    if ($env:LOCALAPPDATA) {
        $local = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
        if (Test-Path -LiteralPath $local) {
            $candidates += $local
        }
    }
    foreach ($candidate in $candidates) {
        if (Test-DotnetHasSdk $candidate) {
            # Test hosts and app hosts look for the runtime through DOTNET_ROOT,
            # so point it at the same install as the SDK.
            $env:DOTNET_ROOT = Split-Path -Parent $candidate
            return $candidate
        }
    }
    if ($candidates.Count -gt 0) {
        Stop-Build "dotnet was found ($($candidates -join ', ')) but no .NET SDK is installed there. Install the .NET 10 SDK: https://dotnet.microsoft.com/download"
    }
    Stop-Build 'dotnet was not found on PATH or at %LOCALAPPDATA%\Microsoft\dotnet. Install the .NET 10 SDK: https://dotnet.microsoft.com/download'
}

function Find-Iscc {
    $cmd = Get-Command 'ISCC.exe' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $cmd) {
        return $cmd.Source
    }
    $candidates = @()
    if ($env:LOCALAPPDATA) {
        $candidates += Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'
    }
    $pf86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
    if ($pf86) {
        $candidates += Join-Path $pf86 'Inno Setup 6\ISCC.exe'
    }
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) {
            return $candidate
        }
    }
    Stop-Build 'Inno Setup 6 (ISCC.exe) was not found on PATH, in %LOCALAPPDATA%\Programs\Inno Setup 6 or in %ProgramFiles(x86)%\Inno Setup 6. Install it from https://jrsoftware.org/isdl.php'
}

function Find-Git {
    $cmd = Get-Command 'git' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $cmd) {
        return $cmd.Source
    }
    $candidates = @()
    foreach ($base in @($env:ProgramFiles, $env:ProgramW6432, $env:LOCALAPPDATA)) {
        if ($base) {
            $candidates += Join-Path $base 'Git\cmd\git.exe'
            $candidates += Join-Path $base 'Programs\Git\cmd\git.exe'
        }
    }
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) {
            return $candidate
        }
    }
    return $null
}

function Write-Warn([string] $Message) {
    Write-Host "WARNING: $Message" -ForegroundColor Yellow
    if ($env:GITHUB_ACTIONS -eq 'true') {
        Write-Host "::warning::$Message"
    }
}

# Returns the commit to stamp into the version (with ".dirty" for uncommitted changes),
# or $null to leave it to the .NET SDK.
function Get-SourceRevision {
    $isTagBuild = ($env:GITHUB_ACTIONS -eq 'true') -and ($env:GITHUB_REF_TYPE -eq 'tag')
    $git = Find-Git
    $head = $null
    $dirty = $false
    if ($null -ne $git) {
        # No stderr redirect (see Test-DotnetHasSdk). Outside a repository git prints an error and returns non-zero.
        $out = & $git -C $Root rev-parse --verify HEAD
        if ($LASTEXITCODE -eq 0 -and "$out" -match '^[0-9a-f]{40}$') {
            $head = "$out"
            $status = & $git -C $Root status --porcelain --untracked-files=no
            if ($LASTEXITCODE -ne 0) {
                Stop-Build 'git status failed.'
            }
            $dirty = @($status | Where-Object { $_ }).Count -gt 0
        }
    }
    if ($null -eq $head -and $env:GITHUB_SHA -match '^[0-9a-f]{40}$') {
        $head = $env:GITHUB_SHA
    }
    if ($null -eq $head) {
        Write-Warn 'git was not found, so the version is not stamped with a commit by this script.'
        return $null
    }

    if ($isTagBuild) {
        # actions/checkout creates the tag ref locally. ^{commit} also resolves an annotated tag.
        $expected = $env:GITHUB_SHA
        if ($null -ne $git) {
            $tagCommit = & $git -C $Root rev-parse --verify --quiet "refs/tags/$env:GITHUB_REF_NAME^{commit}"
            if ($LASTEXITCODE -eq 0 -and $tagCommit) {
                $expected = "$tagCommit"
            }
        }
        if ($expected -and $head -ne $expected) {
            Stop-Build "HEAD is $head but tag $env:GITHUB_REF_NAME is $expected."
        }
        if ($dirty) {
            Stop-Build "The working tree has changes that are not in tag $env:GITHUB_REF_NAME."
        }
    }
    elseif ($null -ne $git) {
        $tagCommit = & $git -C $Root rev-parse --verify --quiet "refs/tags/v$Version^{commit}"
        if ($LASTEXITCODE -eq 0 -and $tagCommit -and "$tagCommit" -ne $head) {
            Write-Warn "Tag v$Version is $("$tagCommit".Substring(0, 7)), but this build is from $($head.Substring(0, 7))."
        }
    }

    if ($dirty) {
        Write-Warn 'The working tree has uncommitted changes. The version will end in ".dirty". Commit first for a release build.'
        return "$head.dirty"
    }
    return $head
}

function Get-Sha256([string] $Path) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        $bytes = $sha.ComputeHash($stream)
    }
    finally {
        $stream.Dispose()
        $sha.Dispose()
    }
    return -join ($bytes | ForEach-Object { $_.ToString('x2') })
}

# --- Inputs -----------------------------------------------------------------

if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = Get-PropsVersion
}
$Version = $Version.Trim()
if ($Version.StartsWith('v')) {
    $Version = $Version.Substring(1)
}
if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?([-+][0-9A-Za-z.-]+)?$') {
    Stop-Build "Version '$Version' is not a valid version such as 1.2.3 or 1.2.3-beta.1."
}
# Windows file version resources only accept numbers.
$NumericVersion = ($Version -split '[-+]')[0]

if (-not (Test-Path -LiteralPath $AppProject)) {
    Stop-Build "App project not found at $AppProject."
}
if (-not (Test-Path -LiteralPath $IssFile)) {
    Stop-Build "Installer script not found at $IssFile."
}
foreach ($doc in @($LicenseFile, $NoticesFile)) {
    if (-not (Test-Path -LiteralPath $doc)) {
        Stop-Build "$doc not found. The packages must ship it."
    }
}

$dotnet = Find-Dotnet
$iscc = Find-Iscc

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

$SourceRevision = Get-SourceRevision

Write-Host "Convert Ultimator $Version ($Configuration, $Runtime)"
Write-Host "dotnet: $dotnet"
Write-Host "ISCC:   $iscc"
Write-Host "Commit: $(if ($SourceRevision) { $SourceRevision } else { '(from the .NET SDK)' })"

$oldTestFfmpeg = $env:CU_TEST_FFMPEG
Push-Location $Root
try {
    # --- 1. FFmpeg ------------------------------------------------------------
    Write-Step 'Getting FFmpeg'
    & $FfmpegScript -Destination $FfmpegDir

    # --- 2. Tests -------------------------------------------------------------
    if ($SkipTests) {
        Write-Step 'Skipping tests (-SkipTests)'
    }
    else {
        Write-Step 'Running tests'
        # The media tests use the copy that ships, not one from PATH.
        $env:CU_TEST_FFMPEG = Join-Path $FfmpegDir 'bin'
        Invoke-Native $dotnet @('test', '-c', $Configuration) 'dotnet test'
    }

    # --- 3. Publish -----------------------------------------------------------
    Write-Step "Publishing $Runtime self-contained single file"
    if (Test-Path -LiteralPath $PublishDir) {
        Remove-Item -LiteralPath $PublishDir -Recurse -Force
    }
    $publishArgs = @(
        'publish', $AppProject,
        '-c', $Configuration,
        '-r', $Runtime,
        '--self-contained', 'true',
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:DebugType=none',
        # Compiled ahead of time, so the window opens faster.
        '-p:PublishReadyToRun=true',
        "-p:Version=$Version",
        '-o', $PublishDir
    )
    if ($SourceRevision) {
        # A global property, so it wins over the commit the SDK reads from .git.
        $publishArgs += "-p:SourceRevisionId=$SourceRevision"
    }
    Invoke-Native $dotnet $publishArgs 'dotnet publish'

    $exePath = Join-Path $PublishDir $ExeName
    if (-not (Test-Path -LiteralPath $exePath)) {
        Stop-Build "Publish did not produce $exePath. Check the App project's AssemblyName."
    }

    # SkiaSharp and HarfBuzzSharp ship native .pdb files (about 100 MB) that publish copies
    # even with DebugType=none. Users don't need them, so keep them out of the packages.
    Get-ChildItem -LiteralPath $PublishDir -Filter '*.pdb' -File -Recurse | Remove-Item -Force

    # In its own folder, where the app looks first. The setup and the zip take the whole publish folder.
    Copy-Item -LiteralPath $FfmpegDir -Destination (Join-Path $PublishDir 'ffmpeg') -Recurse

    $productVersion = (Get-Item -LiteralPath $exePath).VersionInfo.ProductVersion
    Write-Host "Product version: $productVersion"
    if ($SourceRevision -and -not ($productVersion.StartsWith($Version) -and $productVersion.EndsWith($SourceRevision))) {
        Stop-Build "$ExeName has product version '$productVersion', expected $Version with commit $SourceRevision."
    }

    New-Item -ItemType Directory -Force -Path $DistDir | Out-Null
    $setupBase = "ConvertUltimator-Setup-$Version-$Runtime"
    $setupPath = Join-Path $DistDir "$setupBase.exe"
    $zipPath = Join-Path $DistDir "ConvertUltimator-$Version-$Runtime-portable.zip"
    $sumsPath = Join-Path $DistDir 'SHA256SUMS-windows.txt'
    foreach ($old in @($setupPath, $zipPath, $sumsPath)) {
        if (Test-Path -LiteralPath $old) {
            Remove-Item -LiteralPath $old -Force
        }
    }

    # --- 4. Installer ---------------------------------------------------------
    Write-Step 'Compiling installer with Inno Setup'
    Invoke-Native $iscc @(
        '/Qp',
        "/DAppVersion=$Version",
        "/DAppVersionNumeric=$NumericVersion",
        "/DPublishDir=$PublishDir",
        "/O$DistDir",
        "/F$setupBase",
        $IssFile
    ) 'ISCC'
    if (-not (Test-Path -LiteralPath $setupPath)) {
        Stop-Build "ISCC did not produce $setupPath."
    }

    # --- 5. Portable zip ------------------------------------------------------
    Write-Step 'Creating portable zip'
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $PublishDir,
        $zipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false)
    # The licenses go next to the exe, as the installer does.
    $zip = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Update)
    try {
        foreach ($doc in @(@($LicenseFile, 'LICENSE.txt'), @($NoticesFile, 'THIRD-PARTY-NOTICES.txt'))) {
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zip, $doc[0], $doc[1], [System.IO.Compression.CompressionLevel]::Optimal)
        }
    }
    finally {
        $zip.Dispose()
    }

    # --- 6. Checksums ---------------------------------------------------------
    Write-Step 'Writing SHA256SUMS-windows.txt'
    $lines = foreach ($file in @($setupPath, $zipPath)) {
        '{0}  {1}' -f (Get-Sha256 $file), (Split-Path -Leaf $file)
    }
    # sha256sum format: lower-case hex, two spaces, file name, LF line endings, no BOM.
    $text = ($lines -join "`n") + "`n"
    [System.IO.File]::WriteAllText($sumsPath, $text, (New-Object System.Text.UTF8Encoding($false)))

    Write-Step 'Done'
    Get-ChildItem -LiteralPath $DistDir -File | ForEach-Object {
        Write-Host ('  {0,-60} {1,12:N0} bytes' -f $_.Name, $_.Length)
    }
}
finally {
    $env:CU_TEST_FFMPEG = $oldTestFfmpeg
    Pop-Location
}
