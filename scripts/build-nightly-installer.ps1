[CmdletBinding()]
param(
    [string]$IsccPath,
    [string]$ToolsDirectory,
    [string]$BuildVersion,
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'publish-common.ps1')
$IsccPath = Find-InnoSetupCompiler -IsccPath $IsccPath
if ([string]::IsNullOrWhiteSpace($BuildVersion)) {
    $now = [DateTime]::UtcNow
    $BuildVersion = '{0}.{1}.{2}' -f $now.Year, ($now.Month * 100 + $now.Day), ($now.Hour * 100 + $now.Minute)
}
if ($BuildVersion -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$' -or
    -not ($BuildVersion -as [version])) {
    throw 'Nightly requires a three-part numeric build version without leading zeros.'
}

$output = Join-Path $repoRoot 'artifacts\nightly\win-x64'
if (Get-Process RaysLoader -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq (Join-Path $output 'RaysLoader.exe') }) {
    throw 'Close the local Nightly build before rebuilding it.'
}
if ($ToolsDirectory) {
    $ToolsDirectory = (Resolve-Path -LiteralPath $ToolsDirectory).Path
    if ($ToolsDirectory.StartsWith($output, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The tools directory must be outside the Nightly output.'
    }
}

$publishArgs = @('-c', $Configuration, '-p:Platform=x64', '--self-contained', 'true',
    '-p:PublicRelease=false', '-p:NightlyBuild=true', "-p:NightlyBuildVersion=$BuildVersion", '-p:PublishSingleFile=false')
Invoke-StagedPublish -ProjectPath (Join-Path $repoRoot 'src\RaysLoader\RaysLoader.csproj') -Destination $output -PublishArguments $publishArgs
if ($ToolsDirectory) {
    $destination = Join-Path $output 'tools'
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    foreach ($name in @('yt-dlp.exe', 'ffmpeg.exe', 'ffprobe.exe', 'deno.exe')) {
        $file = Join-Path $ToolsDirectory $name
        if (Test-Path -LiteralPath $file -PathType Leaf) {
            Copy-Item -LiteralPath $file -Destination $destination
        }
    }
}

& $IsccPath '/DNightlyBuild' "/DMyAppVersion=$BuildVersion" (Join-Path $repoRoot 'installer\setup.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed with exit code $LASTEXITCODE." }
$installer = Join-Path $repoRoot "artifacts\RaysLoaderNightly-Setup-$BuildVersion.exe"
if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) { throw "Nightly installer missing at '$installer'." }
Write-Host "Created $installer"
