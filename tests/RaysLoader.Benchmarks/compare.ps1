<#
.SYNOPSIS
Runs the same synthetic workload against Core of an earlier commit and of the working files.
It reads Git but changes nothing in it, and builds in a new folder under the temp folder.
#>
param([string]$Baseline = '6356c9ee993ceee320a937d0d838ec2b0ef6af6f')

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$work = Join-Path ([IO.Path]::GetTempPath()) "RaysLoaderBenchmarks-$([guid]::NewGuid().ToString('N'))"
$before = Join-Path $work 'before'
$after = Join-Path $work 'after'
$parts = 'src/RaysLoader.Core', 'Directory.Build.props', 'Directory.Packages.props'
New-Item -ItemType Directory -Path $before, $after | Out-Null

git -C $root archive --format=zip -o (Join-Path $work 'before.zip') $Baseline @parts
if ($LASTEXITCODE) { throw 'The baseline could not be read from Git.' }
Expand-Archive (Join-Path $work 'before.zip') $before
# Copies, so that no build output reaches the project.
robocopy (Join-Path $root 'src\RaysLoader.Core') (Join-Path $after 'src\RaysLoader.Core') /E /XD bin obj /NFL /NDL /NJH /NJS | Out-Null
if ($LASTEXITCODE -ge 8) { throw 'The working files could not be copied.' }
Copy-Item (Join-Path $root 'Directory.Build.props'), (Join-Path $root 'Directory.Packages.props') $after

foreach ($version in $before, $after) {
    $project = Join-Path $version 'tests\RaysLoader.Benchmarks'
    New-Item -ItemType Directory -Path $project | Out-Null
    Copy-Item (Join-Path $PSScriptRoot 'Program.cs'), (Join-Path $PSScriptRoot 'RaysLoader.Benchmarks.csproj') $project
    dotnet build $project -c Release -v q --nologo
    if ($LASTEXITCODE) { throw 'The benchmark could not be built.' }
}
# One after the other, so that they do not slow each other down.
foreach ($version in $before, $after) {
    Write-Host "`n=== $(Split-Path $version -Leaf) ==="
    dotnet (Join-Path $version 'tests\RaysLoader.Benchmarks\bin\Release\net8.0\RaysLoader.Benchmarks.dll')
    if ($LASTEXITCODE) { throw 'The benchmark failed.' }
}
Write-Host "`nBuilt in $work"
