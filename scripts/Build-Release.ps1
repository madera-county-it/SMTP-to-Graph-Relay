<#
.SYNOPSIS
    Builds a release package: SmtpToGraphRelay-<version>.zip, laid out ready to deploy.

.DESCRIPTION
    Developer tool (not deployed). Run from anywhere inside the repo.
      1. Reads <Version> from Directory.Build.props.
      2. Runs the tests (skip with -SkipTests).
      3. Publishes the service (Release, win-x64, framework-dependent).
      4. Assembles the deployment layout under artifacts\SmtpToGraphRelay-<version>\:
           SmtpToGraphRelay\
             appsettings.json
             Install-SmtpToGraphRelay.ps1
             Update-SmtpToGraphRelay.ps1
             New-GraphSecret.ps1
             README.md
             CHANGELOG.md
             bin\              (publish output)
      5. Zips it to artifacts\SmtpToGraphRelay-<version>.zip, then deletes the staging folder.

.PARAMETER SkipTests
    Do not run dotnet test first.

.PARAMETER IncludeSymbols
    Keep *.pdb files in bin\ (left out by default).

.EXAMPLE
    .\scripts\Build-Release.ps1
#>

[CmdletBinding()]
param(
    [switch]$SkipTests,
    [switch]$IncludeSymbols
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot   = Split-Path -Parent $PSScriptRoot
$project    = Join-Path $repoRoot 'src\SmtpToGraphRelay'
$buildProps = Join-Path $repoRoot 'Directory.Build.props'
$product    = 'SmtpToGraphRelay'

$version = ([xml](Get-Content -LiteralPath $buildProps -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "No <Version> found in $buildProps" }
$version = $version.Trim()

$artifacts  = Join-Path $repoRoot 'artifacts'
$stageRoot  = Join-Path $artifacts "$product-$version"
$packageDir = Join-Path $stageRoot $product
$binDir     = Join-Path $packageDir 'bin'
$zipPath    = Join-Path $artifacts "$product-$version.zip"

function Invoke-Dotnet {
    param([string[]]$Arguments)
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments -join ' ') failed (exit $LASTEXITCODE)" }
}

Write-Host "Packaging $product $version" -ForegroundColor Cyan

if (-not $SkipTests) {
    Write-Host 'Running tests...' -ForegroundColor Cyan
    Invoke-Dotnet @('test', (Join-Path $repoRoot 'SmtpToGraphRelay.sln'), '-c', 'Release', '--nologo')
}

# Clean staging area and old zip for this version.
if (Test-Path -LiteralPath $stageRoot) { Remove-Item -LiteralPath $stageRoot -Recurse -Force }
if (Test-Path -LiteralPath $zipPath)   { Remove-Item -LiteralPath $zipPath -Force }
New-Item -ItemType Directory -Path $binDir -Force | Out-Null

Write-Host 'Publishing...' -ForegroundColor Cyan
Invoke-Dotnet @('publish', $project, '-c', 'Release', '-p:PublishProfile=FolderProfile', "-p:PublishDir=$binDir\", '--nologo')

# appsettings.json lives at the package root, not in bin\.
Get-ChildItem -LiteralPath $binDir -Filter 'appsettings*.json' | Remove-Item -Force
if (-not $IncludeSymbols) { Get-ChildItem -LiteralPath $binDir -Filter '*.pdb' -Recurse | Remove-Item -Force }

$rootFiles = @(
    (Join-Path $project  'appsettings.json'),
    (Join-Path $repoRoot 'scripts\Install-SmtpToGraphRelay.ps1'),
    (Join-Path $repoRoot 'scripts\Update-SmtpToGraphRelay.ps1'),
    (Join-Path $repoRoot 'scripts\New-GraphSecret.ps1'),
    (Join-Path $repoRoot 'README.md'),
    (Join-Path $repoRoot 'CHANGELOG.md')
)
foreach ($f in $rootFiles) { Copy-Item -LiteralPath $f -Destination $packageDir }

if (-not (Test-Path -LiteralPath (Join-Path $binDir "$product.exe"))) { throw "$product.exe missing from publish output" }

Compress-Archive -Path $packageDir -DestinationPath $zipPath -CompressionLevel Optimal

$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash
Set-Content -LiteralPath "$zipPath.sha256" -Value "$hash  $(Split-Path -Leaf $zipPath)" -Encoding ascii

# The zip is the deliverable; drop the staging folder it was built from.
Remove-Item -LiteralPath $stageRoot -Recurse -Force

Write-Host ''
Write-Host "Package: $zipPath" -ForegroundColor Green
Write-Host "SHA256:  $hash"
