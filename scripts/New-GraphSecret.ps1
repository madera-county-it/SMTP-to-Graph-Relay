<#
.SYNOPSIS
    Protects Microsoft Graph app-registration credentials (Tenant ID, Client ID, Client Secret)
    with Windows DPAPI and stores them in a file only the relay service can read.

.DESCRIPTION
    Reads the Secrets section of appsettings.json, prompts for the credentials, encrypts each
    value with DPAPI (LocalMachine or CurrentUser scope), writes the JSON file to Secrets.Path,
    and applies explicit ACLs to the file and its folder:
      - BUILTIN\Administrators:   FullControl
      - NT AUTHORITY\SYSTEM:      FullControl
      - NT SERVICE\<ServiceName>: Read

    LocalMachine DPAPI can be decrypted by any process on this machine, so the file ACL is what
    keeps other local accounts away from the secret. Use LocalMachine for the service: CurrentUser
    would bind the secret to the administrator running this script, not to the service account.

.PARAMETER ServiceName
    The Windows service name. The service identity NT SERVICE\<ServiceName> must already exist.

.PARAMETER AppSettingsPath
    Path to appsettings.json containing:
    {
      "Secrets": {
        "Scope": "LocalMachine",
        "Path": "%ProgramData%\\SmtpToGraphRelay\\secrets\\graph-secrets.dpapi.json"
      }
    }
    Environment variables in Secrets.Path are expanded; a relative path is resolved against the
    folder containing appsettings.json.

.EXAMPLE
    .\New-GraphSecret.ps1 -ServiceName 'SMTP_Relay' -AppSettingsPath 'C:\SmtpToGraphRelay\appsettings.json'

.NOTES
    Requires administrative rights. Supports -WhatIf and -Confirm.
#>

[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[A-Za-z0-9_\-]+$')]
    [string]$ServiceName,

    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$AppSettingsPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Read-PlainTextSecret {
    param([Parameter(Mandatory = $true)] [string]$Prompt)
    $secure = Read-Host -AsSecureString -Prompt $Prompt
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try {
        [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
    } finally {
        if ($bstr -ne [IntPtr]::Zero) { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
    }
}

function Protect-Text {
    param(
        [Parameter(Mandatory = $true)] [string]$Text,
        [Parameter(Mandatory = $true)] [ValidateSet('LocalMachine', 'CurrentUser')] [string]$Scope
    )
    Add-Type -AssemblyName System.Security
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($Text)
    try {
        $protected = [System.Security.Cryptography.ProtectedData]::Protect(
            $bytes, $null, [System.Security.Cryptography.DataProtectionScope]::$Scope)
        [Convert]::ToBase64String($protected)
    } finally {
        [Array]::Clear($bytes, 0, $bytes.Length)
    }
}

function New-StrictAcl {
    param(
        [Parameter(Mandatory = $true)] [bool]$IsDirectory,
        [Parameter(Mandatory = $true)] [System.Security.Principal.IdentityReference]$Reader
    )
    $admins = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')
    $system = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')

    if ($IsDirectory) {
        $acl = New-Object System.Security.AccessControl.DirectorySecurity
        $inherit = [System.Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    } else {
        $acl = New-Object System.Security.AccessControl.FileSecurity
        $inherit = [System.Security.AccessControl.InheritanceFlags]::None
    }
    $prop  = [System.Security.AccessControl.PropagationFlags]::None
    $allow = [System.Security.AccessControl.AccessControlType]::Allow
    $full  = [System.Security.AccessControl.FileSystemRights]::FullControl
    $read  = [System.Security.AccessControl.FileSystemRights]::Read

    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner($admins)
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($admins, $full, $inherit, $prop, $allow)))
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($system, $full, $inherit, $prop, $allow)))
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($Reader, $read, $inherit, $prop, $allow)))
    return $acl
}

if (-not (Test-Path -LiteralPath $AppSettingsPath)) {
    throw "appsettings.json not found at '$AppSettingsPath'."
}
$AppSettingsPath = (Resolve-Path -LiteralPath $AppSettingsPath).Path
$json = Get-Content -LiteralPath $AppSettingsPath -Raw | ConvertFrom-Json

if (-not $json.PSObject.Properties['Secrets']) {
    throw 'Secrets section missing in appsettings.json. Expected: { "Secrets": { "Scope": "LocalMachine", "Path": "<full-path>.json" } }'
}
$secretsConfig = $json.Secrets

# Scope
$Scope = 'LocalMachine'
if ($secretsConfig.PSObject.Properties['Scope'] -and $secretsConfig.Scope) { $Scope = [string]$secretsConfig.Scope }
if (@('LocalMachine', 'CurrentUser') -notcontains $Scope) {
    throw "Invalid Secrets.Scope '$Scope'. Valid values: LocalMachine, CurrentUser."
}
if ($Scope -eq 'CurrentUser') {
    Write-Warning ("Secrets.Scope is CurrentUser: the values will only be decryptable by '$env:USERDOMAIN\$env:USERNAME', " +
                   "not by NT SERVICE\$ServiceName. Use LocalMachine for the Windows service.")
}

# Path (expand %VAR%, resolve relative to the settings file)
$SecretsPath = Join-Path $env:ProgramData 'SmtpToGraphRelay\secrets\graph-secrets.dpapi.json'
if ($secretsConfig.PSObject.Properties['Path'] -and $secretsConfig.Path) {
    $SecretsPath = [Environment]::ExpandEnvironmentVariables([string]$secretsConfig.Path)
    if (-not [System.IO.Path]::IsPathRooted($SecretsPath)) {
        $SecretsPath = Join-Path (Split-Path -Parent $AppSettingsPath) $SecretsPath
    }
}
$SecretsPath = [System.IO.Path]::GetFullPath($SecretsPath)
$OutputDir = Split-Path -Parent $SecretsPath

# Service identity must exist
try {
    $serviceSid = (New-Object System.Security.Principal.NTAccount('NT SERVICE', $ServiceName)).Translate(
        [System.Security.Principal.SecurityIdentifier])
} catch {
    throw "Service identity 'NT SERVICE\$ServiceName' not found. Install the service first (and run 'sc.exe sidtype $ServiceName unrestricted')."
}

# Prompt
$tenantId     = (Read-Host -Prompt 'Enter Tenant ID (GUID)').Trim()
$clientId     = (Read-Host -Prompt 'Enter Client ID (Application (client) ID, GUID)').Trim()
$clientSecret = Read-PlainTextSecret -Prompt 'Enter Client Secret'

if (-not $tenantId -or -not $clientId -or -not $clientSecret) {
    throw 'All values (Tenant ID, Client ID, Client Secret) are required.'
}
$guid = [Guid]::Empty
if (-not [Guid]::TryParse($tenantId, [ref]$guid)) { Write-Warning "Tenant ID '$tenantId' is not a GUID; continuing (a verified domain also works)." }
if (-not [Guid]::TryParse($clientId, [ref]$guid)) { throw "Client ID '$clientId' is not a GUID." }

try {
    $data = [ordered]@{
        formatVersion = 1
        scope         = $Scope
        createdUtc    = (Get-Date).ToUniversalTime().ToString('o')
        values        = [ordered]@{
            tenantId     = Protect-Text -Text $tenantId     -Scope $Scope
            clientId     = Protect-Text -Text $clientId     -Scope $Scope
            clientSecret = Protect-Text -Text $clientSecret -Scope $Scope
        }
    }
} finally {
    Remove-Variable clientSecret -ErrorAction SilentlyContinue
}
$jsonOut = $data | ConvertTo-Json -Depth 4

if ($PSCmdlet.ShouldProcess($SecretsPath, 'Write DPAPI-protected credentials and set ACLs')) {
    # Lock the folder first so the file is never readable by others, even briefly.
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
    Set-Acl -LiteralPath $OutputDir -AclObject (New-StrictAcl -IsDirectory $true -Reader $serviceSid)

    $temp = "$SecretsPath.tmp"
    [System.IO.File]::WriteAllText($temp, $jsonOut, (New-Object System.Text.UTF8Encoding($false)))
    Move-Item -LiteralPath $temp -Destination $SecretsPath -Force
    Set-Acl -LiteralPath $SecretsPath -AclObject (New-StrictAcl -IsDirectory $false -Reader $serviceSid)

    Write-Host "DPAPI-protected Graph credentials written to: $SecretsPath"
    Write-Host "Scope: $Scope | ACL: Administrators, SYSTEM (Full), NT SERVICE\$ServiceName (Read)"
}
