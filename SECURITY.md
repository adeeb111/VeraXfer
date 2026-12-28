# Security policy

## Reporting a vulnerability

Please report security problems **privately** through GitHub's
[private vulnerability reporting](https://github.com/adeeb111/VeraXfer/security/advisories/new)
(Security tab → Report a vulnerability). Do not open a public issue for a security problem.

You will get an answer within 7 days. A confirmed problem is fixed in a release before it is described
publicly, and the reporter is credited unless they ask not to be.

## Supported versions

Only the latest release receives security fixes. VeraXfer doesn't look for its own updates: new versions are on the
[releases page](https://github.com/adeeb111/VeraXfer/releases). Every published release keeps its SBOM, and those SBOMs are
rescanned every six hours against new advisories ([status](https://github.com/adeeb111/VeraXfer/blob/security-status/SECURITY-STATUS.md),
written by the scheduled scan on the `main` branch).

## What VeraXfer does and does not do

- No telemetry. VeraXfer listens on the network only while you turn on one of two things, each for a limited time: the
  Lab server (read-only, one adapter) and Remote control (TCP and UDP 7444, on the one network you choose). Whether
  anybody can reach them also depends on your firewall. Remote control has had no outside security test yet; what it opens, and what keeps it closed, is in
  [docs/security/REMOTE-CONTROL.md](docs/security/REMOTE-CONTROL.md). While it runs, VeraXfer watches the clipboard for copied download
  links (Settings can turn this off) and accepts browser hand-offs on a local named pipe for the current Windows
  user only, checked from both ends. A jump-host tunnel binds 127.0.0.1 only, for the life of the transfer.
- Passwords are asked for when needed and kept in memory; they are stored (encrypted with Windows DPAPI for the
  current user) only for servers the user marks *Remember*. An optional master password adds AES-256-GCM with a
  PBKDF2-SHA256 key (600,000 rounds) and locks after 15 minutes unused or on sleep. SSH keys can stay in the SSH agent.
- Unknown SSH host keys and untrusted TLS certificates are refused unless the user approves them; a changed key is
  always refused. Plain FTP and older SSH algorithms need an explicit per-server confirmation.

More: [docs/security/VULNERABILITY-MANAGEMENT.md](docs/security/VULNERABILITY-MANAGEMENT.md),
[docs/security/SECURITY-TEST-REPORT.md](docs/security/SECURITY-TEST-REPORT.md).
