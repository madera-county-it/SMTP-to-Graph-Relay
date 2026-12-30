<#
.SYNOPSIS
  Updates an installed SMTP-to-Graph Relay from a release zip (SmtpToGraphRelay-<version>.zip).

.DESCRIPTION
  - Finds the release zip: -PackagePath, or the newest SmtpToGraphRelay-*.zip in your Downloads folder.
  - Checks the zip against its .sha256 file when one sits next to it.
  - Finds BasePath from the installed service (the folder above bin\), unless -BasePath is given.
  - Stops the service, backs up bin\ to bin.previous\, and replaces bin\ and the scripts.
  - Keeps appsettings.json, the secrets file, logs, the service account, strict mode and the firewall
    rule exactly as they are. The packaged appsettings.json is saved as appsettings.json.new so you
    can compare it for new settings.
  - Files keep the folder ACLs set by the installer (bin\ and BasePath are kept, only their contents change).
  - Starts the service. If it does not start, bin\ is restored from bin.previous\ and the reason is shown.

.PARAMETER ServiceName
  The installed service (default: SMTP_Relay).

.PARAMETER PackagePath
  Release zip to install. Default: the newest SmtpToGraphRelay-*.zip in the current user's Downloads folder.

.PARAMETER BasePath
  Deployment root. Default: read from the service's executable path.

.PARAMETER SkipHashCheck
  Do not check the zip against its .sha256 file.

.EXAMPLE
  .\Update-SmtpToGraphRelay.ps1

.EXAMPLE
  .\Update-SmtpToGraphRelay.ps1 -ServiceName SMTP_Relay_Test -PackagePath D:\SmtpToGraphRelay-1.0.1.zip

.NOTES
  Requires administrative privileges. Compatible with Windows PowerShell 5.1 and PowerShell 7.
#>

[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param(
    [ValidatePattern('^[A-Za-z0-9_\-]+$')]
    [string]$ServiceName = 'SMTP_Relay',

    [string]$PackagePath,

    [string]$BasePath,

    [switch]$SkipHashCheck
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$product = 'SmtpToGraphRelay'
# Files the package puts in BasePath. appsettings.json is never overwritten.
$rootFiles = 'Install-SmtpToGraphRelay.ps1', 'Update-SmtpToGraphRelay.ps1', 'New-GraphSecret.ps1',
             'README.md', 'CHANGELOG.md'

function Get-StartFailureReason {
    param([datetime]$Since)
    Start-Sleep -Seconds 2
    $evt = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $Since.AddSeconds(-5); Level = 1, 2 } -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -eq $product -or ($_.ProviderName -in '.NET Runtime', 'Application Error' -and $_.Message -match $product) } |
        Select-Object -First 1
    if ($evt) { return "$($evt.ProviderName) event $($evt.Id):`n$($evt.Message)" }
    return 'No reason was recorded in the Application event log. Check the relay log.'
}

try {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run this script as Administrator.'
    }

    # --- Service and BasePath ---
    $svc = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'"
    if (-not $svc) { throw "Service '$ServiceName' is not installed. Use Install-SmtpToGraphRelay.ps1 for a new install." }
    if (-not $BasePath) {
        $exe = if ($svc.PathName -match '^\s*"([^"]+)"') { $Matches[1] } else { ($svc.PathName -split '\s+')[0] }
        $BasePath = Split-Path -Parent (Split-Path -Parent $exe)
    }
    $BasePath = [System.IO.Path]::GetFullPath($BasePath)
    $binDir   = Join-Path $BasePath 'bin'
    if (-not (Test-Path -LiteralPath (Join-Path $binDir "$product.exe"))) { throw "$product.exe not found in '$binDir'. Pass -BasePath." }

    # --- Package ---
    if (-not $PackagePath) {
        $downloads = Join-Path ([Environment]::GetFolderPath('UserProfile')) 'Downloads'
        $latest = Get-ChildItem -LiteralPath $downloads -Filter "$product-*.zip" -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime | Select-Object -Last 1
        if (-not $latest) { throw "No $product-*.zip found in '$downloads'. Pass -PackagePath." }
        $PackagePath = $latest.FullName
    }
    $PackagePath = (Resolve-Path -LiteralPath $PackagePath).Path

    $hashFile = "$PackagePath.sha256"
    if (-not $SkipHashCheck -and (Test-Path -LiteralPath $hashFile)) {
        $expected = ((Get-Content -LiteralPath $hashFile -Raw).Trim() -split '\s+')[0]
        $actual   = (Get-FileHash -LiteralPath $PackagePath -Algorithm SHA256).Hash
        if ($expected -ne $actual) { throw "SHA256 mismatch for '$PackagePath'. Expected $expected, got $actual." }
        Write-Host 'SHA256 check passed.'
    } elseif (-not $SkipHashCheck) {
        Write-Warning "No .sha256 file next to the zip; skipping the hash check."
    }

    $staging = Join-Path ([System.IO.Path]::GetTempPath()) "$product-update-$([guid]::NewGuid().ToString('N'))"
    Expand-Archive -LiteralPath $PackagePath -DestinationPath $staging
    try {
        $pkgRoot = Join-Path $staging $product
        if (-not (Test-Path -LiteralPath $pkgRoot)) { $pkgRoot = $staging }   # zip without the top folder
        $pkgBin = Join-Path $pkgRoot 'bin'
        $pkgExe = Join-Path $pkgBin "$product.exe"
        if (-not (Test-Path -LiteralPath $pkgExe)) { throw "The zip has no bin\$product.exe; is it a $product release package?" }

        $oldVersion = (Get-Item -LiteralPath (Join-Path $binDir "$product.exe")).VersionInfo.ProductVersion
        $newVersion = (Get-Item -LiteralPath $pkgExe).VersionInfo.ProductVersion
        Write-Host "Updating '$ServiceName' in $BasePath from v$oldVersion to v$newVersion"
        Write-Host "Package: $PackagePath"

        if (-not $PSCmdlet.ShouldProcess("$ServiceName ($BasePath)", "Update to v$newVersion")) { return }

        # --- Stop ---
        $service = Get-Service -Name $ServiceName
        if ($service.Status -ne 'Stopped') {
            Stop-Service -Name $ServiceName -Force
            $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
        }

        # --- Back up bin\ and replace its contents (the folder and its ACL stay) ---
        $backup = Join-Path $BasePath 'bin.previous'
        if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force }
        New-Item -ItemType Directory -Path $backup | Out-Null
        Get-ChildItem -LiteralPath $binDir -Force | Copy-Item -Destination $backup -Recurse -Force

        Get-ChildItem -LiteralPath $binDir -Force | Remove-Item -Recurse -Force
        Get-ChildItem -LiteralPath $pkgBin -Force | Copy-Item -Destination $binDir -Recurse -Force
        Write-Host "Replaced bin\ (previous version kept in bin.previous\)."

        foreach ($name in $rootFiles) {
            $src = Join-Path $pkgRoot $name
            if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination $BasePath -Force }
        }
        $pkgSettings = Join-Path $pkgRoot 'appsettings.json'
        if (Test-Path -LiteralPath $pkgSettings) {
            Copy-Item -LiteralPath $pkgSettings -Destination (Join-Path $BasePath 'appsettings.json.new') -Force
        }
        Write-Host 'Updated scripts. appsettings.json kept; the packaged copy is appsettings.json.new for comparison.'

        # --- Service description shows the version ---
        if ($svc.Description -and $oldVersion -and $svc.Description -match [regex]::Escape("v$oldVersion")) {
            $desc = $svc.Description -replace [regex]::Escape("v$oldVersion"), "v$newVersion"
            & sc.exe description $ServiceName $desc | Out-Null
        }

        # --- Start, roll back on failure ---
        $startedAt = Get-Date
        try {
            Start-Service -Name $ServiceName -ErrorAction Stop
            (Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
        } catch {
            $reason = Get-StartFailureReason -Since $startedAt
            Write-Warning "v$newVersion did not start. Restoring v$oldVersion from bin.previous\."
            Get-ChildItem -LiteralPath $binDir -Force | Remove-Item -Recurse -Force
            Get-ChildItem -LiteralPath $backup -Force | Copy-Item -Destination $binDir -Recurse -Force
            if ($svc.Description) { & sc.exe description $ServiceName $svc.Description | Out-Null }
            Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
            throw "Update failed; v$oldVersion restored. Reason:`n$reason"
        }

        Write-Host ''
        Write-Host "Updated '$ServiceName' to v$newVersion and started it." -ForegroundColor Green
    } finally {
        Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
    }
} catch {
    Write-Error $_.Exception.Message
    exit 1
}
