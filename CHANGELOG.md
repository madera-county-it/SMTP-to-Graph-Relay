# Changelog

All notable changes to this project are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/) (see README, *Versioning*).

## [Unreleased]

### Changed
- The installer no longer installs .NET with a bundled `dotnet-install.ps1` (removed, along with `-SkipDotNetInstall` and `-DotNetInstallScriptPath`). It checks for the .NET 10 runtime and warns with the download link if it is missing.

### Added
- When the service fails to start, the installer shows the reason (from the Event Log or the relay log) instead of only "Cannot start service". The relay writes fatal startup errors to the Application event log (source `SmtpToGraphRelay`, registered by the installer).

### Fixed
- The service could not start because it had only Read on the base folder. Making that folder its working directory needs Traverse, so the installer now grants Read & Execute there.

## [1.0.0] - 2026-12-28

First versioned release.

### Added
- **Strict mode** for non-production servers: recipient allowlist/blocklist (exact addresses or `@domain`), with a configurable action for blocked recipients (`Drop`, `Reject` with SMTP 550, or `Redirect` to a QA mailbox) and an optional subject prefix. `--strict-mode` / installer `-StrictMode` locks it on, so replacing `appsettings.json` can't turn it off.
- `Relay:ListenAddress` setting (default `127.0.0.1`).
- `Graph:EnableLargeMessageUpload` for messages over the ~4 MB Graph `sendMail` limit (draft + chunked attachment upload; needs `Mail.ReadWrite`).
- Inline (`cid:`) images, X-Priority, display names, and group address flattening in message conversion.
- Startup validation of all settings; the version is logged at startup.
- `scripts/Remove-OldDotNetRuntimes.ps1`: finds older .NET runtimes, shows which processes and services use them, and offers to remove the unused ones. The installer runs it after checking for .NET 10.
- `scripts/Update-Packages.ps1`: same-major NuGet updates with build/test/vulnerability verification and an automatic patch bump.
- xUnit test project.

### Changed
- Targets .NET 10 (LTS). .NET 8 is out of support. The ASP.NET Core runtime is no longer required.
- Recipients come from the SMTP envelope: Bcc recipients are delivered, and header-only addresses are ignored.
- Transient failures (Graph throttling or outage, network, credentials) reply `451` so senders retry. Oversized messages are rejected with `552` during the SMTP exchange.
- The default secrets path is now `%ProgramData%\SmtpToGraphRelay\secrets\…`, and `%VAR%` values are expanded.
- Relative log paths resolve next to the config file (previously `C:\Windows\System32`).
- `--dev` (cleartext secrets) only works in Debug builds.
- Package versions are managed centrally in `Directory.Packages.props`.
- Repository layout: `src/`, `tests/`, `scripts/`.

### Fixed
- The service stops promptly (the stop request was previously ignored until the shutdown timeout).
- The installer read the wrong port key and resolved the log folder against its own working directory.

### Security
- The relay listens on loopback only by default (it was open on all interfaces with no authentication).
- The installer applies explicit ACLs. Previously *Authenticated Users: Modify* was inherited on the install folder.
- Updated vulnerable packages (Kiota.Abstractions, MimeKit, Cryptography.Pkcs).
