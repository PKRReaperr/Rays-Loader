[CmdletBinding()]
param(
    [string]$IsccPath,
    [string]$ToolsDirectory,
    [switch]$SkipPublish,
    [switch]$SkipTools
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $SkipPublish) {
    & (Join-Path $PSScriptRoot 'publish-windows.ps1') -ToolsDirectory $ToolsDirectory -SkipTools:$SkipTools
}

. (Join-Path $PSScriptRoot 'publish-common.ps1')
$IsccPath = Find-InnoSetupCompiler -IsccPath $IsccPath

& $IsccPath (Join-Path $repoRoot 'installer\setup.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed with exit code $LASTEXITCODE." }
[xml]$properties = Get-Content -LiteralPath (Join-Path $repoRoot 'Directory.Build.props') -Raw
$version = @($properties.Project.PropertyGroup.Version | Where-Object { $_ })[0]
& (Join-Path $PSScriptRoot 'validate-version.ps1') -ExpectedVersion $version
Write-Host "Created $(Join-Path $repoRoot "artifacts\RaysLoader-Setup-$version.exe")"
