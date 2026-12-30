<#
.SYNOPSIS
    dependency update: applies same-major NuGet updates, verifies the build, bumps the patch version.

.DESCRIPTION
    Developer tool (not deployed). Run from anywhere inside the repo.
      1. Finds newer versions within the same major version (dotnet list package --outdated --highest-minor).
         New major versions are listed for manual review and never applied automatically.
      2. Writes the new versions into Directory.Packages.props.
      3. Restores, builds Release, runs the tests, and checks for vulnerable packages.
         If any step fails, Directory.Packages.props is restored and the script stops.
      4. Bumps the patch number in Directory.Build.props (1.0.3 -> 1.0.4), adds a CHANGELOG.md entry,
         and prints a suggested commit message. It does not commit.

.PARAMETER NoVersionBump
    Update packages but leave the version and CHANGELOG alone.

.EXAMPLE
    .\scripts\Update-Packages.ps1 -WhatIf     # list available updates only

.EXAMPLE
    .\scripts\Update-Packages.ps1             # apply, verify, bump patch
#>

[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [switch]$NoVersionBump
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot      = Split-Path -Parent $PSScriptRoot
$solution      = Join-Path $repoRoot 'SmtpToGraphRelay.sln'
$packagesProps = Join-Path $repoRoot 'Directory.Packages.props'
$buildProps    = Join-Path $repoRoot 'Directory.Build.props'
$changelog     = Join-Path $repoRoot 'CHANGELOG.md'

function Invoke-Dotnet {
    param([string[]]$Arguments, [string]$Step)
    Write-Host "> dotnet $($Arguments -join ' ')" -ForegroundColor DarkGray
    $output = & dotnet @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) {
        $output | Select-Object -Last 30 | ForEach-Object { Write-Host "  $_" }
        throw "$Step failed (exit $LASTEXITCODE)."
    }
    return $output
}

function Get-OutdatedPackages {
    param([switch]$HighestMinor)
    $arguments = @('list', $solution, 'package', '--outdated', '--format', 'json')
    if ($HighestMinor) { $arguments += '--highest-minor' }
    $json = (Invoke-Dotnet -Arguments $arguments -Step 'Outdated check') -join "`n" | ConvertFrom-Json

    $result = @{}
    foreach ($project in @($json.projects)) {
        if (-not $project.PSObject.Properties['frameworks']) { continue }
        foreach ($framework in @($project.frameworks)) {
            if (-not $framework.PSObject.Properties['topLevelPackages']) { continue }
            foreach ($package in @($framework.topLevelPackages)) {
                $result[$package.id] = [pscustomobject]@{
                    Id      = $package.id
                    Current = $package.requestedVersion
                    Latest  = $package.latestVersion
                }
            }
        }
    }
    return $result
}

function Get-MajorVersion([string]$Version) { return [int]($Version.Split('.')[0]) }

Push-Location $repoRoot
try {
    Write-Host 'Checking for package updates...'
    $sameMajor = Get-OutdatedPackages -HighestMinor
    $any       = Get-OutdatedPackages

    $majors = @($any.Values | Where-Object { (Get-MajorVersion $_.Latest) -gt (Get-MajorVersion $_.Current) } | Sort-Object Id)
    $updates = @($sameMajor.Values | Where-Object { $_.Latest -ne $_.Current } | Sort-Object Id)

    if ($majors.Count -gt 0) {
        Write-Host ''
        Write-Host 'New major versions available (review release notes, update manually):' -ForegroundColor Yellow
        $majors | ForEach-Object { Write-Host ("  {0,-48} {1,-10} -> {2}" -f $_.Id, $_.Current, $_.Latest) }
    }

    if ($updates.Count -eq 0) {
        Write-Host ''
        Write-Host 'All packages are on the latest version within their major version. Nothing to do.' -ForegroundColor Green
        return
    }

    Write-Host ''
    Write-Host 'Same-major updates:' -ForegroundColor Cyan
    $updates | ForEach-Object { Write-Host ("  {0,-48} {1,-10} -> {2}" -f $_.Id, $_.Current, $_.Latest) }

    if (-not $PSCmdlet.ShouldProcess($packagesProps, "Apply $($updates.Count) package update(s), build and test")) {
        return
    }

    # --- Apply ---
    $original = [System.IO.File]::ReadAllText($packagesProps)
    [xml]$props = $original
    foreach ($update in $updates) {
        $node = $props.SelectSingleNode("//PackageVersion[@Include='$($update.Id)']")
        if (-not $node) { throw "Package '$($update.Id)' is not listed in Directory.Packages.props." }
        $node.SetAttribute('Version', $update.Latest)
    }
    $settings = New-Object System.Xml.XmlWriterSettings
    $settings.Indent = $true
    $settings.OmitXmlDeclaration = $true
    $settings.Encoding = New-Object System.Text.UTF8Encoding($false)
    $writer = [System.Xml.XmlWriter]::Create($packagesProps, $settings)
    try { $props.Save($writer) } finally { $writer.Dispose() }

    # --- Verify (roll back on failure) ---
    try {
        Invoke-Dotnet -Arguments @('restore', $solution) -Step 'Restore' | Out-Null
        Invoke-Dotnet -Arguments @('build', $solution, '-c', 'Release', '--no-restore') -Step 'Release build' | Out-Null
        Invoke-Dotnet -Arguments @('test', '--solution', $solution) -Step 'Tests' | Select-Object -Last 6 | ForEach-Object { Write-Host "  $_" }
        $vulnerable = (Invoke-Dotnet -Arguments @('list', $solution, 'package', '--vulnerable', '--include-transitive') -Step 'Vulnerability scan') -join "`n"
        if ($vulnerable -match 'has the following vulnerable packages') {
            Write-Host $vulnerable
            throw 'Vulnerable packages remain after the update.'
        }
    } catch {
        [System.IO.File]::WriteAllText($packagesProps, $original)
        Write-Host ''
        Write-Host "Rolled back Directory.Packages.props: $($_.Exception.Message)" -ForegroundColor Red
        exit 1
    }

    Write-Host ''
    Write-Host 'Build, tests and vulnerability scan passed.' -ForegroundColor Green

    # --- Version + changelog ---
    $summary = $updates | ForEach-Object { "$($_.Id) $($_.Current) -> $($_.Latest)" }
    if ($NoVersionBump) {
        Write-Host 'Version not bumped (-NoVersionBump).'
        $newVersion = $null
    } else {
        [xml]$build = Get-Content -LiteralPath $buildProps -Raw
        $versionNode = $build.SelectSingleNode('//Version')
        $parts = $versionNode.InnerText.Split('.')
        $newVersion = '{0}.{1}.{2}' -f $parts[0], $parts[1], ([int]$parts[2] + 1)
        $buildText = Get-Content -LiteralPath $buildProps -Raw
        $buildText = $buildText -replace "<Version>$([regex]::Escape($versionNode.InnerText))</Version>", "<Version>$newVersion</Version>"
        [System.IO.File]::WriteAllText($buildProps, $buildText, (New-Object System.Text.UTF8Encoding($false)))

        $entry = "## [$newVersion] - $(Get-Date -Format 'yyyy-MM-dd')`r`n`r`n### Dependencies`r`n" +
                 (($summary | ForEach-Object { "- $_" }) -join "`r`n") + "`r`n`r`n"
        $log = Get-Content -LiteralPath $changelog -Raw
        $marker = [regex]::Match($log, '(?m)^## \[')
        $log = if ($marker.Success) { $log.Insert($marker.Index, $entry) } else { $log + "`r`n" + $entry }
        [System.IO.File]::WriteAllText($changelog, $log, (New-Object System.Text.UTF8Encoding($false)))
        Write-Host "Version bumped to $newVersion and CHANGELOG.md updated."
    }

    Write-Host ''
    Write-Host 'Suggested commit:' -ForegroundColor Cyan
    $title = if ($newVersion) { "chore(deps): package updates (v$newVersion)" } else { 'chore(deps): package updates' }
    Write-Host "  git commit -am `"$title`""
    if ($newVersion) { Write-Host "  git tag v$newVersion" }
} finally {
    Pop-Location
}
