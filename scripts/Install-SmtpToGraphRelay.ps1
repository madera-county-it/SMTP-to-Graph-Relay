<#
.SYNOPSIS
  Installs the SMTP-to-Graph Relay as a Windows service running as a virtual service account,
  with strict filesystem ACLs and (optionally) DPAPI-protected Graph credentials.

.DESCRIPTION
  - Validates admin privileges.
  - Reads appsettings.json from BasePath (port, log folder, secrets path).
  - Checks that the .NET 10 runtime is installed and warns if not. Installing and updating .NET
    is up to the server admin: https://dotnet.microsoft.com/download/dotnet/10.0
  - Installs the service as NT SERVICE\<ServiceName> (virtual service account), enables the
    service SID, and configures restart-on-failure.
  - Applies explicit, non-inherited ACLs:
      BasePath        Administrators/SYSTEM Full, service Read & Execute (Traverse is needed)
      BasePath\bin    Administrators/SYSTEM Full, service Read & Execute
      logs folder     Administrators/SYSTEM Full, service Modify
      appsettings     Administrators/SYSTEM Full, service Read
  - Optionally runs New-GraphSecret.ps1 to create the DPAPI secrets file (after the ACL pass,
    so the secrets folder keeps its own strict ACL).
  - Adds a Windows Firewall rule that blocks inbound TCP to the relay port from other machines
    (skip with -SkipFirewall). Loopback is not filtered, so local applications still connect.
  - Starts the service and checks the listener.
  - Optionally enables strict mode (recipient allow/block lists) for non-production servers.

  Expected layout:
    <BasePath>\appsettings.json
    <BasePath>\bin\SmtpToGraphRelay.exe   (publish output)
    <BasePath>\New-GraphSecret.ps1

.PARAMETER BasePath
  Root directory of the deployment (contains appsettings.json and bin\).

.PARAMETER ServiceName
  Windows service name (default: SMTP_Relay). The service runs as NT SERVICE\<ServiceName>.

.PARAMETER SettingsFileName
  File name of the settings file inside BasePath (default: appsettings.json).

.PARAMETER ServiceDisplayName
  Display name for the Windows service.

.PARAMETER ServiceDescription
  Description for the Windows service.

.PARAMETER SkipGraphSecret
  Do not run New-GraphSecret.ps1 (use when the secrets file already exists).

.PARAMETER GraphSecretScriptPath
  Path to New-GraphSecret.ps1. Defaults to BasePath\New-GraphSecret.ps1.

.PARAMETER SkipFirewall
  Do not create or update the firewall rule (manage the firewall yourself).

.PARAMETER StrictMode
  Locks strict mode on: adds --strict-mode to the service command line, so it stays on even if
  appsettings.json is later replaced (e.g. with the production copy). Use on test servers.

.PARAMETER ListMode
  Strict mode list mode: Allowlist (only listed recipients) or Blocklist (everyone except listed).

.PARAMETER AllowedRecipients
  Strict mode allowlist entries: addresses (user@example.org) or domains (@example.org).

.PARAMETER BlockedRecipients
  Strict mode blocklist entries. A blocked entry always wins, in either list mode.

.PARAMETER BlockedAction
  What happens to a blocked recipient: Drop (accept and discard), Reject (SMTP 550 at RCPT TO),
  or Redirect (deliver to -RedirectTo instead, with the original recipients noted in the body).

.PARAMETER RedirectTo
  Mailbox that receives redirected messages. Required when BlockedAction is Redirect.

.PARAMETER SubjectPrefix
  Text prepended to the subject of every message sent in strict mode, e.g. "[TEST] ".

  Any strict-mode parameter you pass is written to the StrictMode section of appsettings.json
  (and sets StrictMode.Enabled = true). Parameters you omit keep their current values.

.EXAMPLE
  .\Install-SmtpToGraphRelay.ps1 -BasePath "C:\SmtpToGraphRelay" -ServiceName "SMTP_Relay" -Verbose

.EXAMPLE
  # Reinstall the service binaries only; keep the existing secrets file.
  .\Install-SmtpToGraphRelay.ps1 -BasePath "C:\SmtpToGraphRelay" -SkipGraphSecret

.EXAMPLE
  # Test server: only example.org addresses may receive mail; everything else is dropped.
  .\Install-SmtpToGraphRelay.ps1 -BasePath "C:\SmtpToGraphRelay" -StrictMode `
    -AllowedRecipients '@example.org' -BlockedRecipients 'all@example.org' `
    -BlockedAction Drop -SubjectPrefix '[TEST] '

.EXAMPLE
  # Test server: send anything not on the allowlist to a QA mailbox instead.
  .\Install-SmtpToGraphRelay.ps1 -BasePath "C:\SmtpToGraphRelay" -StrictMode `
    -AllowedRecipients 'alice@example.org' -BlockedAction Redirect -RedirectTo 'qa@example.org'

.NOTES
  Requires administrative privileges. Compatible with Windows PowerShell 5.1 and PowerShell 7.
#>

[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param(
    [string]$BasePath = $PSScriptRoot,

    [ValidatePattern('^[A-Za-z0-9_\-]+$')]
    [string]$ServiceName = 'SMTP_Relay',

    [ValidateNotNullOrEmpty()]
    [string]$SettingsFileName = 'appsettings.json',

    [ValidateNotNullOrEmpty()]
    [string]$ServiceDisplayName = 'SMTP to Graph Relay',

    [ValidateNotNullOrEmpty()]
    [string]$ServiceDescription = 'Accepts SMTP from local applications and relays mail via Microsoft Graph.',

    [switch]$SkipGraphSecret,

    [string]$GraphSecretScriptPath,

    [switch]$SkipFirewall,

    # --- Strict mode ---
    [switch]$StrictMode,

    [ValidateSet('Allowlist', 'Blocklist')]
    [string]$ListMode,

    [string[]]$AllowedRecipients,

    [string[]]$BlockedRecipients,

    [ValidateSet('Drop', 'Reject', 'Redirect')]
    [string]$BlockedAction,

    [string]$RedirectTo,

    [string]$SubjectPrefix
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Well-known SIDs (locale independent)
$AdministratorsSid = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')
$SystemSid         = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')

# --- Helpers ---------------------------------------------------------------

function Assert-Admin {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Please run this script as Administrator.'
    }
}

function Resolve-UnderBase {
    param([string]$Path, [string]$Base)
    $expanded = [Environment]::ExpandEnvironmentVariables($Path)
    if ([System.IO.Path]::IsPathRooted($expanded)) { return [System.IO.Path]::GetFullPath($expanded) }
    return [System.IO.Path]::GetFullPath((Join-Path $Base $expanded))
}

function Read-RelaySettings {
    param([string]$SettingsPath, [string]$Base)

    if (-not (Test-Path -LiteralPath $SettingsPath)) {
        throw "Settings file not found: $SettingsPath"
    }
    try {
        $json = Get-Content -LiteralPath $SettingsPath -Raw | ConvertFrom-Json
    } catch {
        throw "Failed to parse ${SettingsPath}: $($_.Exception.Message)"
    }

    $port = 2525
    if ($json.PSObject.Properties['Relay'] -and $json.Relay.PSObject.Properties['Port'] -and $json.Relay.Port) {
        $port = [int]$json.Relay.Port
    } else {
        Write-Host "Relay.Port not set; using default $port."
    }

    $listenAddress = '127.0.0.1'
    if ($json.PSObject.Properties['Relay'] -and $json.Relay.PSObject.Properties['ListenAddress'] -and $json.Relay.ListenAddress) {
        $listenAddress = [string]$json.Relay.ListenAddress
    }

    # The service resolves relative paths against the folder containing the settings file (BasePath).
    $logPath = 'logs\relay-.log'
    try {
        $fileSink = @($json.Serilog.WriteTo | Where-Object { $_.Name -eq 'File' }) | Select-Object -First 1
        if ($fileSink -and $fileSink.Args.path) { $logPath = [string]$fileSink.Args.path }
    } catch { }
    $logsDir = Split-Path -Parent (Resolve-UnderBase -Path $logPath -Base $Base)

    $secretsPath = $null
    if ($json.PSObject.Properties['Secrets'] -and $json.Secrets.Path) {
        $secretsPath = Resolve-UnderBase -Path ([string]$json.Secrets.Path) -Base $Base
    }

    [pscustomobject]@{
        Port          = $port
        ListenAddress = $listenAddress
        LogsDir       = $logsDir
        SecretsPath   = $secretsPath
    }
}

function Set-StrictAcl {
    <#
      Replaces the ACL on a directory (or file) with: Administrators + SYSTEM FullControl,
      plus the given rights for the service identity. Inheritance from the parent is removed,
      so entries such as "Authenticated Users" inherited from C:\ no longer apply.
    #>
    [CmdletBinding(SupportsShouldProcess = $true)]
    param(
        [Parameter(Mandatory)] [string]$Path,
        [Parameter(Mandatory)] [System.Security.Principal.IdentityReference]$Identity,
        [Parameter(Mandatory)] [System.Security.AccessControl.FileSystemRights]$Rights
    )

    if (-not $PSCmdlet.ShouldProcess($Path, "Set strict ACL ($Rights for $Identity)")) { return }

    $isDir = (Get-Item -LiteralPath $Path) -is [System.IO.DirectoryInfo]
    if ($isDir) {
        $acl = New-Object System.Security.AccessControl.DirectorySecurity
        $inherit = [System.Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    } else {
        $acl = New-Object System.Security.AccessControl.FileSecurity
        $inherit = [System.Security.AccessControl.InheritanceFlags]::None
    }
    $prop  = [System.Security.AccessControl.PropagationFlags]::None
    $allow = [System.Security.AccessControl.AccessControlType]::Allow
    $full  = [System.Security.AccessControl.FileSystemRights]::FullControl

    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner($AdministratorsSid)
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($AdministratorsSid, $full, $inherit, $prop, $allow)))
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($SystemSid, $full, $inherit, $prop, $allow)))
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($Identity, $Rights, $inherit, $prop, $allow)))

    Set-Acl -LiteralPath $Path -AclObject $acl
}

function Get-ServiceStartFailure {
    <#
      Finds why the service stopped: the relay's own Event Log entry (source SmtpToGraphRelay),
      a .NET Runtime / Application Error crash entry, or the last errors in the relay log file.
    #>
    param([datetime]$Since, [string]$LogsDir)

    Start-Sleep -Seconds 2   # let the process finish writing
    $events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $Since.AddSeconds(-5); Level = 1, 2 } -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -in 'SmtpToGraphRelay', '.NET Runtime', 'Application Error' -and
                       ($_.ProviderName -eq 'SmtpToGraphRelay' -or $_.Message -match 'SmtpToGraphRelay') } |
        Sort-Object { $_.ProviderName -ne 'SmtpToGraphRelay' }, TimeCreated)
    if ($events.Count -gt 0) {
        return "Reason ($($events[0].ProviderName) event $($events[0].Id)):`n$($events[0].Message)"
    }

    $log = Get-ChildItem -LiteralPath $LogsDir -Filter '*.log' -ErrorAction SilentlyContinue |
        Where-Object { $_.LastWriteTime -ge $Since.AddSeconds(-5) } |
        Sort-Object LastWriteTime | Select-Object -Last 1
    if ($log) {
        $lines = @(Get-Content -LiteralPath $log.FullName -Tail 40 | Where-Object { $_ -match '\[(FTL|ERR|F|E)\]|Exception' })
        if ($lines.Count -gt 0) { return "From $($log.FullName):`n$($lines -join "`n")" }
    }

    return "No reason was recorded. Run the relay in a console to see the error:`n  & '$exePath' --config='$settingsPath'"
}

function Set-RelayFirewallRule {
    <#
      Blocks inbound TCP to the relay port from every remote address, on all profiles. Windows
      Firewall does not filter loopback, so local applications keep working. One rule per service:
      re-running the installer replaces it (e.g. after a port change).
    #>
    [CmdletBinding(SupportsShouldProcess = $true)]
    param([string]$Name, [int]$Port)

    $ruleName = "SmtpToGraphRelay-$Name-BlockRemote"
    if (-not $PSCmdlet.ShouldProcess($ruleName, "Block inbound TCP $Port from remote hosts")) { return }

    Get-NetFirewallRule -Name $ruleName -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    New-NetFirewallRule -Name $ruleName -DisplayName "SMTP Relay ($Name) - block remote TCP $Port" `
        -Description 'Created by Install-SmtpToGraphRelay.ps1. The relay is for local applications only.' `
        -Group 'SmtpToGraphRelay' -Direction Inbound -Protocol TCP -LocalPort $Port `
        -RemoteAddress Any -Action Block -Profile Any | Out-Null
    Write-Host "Firewall: blocked inbound TCP $Port from remote hosts (rule '$ruleName')."
}

function Resolve-ServiceIdentity {
    param([string]$Name)
    $account = New-Object System.Security.Principal.NTAccount('NT SERVICE', $Name)
    for ($i = 0; $i -lt 5; $i++) {
        try {
            return $account.Translate([System.Security.Principal.SecurityIdentifier])
        } catch {
            Start-Sleep -Seconds 1
        }
    }
    throw "Could not resolve 'NT SERVICE\$Name'. Ensure the service exists and 'sc.exe sidtype $Name unrestricted' succeeded."
}

function Invoke-Sc {
    param([string[]]$Arguments)
    $output = & sc.exe @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "sc.exe $($Arguments -join ' ') failed ($LASTEXITCODE): $output"
    }
}

function Install-RelayService {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param(
        [Parameter(Mandatory)] [string]$Name,
        [Parameter(Mandatory)] [string]$ExePath,
        [Parameter(Mandatory)] [string]$SettingsPath,
        [Parameter(Mandatory)] [string]$DisplayName,
        [Parameter(Mandatory)] [string]$Description,
        [string]$AdditionalArgs
    )

    if (-not (Test-Path -LiteralPath $ExePath)) {
        throw "Executable not found: $ExePath (publish the project into BasePath\bin first)."
    }
    if (-not $PSCmdlet.ShouldProcess($Name, 'Install Windows service')) { return }

    $binaryPathName = "`"$ExePath`" --config=`"$SettingsPath`""
    if ($AdditionalArgs) { $binaryPathName = "$binaryPathName $AdditionalArgs" }

    $existing = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($existing) {
        Write-Host "Service '$Name' exists. Stopping and deleting..."
        if ($existing.Status -ne 'Stopped') {
            Stop-Service -Name $Name -Force
            $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
        }
        Invoke-Sc @('delete', $Name)
        for ($i = 0; $i -lt 20 -and (Get-Service -Name $Name -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 500 }
    }

    New-Service -Name $Name -BinaryPathName $binaryPathName -DisplayName $DisplayName `
        -Description $Description -StartupType Automatic | Out-Null

    Invoke-Sc @('config', $Name, 'obj=', "NT SERVICE\$Name")
    Invoke-Sc @('sidtype', $Name, 'unrestricted')
    Invoke-Sc @('failure', $Name, 'reset=', '86400', 'actions=', 'restart/5000/restart/15000/none/30000')
    Write-Host "Installed service '$Name' running as NT SERVICE\$Name with restart-on-failure."
}

function Test-Listener {
    param([string]$Address, [int]$Port)
    if ($Address -eq '0.0.0.0') { $Address = '127.0.0.1' }
    if ($Address -eq '::') { $Address = '::1' }
    for ($i = 0; $i -lt 20; $i++) {
        $client = New-Object System.Net.Sockets.TcpClient
        try {
            $client.Connect($Address, $Port)
            # Speak just enough SMTP to end the session cleanly, so the relay doesn't log a dropped connection.
            $client.ReceiveTimeout = 5000
            $stream = $client.GetStream()
            $reader = New-Object System.IO.StreamReader($stream, [System.Text.Encoding]::ASCII)
            $writer = New-Object System.IO.StreamWriter($stream, [System.Text.Encoding]::ASCII)
            $writer.NewLine = "`r`n"; $writer.AutoFlush = $true
            $banner = $reader.ReadLine()
            $writer.WriteLine('QUIT')
            $null = $reader.ReadLine()
            if ($banner -notlike '220*') { Write-Warning "Port $Port answered, but not with an SMTP greeting: $banner" }
            return $true
        } catch {
            Start-Sleep -Milliseconds 500
        } finally {
            $client.Dispose()
        }
    }
    return $false
}

function Test-StrictModeEntry {
    param([string]$Value, [switch]$AddressOnly)
    $address = '^[^@\s]+@[^@\s]+\.[^@\s]+$'
    $domain  = '^@[^@\s]+\.[^@\s]+$'
    if ($AddressOnly) { return $Value -match $address }
    return ($Value -match $address) -or ($Value -match $domain)
}

function Set-JsonProperty {
    param([Parameter(Mandatory)] $Object, [Parameter(Mandatory)] [string]$Name, $Value)
    if ($Object.PSObject.Properties[$Name]) {
        $Object.$Name = $Value
    } else {
        $Object | Add-Member -NotePropertyName $Name -NotePropertyValue $Value
    }
}

function Update-StrictModeSettings {
    <#
      Writes the strict-mode parameters that were passed into appsettings.json and returns the
      effective StrictMode section. Parameters that were not passed keep their current values.
    #>
    [CmdletBinding(SupportsShouldProcess = $true)]
    param([Parameter(Mandatory)] [string]$SettingsPath, [Parameter(Mandatory)] [hashtable]$Bound, [switch]$Force)

    $json = Get-Content -LiteralPath $SettingsPath -Raw | ConvertFrom-Json
    if (-not $json.PSObject.Properties['StrictMode']) {
        $json | Add-Member -NotePropertyName StrictMode -NotePropertyValue ([pscustomobject]@{})
    }
    $strict = $json.StrictMode

    # Fill defaults for missing keys so the summary is complete.
    $defaults = [ordered]@{
        Enabled = $false; ListMode = 'Allowlist'; AllowedRecipients = @(); BlockedRecipients = @()
        BlockedAction = 'Drop'; RedirectTo = ''; SubjectPrefix = ''
    }
    foreach ($key in $defaults.Keys) {
        if (-not $strict.PSObject.Properties[$key]) { Set-JsonProperty $strict $key $defaults[$key] }
    }
    $originallyEnabled = [bool]$strict.Enabled

    $changed = $false
    foreach ($key in 'ListMode', 'BlockedAction', 'RedirectTo', 'SubjectPrefix') {
        if ($Bound.ContainsKey($key)) { Set-JsonProperty $strict $key ([string]$Bound[$key]); $changed = $true }
    }
    foreach ($key in 'AllowedRecipients', 'BlockedRecipients') {
        if ($Bound.ContainsKey($key)) {
            $entries = @($Bound[$key] | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
            foreach ($entry in $entries) {
                if (-not (Test-StrictModeEntry $entry)) {
                    throw "Invalid $key entry '$entry'. Use an address (user@example.org) or a domain (@example.org)."
                }
            }
            Set-JsonProperty $strict $key ([object[]]$entries)
            $changed = $true
        }
    }
    if ($changed -or $Force) {
        Set-JsonProperty $strict 'Enabled' $true
    }

    $isEnabled = [bool]$strict.Enabled -or $Force
    if ($isEnabled -and $strict.BlockedAction -eq 'Redirect' -and -not (Test-StrictModeEntry ([string]$strict.RedirectTo) -AddressOnly)) {
        throw 'BlockedAction is Redirect but RedirectTo is not a valid address. Pass -RedirectTo user@example.org.'
    }

    if ($changed -or ($Force -and -not $originallyEnabled)) {
        if ($PSCmdlet.ShouldProcess($SettingsPath, 'Write StrictMode settings')) {
            $json | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $SettingsPath -Encoding UTF8
            Write-Host 'Updated the StrictMode section of appsettings.json.'
        }
    }

    [pscustomobject]@{
        Enabled           = $isEnabled
        Locked            = [bool]$Force
        ListMode          = [string]$strict.ListMode
        AllowedRecipients = @($strict.AllowedRecipients)
        BlockedRecipients = @($strict.BlockedRecipients)
        BlockedAction     = [string]$strict.BlockedAction
        RedirectTo        = [string]$strict.RedirectTo
        SubjectPrefix     = [string]$strict.SubjectPrefix
    }
}

function Write-StrictModeSummary {
    param($Strict)
    if (-not $Strict.Enabled) { return }

    Write-Host ''
    Write-Host '!!!!!!!!!!!!!!!!!!!!!!!!!!!! STRICT MODE !!!!!!!!!!!!!!!!!!!!!!!!!!!!' -ForegroundColor Magenta
    if ($Strict.Locked) {
        Write-Host '  Locked on: --strict-mode is in the service command line (config cannot turn it off).'
    } else {
        Write-Host '  Enabled by appsettings.json only. Re-run with -StrictMode to lock it on.' -ForegroundColor Yellow
    }
    Write-Host "  List mode:      $($Strict.ListMode)"
    Write-Host "  Allowed:        $(if ($Strict.AllowedRecipients.Count) { $Strict.AllowedRecipients -join ', ' } else { '(none)' })"
    Write-Host "  Blocked:        $(if ($Strict.BlockedRecipients.Count) { $Strict.BlockedRecipients -join ', ' } else { '(none)' })"
    Write-Host "  Blocked action: $($Strict.BlockedAction)$(if ($Strict.BlockedAction -eq 'Redirect') { " -> $($Strict.RedirectTo)" })"
    if ($Strict.SubjectPrefix) { Write-Host "  Subject prefix: '$($Strict.SubjectPrefix)'" }
    if ($Strict.ListMode -eq 'Allowlist' -and $Strict.AllowedRecipients.Count -eq 0) {
        Write-Host '  WARNING: the allowlist is empty - EVERY recipient will be blocked.' -ForegroundColor Red
    }
    Write-Host '!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!' -ForegroundColor Magenta
}

function Write-PostInstallInstructions {
    param([string]$Name, [int]$Port, [string]$ListenAddress, [string]$LogsDir)

    Write-Host ''
    Write-Host "Installed '$Name'. Applications send to ${ListenAddress}:$Port (no auth, no TLS). Logs: $LogsDir" -ForegroundColor Green
}

# --- Main ------------------------------------------------------------------

try {
    Assert-Admin

    $BasePath     = [System.IO.Path]::GetFullPath($BasePath)
    $settingsPath = Join-Path $BasePath $SettingsFileName
    $binDir       = Join-Path $BasePath 'bin'
    $exePath      = Join-Path $binDir 'SmtpToGraphRelay.exe'
    if (-not $GraphSecretScriptPath)   { $GraphSecretScriptPath   = Join-Path $BasePath 'New-GraphSecret.ps1' }

    $settings = Read-RelaySettings -SettingsPath $settingsPath -Base $BasePath

    # Strict mode: validate and write any strict-mode parameters before touching the service.
    $strictKeys = 'ListMode', 'AllowedRecipients', 'BlockedRecipients', 'BlockedAction', 'RedirectTo', 'SubjectPrefix'
    $strictBound = @{}
    foreach ($key in $strictKeys) { if ($PSBoundParameters.ContainsKey($key)) { $strictBound[$key] = $PSBoundParameters[$key] } }
    $strict = Update-StrictModeSettings -SettingsPath $settingsPath -Bound $strictBound -Force:$StrictMode

    $version = $null
    if (Test-Path -LiteralPath $exePath) { $version = (Get-Item -LiteralPath $exePath).VersionInfo.ProductVersion }
    $description = $ServiceDescription
    if ($version) { $description = "$description v$version" }
    if ($strict.Enabled) { $description = "$description [STRICT MODE]" }
    $serviceArgs = $null
    if ($StrictMode) { $serviceArgs = '--strict-mode' }

    Write-Host 'Using configuration:'
    Write-Host "  Version:      $(if ($version) { $version } else { '(exe not found)' })"
    Write-Host "  Strict mode:  $(if ($strict.Enabled) { "ON ($($strict.ListMode), $($strict.BlockedAction))$(if ($StrictMode) { ', locked' })" } else { 'off' })"
    Write-Host "  BasePath:     $BasePath"
    Write-Host "  ServiceName:  $ServiceName (runs as NT SERVICE\$ServiceName)"
    Write-Host "  Listen:       $($settings.ListenAddress):$($settings.Port)"
    Write-Host "  ExePath:      $exePath"
    Write-Host "  LogsDir:      $($settings.LogsDir)"
    Write-Host "  SecretsPath:  $($settings.SecretsPath)"
    Write-Host "  SettingsPath: $settingsPath"

    # --- .NET runtime ---
    $hasRuntime = $false
    if (Get-Command dotnet -ErrorAction SilentlyContinue) {
        $hasRuntime = [bool](& dotnet --list-runtimes 2>$null | Where-Object { $_ -match '^Microsoft\.NETCore\.App 10\.' })
    }
    if ($hasRuntime) {
        Write-Host '.NET 10 runtime found.'
    } else {
        Write-Warning ('The .NET 10 runtime was not found. The service will not start until it is installed. ' +
            'Download it from https://dotnet.microsoft.com/download/dotnet/10.0')
    }

    # --- Service ---
    Install-RelayService -Name $ServiceName -ExePath $exePath -SettingsPath $settingsPath `
        -DisplayName $ServiceDisplayName -Description $description -AdditionalArgs $serviceArgs

    $serviceSid = Resolve-ServiceIdentity -Name $ServiceName

    # --- ACLs (before secrets, so resetting BasePath never weakens the secrets folder) ---
    New-Item -ItemType Directory -Force -Path $settings.LogsDir | Out-Null

    # Make every existing child inherit again, then lock down the roots explicitly.
    & icacls.exe $BasePath /reset /T /C /Q | Out-Null

    $read    = [System.Security.AccessControl.FileSystemRights]::Read
    $readExe = [System.Security.AccessControl.FileSystemRights]::ReadAndExecute
    $modify  = [System.Security.AccessControl.FileSystemRights]::Modify

    # ReadAndExecute, not Read: the service makes BasePath its working directory, which needs Traverse.
    Set-StrictAcl -Path $BasePath          -Identity $serviceSid -Rights $readExe
    Set-StrictAcl -Path $binDir            -Identity $serviceSid -Rights $readExe
    Set-StrictAcl -Path $settings.LogsDir  -Identity $serviceSid -Rights $modify
    Set-StrictAcl -Path $settingsPath      -Identity $serviceSid -Rights $read
    Write-Host 'Applied strict ACLs to BasePath, bin, logs and settings file.'

    # --- Graph secret ---
    if (-not $SkipGraphSecret) {
        if (-not (Test-Path -LiteralPath $GraphSecretScriptPath)) {
            throw "New-GraphSecret.ps1 not found at '$GraphSecretScriptPath'. Use -SkipGraphSecret if the secrets file already exists."
        }
        Write-Host 'Creating DPAPI-protected Graph credentials via New-GraphSecret.ps1...'
        & $GraphSecretScriptPath -ServiceName $ServiceName -AppSettingsPath $settingsPath
    } else {
        Write-Host 'Skipping Graph secret creation (-SkipGraphSecret).'
        if ($settings.SecretsPath -and -not (Test-Path -LiteralPath $settings.SecretsPath)) {
            Write-Warning "Secrets file not found at '$($settings.SecretsPath)'. The service will fail to start until it exists."
        }
    }

    # --- Firewall ---
    if (-not $SkipFirewall) {
        Set-RelayFirewallRule -Name $ServiceName -Port $settings.Port
    } else {
        Write-Host 'Skipping firewall rule (-SkipFirewall).'
    }

    # --- Event Log source, so the relay can record why it stopped (only an admin can create it) ---
    if (-not [System.Diagnostics.EventLog]::SourceExists('SmtpToGraphRelay')) {
        [System.Diagnostics.EventLog]::CreateEventSource('SmtpToGraphRelay', 'Application')
    }

    # --- Start ---
    if ($PSCmdlet.ShouldProcess($ServiceName, 'Start service')) {
        $startedAt = Get-Date
        try {
            Start-Service -Name $ServiceName -ErrorAction Stop
            (Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
        } catch {
            $reason = Get-ServiceStartFailure -Since $startedAt -LogsDir $settings.LogsDir
            throw "Service '$ServiceName' did not start.`n$reason"
        }
        Write-Host "Service '$ServiceName' started."

        if (Test-Listener -Address $settings.ListenAddress -Port $settings.Port) {
            Write-Host "Listener is accepting connections on $($settings.ListenAddress):$($settings.Port)."
        } else {
            Write-Warning "Service is running but nothing answered on $($settings.ListenAddress):$($settings.Port). Check the logs in $($settings.LogsDir)."
        }
    }

    Write-StrictModeSummary -Strict $strict
    Write-PostInstallInstructions -Name $ServiceName -Port $settings.Port -ListenAddress $settings.ListenAddress -LogsDir $settings.LogsDir
} catch {
    Write-Error $_.Exception.Message
    exit 1
}
