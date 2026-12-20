# Dependency audit

Snapshot of 2026-11-30 (CI run 46355097655). This file is not updated automatically: the live results are the
scheduled scan's [status](https://github.com/adeeb111/VeraXfer/blob/security-status/SECURITY-STATUS.md), and each
release carries its own SBOM (`sbom-<tag>.cdx.json`) and NuGet inventory (`nuget-inventory.json`).

## Shipped in VeraXfer.exe / vxcli.exe

| Package | Version | Direct / transitive | Why it is there | Advisories at audit |
|---|---|---|---|---|
| SSH.NET | 2026.0.1 | direct | SFTP / SCP / SSH | none known (2026.0.0 had GHSA-fpgr-j7rx-jw2p, a hostile SFTP server using up memory, and GHSA-h4g8-5qcx-7ccw, SCP folder download, which VeraXfer doesn't use; 2024.2.0 had CVE-2026-48798, CVE-2026-85756; upgraded 2026-12-20) |
| SshNet.Agent | 2026.0.0 | direct | sign-in through the OpenSSH agent / Pageant (MIT) | none |
| FluentFTP | 50.0.1 | direct | FTP / FTPS | none |
| NETStandard.Library | 2.0.3 | direct | Adeebo.NetCore targets netstandard2.0 | none |
| BouncyCastle.Cryptography | 2.7.0 | transitive (SSH.NET) | SSH key exchange / ciphers | none |
| Microsoft.Extensions.Logging.Abstractions | 8.0.3 | transitive | logging interfaces (SSH.NET, FluentFTP) | none |
| Microsoft.Extensions.DependencyInjection.Abstractions | 8.0.2 | transitive | as above | none |
| Microsoft.NETCore.Platforms | 1.1.0 | transitive | netstandard platform metadata | none |
| .NET runtime (Microsoft.NETCore.App, win-x64) | 10.0.16 | bundled (self-contained) | runtime | none known (.NET 8 got no security fixes after 2026-11-10; moved 2026-12-20, .NET 10 is supported until 2028-11-14) |
| Windows Desktop runtime (WinForms) | 10.0.16 (same release as the .NET runtime) | bundled (self-contained) | UI | none |

## Development only (never shipped)

xunit 2.9.2 (+ abstractions, analyzers, assert, core, extensibility), xunit.runner.visualstudio 2.8.2,
Microsoft.NET.Test.Sdk / TestPlatform / CodeCoverage 17.11.1, Newtonsoft.Json 13.0.1 and System.Reflection.Metadata 1.6.0 (both transitive, brought in by Microsoft.NET.Test.Sdk;
never shipped).
CI-only Python: bandit 1.9.4. Scanners: see VULNERABILITY-MANAGEMENT.md.

## How it is checked

- NuGet audit on every restore (all transitive packages, any severity fails the build) and the structured
  `dotnet list package --vulnerable --format json` check.
- Grype and OSV-Scanner against the merged SBOM on every push, every six hours and before every release.
- Dependabot alerts and security-update pull requests (enable in repository settings — see SECURITY-STATUS).

## Observations

- Advisories stop naming a .NET version once its support ends, and some projects publish advisories only in their own
  repository (both SSH.NET ones above), so "0 findings" missed these. The scan now fails on an unsupported .NET;
  for the second kind, read the release notes of SSH.NET, FluentFTP and Bouncy Castle before a release.

- Microsoft.NETCore.Platforms 1.1.0 and NETStandard.Library 2.0.3 come from targeting netstandard2.0 in
  Adeebo.NetCore. Retargeting it to net10.0 would remove both from the shipped set.
- Licences of shipped packages: SSH.NET MIT, SshNet.Agent MIT, FluentFTP MIT, BouncyCastle MIT-style,
  Microsoft.Extensions.* MIT, Barlow font SIL OFL 1.1 (bundled in the package).
