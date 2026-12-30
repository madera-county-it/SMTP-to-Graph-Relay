# SmtpToGraphRelay

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Platform: Windows](https://img.shields.io/badge/platform-Windows%20x64-0078D4?logo=windows&logoColor=white)](#prerequisites)
[![Microsoft Graph](https://img.shields.io/badge/Microsoft%20Graph-sendMail-0078D4?logo=microsoft&logoColor=white)](https://learn.microsoft.com/graph/api/user-sendmail)
[![CI](https://github.com/madera-county-it/SMTP-to-Graph-Relay/actions/workflows/ci.yml/badge.svg)](https://github.com/madera-county-it/SMTP-to-Graph-Relay/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/madera-county-it/SMTP-to-Graph-Relay)](https://github.com/madera-county-it/SMTP-to-Graph-Relay/releases)
[![License: MIT](https://img.shields.io/badge/license-MIT-green)](LICENSE)
[![SemVer](https://img.shields.io/badge/versioning-SemVer-blue)](#versioning)

A Windows service that accepts SMTP from applications on the same machine and sends the mail through Microsoft Graph as one configured mailbox. Applications that only speak SMTP can then send mail through Exchange Online without SMTP AUTH or a connector.

```mermaid
flowchart LR
    app["App"] -->|SMTP| listener["127.0.0.1:2525"]
    listener --> relay["SmtpToGraphRelay<br/>(NT SERVICE\SMTP_Relay)"]
    relay -->|"HTTPS (Graph sendMail)"| exchange["Exchange Online"]
```

## Contents

- [How it works](#how-it-works)
- [Security model](#security-model)
- [Prerequisites](#prerequisites)
- [Build and publish](#build-and-publish)
- [Deployment layout](#deployment-layout)
- [Installation](#installation)
- [Configuration (`appsettings.json`)](#configuration-appsettingsjson)
- [Strict mode](#strict-mode)
- [Updating](#updating)
- [Rotating the client secret](#rotating-the-client-secret)
- [Logging](#logging)
- [Troubleshooting](#troubleshooting)
- [Development](#development)
- [Versioning](#versioning)
- [Maintenance (NuGet updates)](#maintenance-nuget-updates)
- [Future work](#future-work)
- [Reporting security issues](#reporting-security-issues)
- [License](#license)

## How it works

- **SMTP listener** ([`SmtpServer`](https://github.com/cosullivan/SmtpServer)) binds to `Relay:ListenAddress` (default `127.0.0.1`) on `Relay:Port`. It advertises and enforces a maximum message size.
- **Recipients come from the SMTP envelope.** Header To/Cc addresses that are also envelope recipients stay as To/Cc. Envelope-only addresses, which is how Bcc arrives, are sent as Bcc. Addresses that appear only in a header are ignored.
- **Message conversion** ([MimeKit](https://github.com/jstedfast/MimeKit)): the HTML or text body, attachments, inline (`cid:`) images, attached `.eml` messages, Importance / X-Priority, and the original From kept as Reply-To.
- **Graph send** runs as `Graph:SenderUserPrincipalName` using an app registration (client-credentials flow). The credentials are read at startup from a DPAPI-protected file.
- **SMTP replies:** `250` on success. `451` for temporary problems (Graph throttling or outage, network, credentials), so the sending application retries. `552` if the message is too large. `554` for permanent rejections.

## Security model

| Control | Detail |
|---|---|
| Network exposure | Listens on loopback only by default. There is **no SMTP authentication or TLS**, so anyone who can connect can send mail as the sender mailbox. Do not change `ListenAddress` to a routable address until IP allowlisting and SMTP AUTH are added (see [Future work](#future-work)). |
| Firewall | The installer blocks the relay port for remote hosts, as defense in depth (see [Firewall](#3-firewall)). |
| Service identity | Runs as the virtual account `NT SERVICE\<ServiceName>`, with no password and no interactive logon. |
| Secrets | Tenant ID, client ID and client secret are DPAPI-encrypted (`LocalMachine` scope) in `Secrets:Path`. **LocalMachine DPAPI can be decrypted by any process on the machine.** The file ACL (Administrators/SYSTEM full, service read-only) is what protects the secret. |
| Filesystem | The installer replaces inherited ACLs with explicit ones. Administrators/SYSTEM get full control everywhere. The service gets Read on the base folder and settings, Read & Execute on `bin`, and Modify on `logs`. No access for Users or Authenticated Users. |
| Graph permission scope | The `Mail.Send` application permission lets the app send as **any** mailbox in the tenant unless you restrict it. Scope it to the sender mailbox with [Exchange RBAC for Applications](https://learn.microsoft.com/exchange/permissions-exo/application-rbac), or the older Application Access Policy. |
| Strict mode | On test servers, limits who can receive mail through allow/block lists (see [Strict mode](#strict-mode)). If the installer locks it on, replacing `appsettings.json` can't turn it off. |
| `--dev` | Lets the service read cleartext secrets. It only works in **Debug** builds; Release builds ignore it. |

## Prerequisites

- Windows Server 2019+ / Windows 10+ and administrator rights.
- **.NET 10 Runtime, x64** (`Microsoft.NETCore.App` 10.x). The relay is published framework-dependent for `win-x64`, so this is the only runtime it needs. The ASP.NET Core Runtime, the Desktop Runtime, the Hosting Bundle and the SDK are **not** required. The NuGet packages it uses (Azure.Identity, Microsoft.Extensions.Hosting, and so on) ship in `bin\`, so nothing else has to be installed.

  Install it before running the installer, by any one of these:
  - the **.NET Runtime 10.x – Windows x64** installer from the [.NET 10 download page](https://dotnet.microsoft.com/download/dotnet/10.0);
  - Microsoft's `dotnet-install.ps1` script: `.\dotnet-install.ps1 -Runtime dotnet -Channel 10.0 -Architecture x64 -InstallDir "$env:ProgramFiles\dotnet"`;
  - winget: `winget install Microsoft.DotNet.Runtime.10`.

  Check it with `dotnet --list-runtimes`: you should see a `Microsoft.NETCore.App 10.x` line. The installer runs the same check and warns if the runtime is missing.
- An Entra ID app registration with:
  - **`Mail.Send`** (Application) with admin consent, scoped to the sender mailbox (see above).
  - **`Mail.ReadWrite`** (Application) as well, *only* if you set `Graph:EnableLargeMessageUpload` to `true`.
  - A client secret. Record its expiry date: the relay starts returning `451` once it expires.
- A licensed mailbox for `Graph:SenderUserPrincipalName`.

## Build and publish

```powershell
dotnet test
dotnet publish src\SmtpToGraphRelay -c Release -p:PublishProfile=FolderProfile
# output: src\SmtpToGraphRelay\bin\Publish\
```

### Release package

```powershell
.\scripts\Build-Release.ps1                    # -SkipTests, -IncludeSymbols
# output: artifacts\SmtpToGraphRelay-<version>.zip (+ .sha256)
```

The script runs the tests, publishes, and zips a `SmtpToGraphRelay\` folder already in the deployment layout below, with `bin\` and the scripts in place. It takes the version from `Directory.Build.props`. Extract the zip to `C:\` to get `C:\SmtpToGraphRelay\`.

## Deployment layout

```
C:\SmtpToGraphRelay\
  appsettings.json
  New-GraphSecret.ps1            (from scripts\)
  Install-SmtpToGraphRelay.ps1   (from scripts\)
  Update-SmtpToGraphRelay.ps1    (from scripts\)
  bin\                           (publish output, incl. SmtpToGraphRelay.exe)
  logs\                          (created by the installer)
```

## Installation

### 1. Pre-install checklist

- [ ] Azure App registration created, `Mail.Send` consented and scoped to the sender mailbox, client secret at hand.
- [ ] Files copied into the layout above; `appsettings.json` edited (sender UPN, port; see [Configuration](#configuration-appsettingsjson)).

### 2. Run the installer (as Administrator)

```powershell
cd C:\SmtpToGraphRelay
.\Install-SmtpToGraphRelay.ps1 -BasePath C:\SmtpToGraphRelay -ServiceName SMTP_Relay -Verbose
```

The installer:
1. Reads `appsettings.json` from `-BasePath`, and writes any strict-mode parameters into it.
2. Checks that the .NET 10 runtime is installed, and warns with the download link if not.
3. Creates the service `SMTP_Relay`. It runs as `NT SERVICE\SMTP_Relay`, starts automatically, gets a service SID, and restarts on failure. An existing service with the same name is replaced. The description shows the version, plus `[STRICT MODE]` when strict mode is on.
4. Applies the strict ACLs described above to the base folder, `bin`, `logs`, and `appsettings.json`.
5. Runs `New-GraphSecret.ps1`, which prompts for the tenant ID, client ID and client secret (skip with `-SkipGraphSecret` if the file already exists).
6. Adds a Windows Firewall rule that blocks inbound TCP to the relay port from other machines (skip with `-SkipFirewall`; see [Firewall](#3-firewall)).
7. Starts the service and checks that the port answers. If it doesn't start, prints the reason from the Event Log or the relay log.
8. Prints the strict-mode summary and where applications should connect.

| Parameter | Default | Purpose |
|---|---|---|
| `-BasePath` | (required) | Deployment root. |
| `-ServiceName` | `SMTP_Relay` | Service name and virtual account name. |
| `-SettingsFileName` | `appsettings.json` | Settings file inside BasePath. |
| `-ServiceDisplayName` / `-ServiceDescription` | | Shown in services.msc. |
| `-SkipGraphSecret` | | Don't (re)create the secrets file. |
| `-SkipFirewall` | | Don't create or update the firewall rule. |
| `-GraphSecretScriptPath` | `BasePath\New-GraphSecret.ps1` | Script location. |
| `-StrictMode` | | Lock strict mode on (adds `--strict-mode` to the service command line). |
| `-ListMode` / `-AllowedRecipients` / `-BlockedRecipients` / `-BlockedAction` / `-RedirectTo` / `-SubjectPrefix` | (unchanged) | Written to `StrictMode` in `appsettings.json`; passing any of them sets `Enabled=true`. |

### 3. Firewall

The installer creates one inbound **block** rule per service: TCP on the relay port, any remote address, all profiles. It's named `SmtpToGraphRelay-<ServiceName>-BlockRemote` and is in the `SmtpToGraphRelay` group. Running the installer again replaces it, so a port change is picked up. The relay already listens on loopback only; the rule is a backstop in case `ListenAddress` is changed by mistake. Windows Firewall doesn't filter loopback traffic, so local applications keep working.

To check it, run this from **another** machine; it should fail:

```powershell
Test-NetConnection <relay-host> -Port 2525
```

Use `-SkipFirewall` if the firewall is managed elsewhere (for example by Group Policy). To remove the rule: `Remove-NetFirewallRule -Name SmtpToGraphRelay-SMTP_Relay-BlockRemote`.

### 4. Point the application at the relay

SMTP host `127.0.0.1`, port `2525`, with no authentication and no TLS. Any From address is accepted; mail is sent as the sender mailbox.

## Configuration (`appsettings.json`)

```json
{
  "Relay": {
    "ListenAddress": "127.0.0.1",
    "Port": 2525,
    "MaxMessageSizeMb": 3,
    "PreserveOriginalFromAsReplyTo": true
  },
  "Graph": {
    "SenderUserPrincipalName": "test@example.com",
    "SaveToSentItems": false,
    "EnableLargeMessageUpload": false
  },
  "StrictMode": {
    "Enabled": false,
    "ListMode": "Allowlist",
    "AllowedRecipients": [],
    "BlockedRecipients": [],
    "BlockedAction": "Drop",
    "RedirectTo": "",
    "SubjectPrefix": ""
  },
  "Secrets": {
    "Scope": "LocalMachine",
    "Path": "%ProgramData%\\SmtpToGraphRelay\\secrets\\graph-secrets.dpapi.json"
  },
  "Serilog": { "...": "see the file in src/SmtpToGraphRelay" }
}
```

| Key | Default | Notes |
|---|---|---|
| `Relay:ListenAddress` | `127.0.0.1` | IP address to bind to. A warning is logged if it isn't loopback. |
| `Relay:Port` | `2525` | 1–65535. |
| `Relay:MaxMessageSizeMb` | `3` | Graph's `sendMail` accepts about 4 MB per request (attachments are base64-encoded), so while `EnableLargeMessageUpload` is `false` the effective limit is capped at about 3.3 MB and a warning is logged if you set more. |
| `Relay:PreserveOriginalFromAsReplyTo` | `true` | Mail is always sent *as* the sender mailbox; replies go to the original From. |
| `Graph:SenderUserPrincipalName` | (required) | Mailbox the mail is sent as. |
| `Graph:SaveToSentItems` | `true` | Ignored on the large-message path, which always saves to Sent Items. |
| `Graph:EnableLargeMessageUpload` | `false` | Sends large messages as a draft with chunked attachment uploads, then sends the draft (up to 150 MB). Needs `Mail.ReadWrite`. |
| `StrictMode:*` | off | See [Strict mode](#strict-mode). |
| `Secrets:Scope` | `LocalMachine` | Must match the scope the file was written with. Use `LocalMachine` for the service. |
| `Secrets:Path` | `%ProgramData%\SmtpToGraphRelay\secrets\graph-secrets.dpapi.json` | `%VAR%` values are expanded. |

Notes:
- **Relative paths** (such as the Serilog `logs/relay-.log`) are resolved against the folder that contains the config file, not the service's working directory.
- **Environment overrides:** any setting can be overridden with an environment variable prefixed `SMTPRELAY_`, using `__` as the separator. For example, `SMTPRELAY_Relay__Port=2526`.
- **Startup validation:** invalid settings (bad port or IP, missing UPN, wrong scope, bad strict-mode entry) stop the service at startup with a clear log entry.

## Strict mode

Strict mode controls who the relay is allowed to deliver to. Use it on test servers so that test data can't reach real people, even if someone forgets to change a setting.

| Key | Default | Notes |
|---|---|---|
| `Enabled` | `false` | Can also be forced on with the `--strict-mode` command-line flag (see below). |
| `ListMode` | `Allowlist` | `Allowlist`: only matching recipients get mail. `Blocklist`: everyone except matching recipients gets mail. |
| `AllowedRecipients` | `[]` | Used in Allowlist mode. **An empty allowlist blocks everyone.** |
| `BlockedRecipients` | `[]` | Always blocked, in **either** mode. In Allowlist mode this lets you allow a domain but block a few addresses in it. |
| `BlockedAction` | `Drop` | What happens to a blocked recipient (see the next table). |
| `RedirectTo` | | Required for `Redirect`. Exempt from the lists. |
| `SubjectPrefix` | | Added to every subject while strict mode is on. `"[TEST] "` is a good choice for test servers. |

List entries are exact addresses (`alice@example.org`) or whole domains (`@example.org`). Matching is case-insensitive. A domain entry doesn't match subdomains.

| `BlockedAction` | What the sending app sees | What happens |
|---|---|---|
| `Drop` | `250 OK` | Blocked recipients are removed and logged. If no recipients are left, the message is discarded. |
| `Reject` | `550 mailbox unavailable` for that recipient at `RCPT TO` | The app gets a per-recipient rejection. Allowed recipients on the same message still receive it. |
| `Redirect` | `250 OK` | Blocked recipients are replaced with `RedirectTo`. A banner at the top of the body lists where the message would have gone. |

**Lock it on for test servers.** Install with `-StrictMode`. That adds `--strict-mode` to the service's command line, which overrides both `appsettings.json` and environment variables. If someone later copies the production `appsettings.json` onto the test server, strict mode stays on. Prod configs have no lists, so the defaults (Allowlist, empty list) apply and every recipient is blocked.

```powershell
# example.org addresses only, minus the all-staff list; everything else is dropped
.\Install-SmtpToGraphRelay.ps1 -BasePath C:\SmtpToGraphRelay -StrictMode `
  -AllowedRecipients '@example.org' -BlockedRecipients 'all@example.org' `
  -BlockedAction Drop -SubjectPrefix '[TEST] '

# Send anything not on the allowlist to a QA mailbox instead
.\Install-SmtpToGraphRelay.ps1 -BasePath C:\SmtpToGraphRelay -StrictMode `
  -AllowedRecipients 'alice@example.org' -BlockedAction Redirect -RedirectTo 'qa@example.org'
```

The installer writes the strict-mode parameters you pass into `appsettings.json` and leaves the ones you omit unchanged. When strict mode is on, the service logs a `STRICT MODE` warning at startup, and services.msc shows `[STRICT MODE]` in the description.

## Updating

Download the new `SmtpToGraphRelay-<version>.zip` (and its `.sha256`) to your Downloads folder, then as Administrator:

```powershell
C:\SmtpToGraphRelay\Update-SmtpToGraphRelay.ps1                              # default instance (SMTP_Relay)
C:\SmtpToGraphRelay\Test\Update-SmtpToGraphRelay.ps1 -ServiceName SMTP_Relay_Test   # second instance
```

It takes the newest zip in Downloads (or `-PackagePath`), checks the SHA256, finds the base folder from the service, stops the service, and replaces `bin\` and the scripts. The old `bin\` is kept as `bin.previous\`. `appsettings.json`, the secrets, logs, strict mode and the firewall rule are left alone; the packaged settings file is saved as `appsettings.json.new` so you can compare it for new settings. If the new version doesn't start, it restores `bin.previous\`, starts the old version and shows the reason. Use `-WhatIf` to see what it would do.

**.NET runtime:** Installing and updating the .NET 10 runtime is up to the server admin; the relay's scripts don't touch it. After the runtime is updated, restart the service so the relay loads the new version.

## Rotating the client secret

1. Create a new secret on the app registration.
2. As Administrator: `.\New-GraphSecret.ps1 -ServiceName SMTP_Relay -AppSettingsPath C:\SmtpToGraphRelay\appsettings.json`
3. `Restart-Service SMTP_Relay`, then send a test message.
4. Delete the old secret from the app registration.

## Logging

Logs go to `BasePath\logs\relay-YYYYMMDD.log`. They roll daily or at 10 MB and are kept for 14 days. Each line carries an 8-character SMTP session ID so the receive, send and error lines for one message can be grouped:

```
2026-12-28 13:30:55.223 [INF] e5ae2655 Received message from 127.0.0.1:50119: 2 envelope recipient(s), 4 KB
2026-12-28 13:30:56.101 [INF] e5ae2655 Sent via Graph as test@example.com to 2 recipient(s)
2026-12-28 13:30:56.102 [INF] e5ae2655 Relayed in 879 ms
```

Subjects, addresses and bodies are not logged. The exception is strict mode: every blocked recipient is logged with its address and the action taken, so you can see what was stopped. The startup line shows the version (`Starting SmtpToGraphRelay 1.0.0 …`).

## Troubleshooting

| Symptom | Check |
|---|---|
| Service stops right after start | The log in `BasePath\logs` shows the validation or secrets error. If there's no log at all, check that `logs` grants the service Modify, and run `bin\SmtpToGraphRelay.exe --config=<path>` in an admin console to see the console output. |
| `Secrets file scope 'X' does not match` | Make `Secrets:Scope` match how the file was created, or re-run `New-GraphSecret.ps1`. |
| `Key not valid for use in specified state` | The secrets file was created on another machine, or with CurrentUser scope. Re-create it on this server with LocalMachine scope. |
| App gets `451` and the log shows `AuthenticationFailedException` | Wrong tenant/client ID, or the secret has expired. Rotate the secret. |
| `451` with `HTTP 429` / `5xx` | Graph throttling or an outage. The sending app will retry. |
| `554` with `HTTP 403 ErrorAccessDenied` | Missing `Mail.Send` consent, or the RBAC scope excludes the sender mailbox. |
| `552` | The message is too large. Reduce attachments, or enable `EnableLargeMessageUpload` (needs `Mail.ReadWrite`) and raise `MaxMessageSizeMb`. |
| Mail on the test server never arrives | Strict mode is probably blocking it. Look for `Strict mode:` lines in the log and check the allow/block lists. With `Drop`, the app still gets `250`. |
| Nothing answers on the port | Is the service running? Is the port already in use (`netstat -ano \| findstr 2525`)? Does `ListenAddress` match what the app connects to? |

## Development

```powershell
dotnet build
dotnet test
# Debug build only: --dev reads cleartext values from the secrets file
dotnet run --project src\SmtpToGraphRelay -- --config=appsettings.json --dev
```

Repository layout:

```
src/SmtpToGraphRelay/          service (Options/, Smtp/, Graph/, Secrets/)
tests/SmtpToGraphRelay.Tests/  xUnit v3 tests (converter, recipients, strict mode, error mapping, secrets, options, SMTP listener)
scripts/                       build, install, update, secrets, package updates
Directory.Build.props          version number (shared by all projects)
Directory.Packages.props       every NuGet package version (Central Package Management)
CHANGELOG.md                   release notes
```

## Versioning

The version lives in `Directory.Build.props` (`<Version>`). It is stamped into the exe, logged at startup, and shown in the service description. Versions follow [SemVer](https://semver.org/):

| Bump | When | Example |
|---|---|---|
| **Patch** `1.0.x` | Dependency-only updates and bug fixes | `1.0.0 → 1.0.1` |
| **Minor** `1.x.0` | New features or new optional settings; existing configs keep working | `1.0.4 → 1.1.0` |
| **Major** `x.0.0` | Breaking changes to config, installer parameters, or required permissions/runtime | `1.3.2 → 2.0.0` |

For each release: bump `<Version>`, move the `[Unreleased]` notes in `CHANGELOG.md` under the new version, commit, then push a `vX.Y.Z` tag (`git tag v1.0.1; git push origin v1.0.1`). The [Release workflow](.github/workflows/release.yml) checks the tag matches `<Version>`, runs the tests, builds the package and publishes a GitHub Release with the zip and `.sha256` attached, using that version's CHANGELOG section as the notes.

## Maintenance (NuGet updates)

```powershell
.\scripts\Update-Packages.ps1 -WhatIf   # see what's available
.\scripts\Update-Packages.ps1           # apply, build, test, scan, bump patch, update CHANGELOG
```

The script only applies updates **within the same major version**. New major versions are listed for manual review. In particular, `Microsoft.Extensions.*`, `Serilog.Extensions.Hosting`/`Settings.Configuration` and `System.Security.Cryptography.ProtectedData` version 11.x belong to .NET 11, so keep them on 10.x while the project targets .NET 10. If the build, the tests or the vulnerability scan fails, the script restores `Directory.Packages.props` and stops. Otherwise it prints a suggested commit message and tag.

Dependabot or Renovate can also be enabled on the repository to open these update pull requests automatically.

## Future work

- **Remote clients:** before binding to a non-loopback address, add a client IP allowlist and SMTP AUTH over TLS (STARTTLS with a certificate).
- **Certificate credentials:** replace the client secret with a certificate in the LocalMachine store, so there is no secret to expire or leak.

## Reporting security issues

Please don't open a public issue for a vulnerability. Use the repository's **Security → Report a vulnerability** (GitHub private vulnerability reporting) instead.

## License

Released under the [MIT License](LICENSE).
