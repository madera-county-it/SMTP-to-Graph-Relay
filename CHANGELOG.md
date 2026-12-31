# Changelog

All notable changes to this project are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/) (see README, *Versioning*).

## [Unreleased]

## [1.0.0] - 2026-12-31

First versioned release.

### Added
- **Strict mode** for non-production servers: recipient allowlist/blocklist (exact addresses or `@domain`), with a configurable action for blocked recipients (`Drop`, `Reject` with SMTP 550, or `Redirect` to a QA mailbox) and an optional subject prefix. `--strict-mode` / installer `-StrictMode` locks it on, so replacing `appsettings.json` can't turn it off.
- `Relay:ListenAddress` setting (default `127.0.0.1`).
- `Graph:EnableLargeMessageUpload` for messages over the ~4 MB Graph `sendMail` limit (draft + chunked attachment upload; needs `Mail.ReadWrite`).
- Inline (`cid:`) images, X-Priority, display names, and group address flattening in message conversion.
- Startup validation of all settings; the version is logged at startup.
- Startup failures are written to the Application event log (source `SmtpToGraphRelay`), and the installer shows the reason when the service fails to start.
- The installer checks for the .NET 10 runtime and warns with the download link if it is missing.
- `scripts/Update-Packages.ps1`: same-major NuGet updates with build/test/vulnerability verification and an automatic patch bump.
- `scripts/Build-Release.ps1` builds a deployable zip (+ `.sha256`); `scripts/Update-SmtpToGraphRelay.ps1` upgrades an installed relay from it and rolls back if the new version will not start.
- GitHub Actions: CI on every push/PR, and a tag-triggered release that publishes the zip to GitHub Releases. Dependabot for NuGet and Actions updates.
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
