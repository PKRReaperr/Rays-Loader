[CmdletBinding()]
param(
    [string]$Configuration = 'Debug',
    [string]$ToolsDirectory,
    # Stamps the build version that in-app DEV updates compare against.
    # build-dev-installer.ps1 passes it; local builds leave it out and do not self-update.
    [string]$BuildVersion
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$devRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts\dev'))
$publishDirectory = [IO.Path]::GetFullPath((Join-Path $devRoot 'win-x64'))
$expectedPrefix = $devRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar

if (-not $publishDirectory.StartsWith($expectedPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to publish outside the managed DEV artifacts directory: $publishDirectory"
}

if (Get-Process RaysLoader -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq (Join-Path $publishDirectory 'RaysLoader.exe') }) {
    throw 'Close Ray''s Loader DEV before publishing. The live application can remain open.'
}

if ($BuildVersion -and $BuildVersion -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
    throw "The DEV build version '$BuildVersion' must be three numbers without leading zeros, such as 2026.1116.1830."
}

if ($ToolsDirectory) {
    $ToolsDirectory = (Resolve-Path -LiteralPath $ToolsDirectory).Path
    if ($ToolsDirectory.StartsWith($publishDirectory, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Use a tools source outside the DEV publish directory.'
    }
}

if (Test-Path -LiteralPath $publishDirectory) {
    Remove-Item -LiteralPath $publishDirectory -Recurse -Force
}

. (Join-Path $PSScriptRoot 'publish-common.ps1')
$publishArguments = @(
    '-c', $Configuration, '-p:Platform=x64', '--self-contained', 'true',
    '-p:PublicRelease=false', '-p:PublishSingleFile=false')
if ($BuildVersion) { $publishArguments += "-p:DevBuildVersion=$BuildVersion" }
Invoke-StagedPublish -ProjectPath (Join-Path $repoRoot 'src\RaysLoader\RaysLoader.csproj') `
    -Destination $publishDirectory -PublishArguments $publishArguments

if ($ToolsDirectory) {
    $toolDestination = Join-Path $publishDirectory 'tools'
    New-Item -ItemType Directory -Path $toolDestination -Force | Out-Null
    foreach ($toolName in @('yt-dlp.exe', 'ffmpeg.exe', 'ffprobe.exe', 'deno.exe')) {
        $toolSource = Join-Path $ToolsDirectory $toolName
        if (Test-Path -LiteralPath $toolSource -PathType Leaf) {
            Copy-Item -LiteralPath $toolSource -Destination (Join-Path $toolDestination $toolName)
        }
    }
}

Write-Host "Published Ray's Loader DEV to $publishDirectory"
Write-Host 'DEV settings, managed tools, updates, and logs use %LOCALAPPDATA%\RaysLoaderDev.'
