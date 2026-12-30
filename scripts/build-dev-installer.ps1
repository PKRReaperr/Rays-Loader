[CmdletBinding()]
param(
    [string]$IsccPath,
    [string]$ToolsDirectory,
    # Three numbers without leading zeros. Defaults to the current UTC time as
    # <year>.<month and day>.<hour and minute>, so later builds always compare higher.
    [string]$BuildVersion,
    [string]$Configuration = 'Release'
)

# Builds the Ray's Loader DEV installer, artifacts\RaysLoaderDev-Setup-<build version>.exe.
# It installs side by side with the public app and is what in-app DEV updates download.
# This script does not publish anything; uploading the installer is a separate, manual step.
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($BuildVersion)) {
    $now = [DateTime]::UtcNow
    $BuildVersion = '{0}.{1}.{2}' -f $now.Year, ($now.Month * 100 + $now.Day), ($now.Hour * 100 + $now.Minute)
}

. (Join-Path $PSScriptRoot 'publish-common.ps1')
$IsccPath = Find-InnoSetupCompiler -IsccPath $IsccPath

& (Join-Path $PSScriptRoot 'publish-dev.ps1') -Configuration $Configuration -ToolsDirectory $ToolsDirectory -BuildVersion $BuildVersion

& $IsccPath '/DDevBuild' "/DMyAppVersion=$BuildVersion" (Join-Path $repoRoot 'installer\setup.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed with exit code $LASTEXITCODE." }
$installer = Join-Path $repoRoot "artifacts\RaysLoaderDev-Setup-$BuildVersion.exe"
if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) { throw "The DEV installer was not created at '$installer'." }
Write-Host "Created $installer"
