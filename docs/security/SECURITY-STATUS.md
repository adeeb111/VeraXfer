# VeraXfer security status

**Live status:** the six-hourly scan rewrites
[SECURITY-STATUS.md on the `security-status` branch](https://github.com/adeeb111/VeraXfer/blob/security-status/SECURITY-STATUS.md)
with the newest results (findings table, database age, releases rescanned). This file is the snapshot from when the
pipeline was set up.

## Snapshot — 2026-11-30 (CI run 46355097655, branch v0.1-dev)

| | |
|---|---|
| Last successful scan | 2026-11-30 ~04:50 UTC |
| Vulnerability database (Grype) | built 2026-11-29 06:20 UTC, 22.4 h old (limit 48 h) |
| CISA KEV catalog | 2026.11.27 (1,808 entries), reachable |
| EPSS | model date 2026-11-29, reachable |
| Components covered | 515 in the merged SBOM: NuGet graph, bundled .NET 8.0.34 runtime (coreclr, System.Private.CoreLib), Windows Desktop runtime (WinForms), every file in the self-contained publish; 42 package identities matched by OSV-Scanner |
| Coverage proof | required and found: .NET runtime, WinForms runtime, SSH.NET, FluentFTP |
| Findings | 0 matched (Grype, OSV-Scanner, NuGet audit) |
| Unresolved findings | none |
| Exceptions in force | none |
| Own-code analysis | CodeQL C#, JavaScript, Python, Actions: 0; .NET security analyzers (94 rules): 0 |
| Secrets | gitleaks over the full history: 0 open (1 reviewed test canary, fingerprinted in `.gitleaksignore`) |

"0 matched" means no scanner database matched these components at that time. It is not a claim that VeraXfer
has no vulnerabilities.

## Earlier fixes from this work

| Item | Was | Now |
|---|---|---|
| SSH.NET | 2024.2.0, affected by CVE-2026-48798 and CVE-2026-85756 (SCP client) | 2026.0.0 |
| SCP host key | second connection opened without the host-key check | same strict check as SFTP |
| SSH algorithms | library defaults incl. SHA-1 KEX, CBC, hmac-sha1, ssh-rsa | strong set only; per-server opt-in |
| Remote names | no CR/LF/`..` check before FTP/SFTP commands | single segment, no control characters |
| Links | could write through a planted `.part` symlink / junction | refused |
| Silent server | worker retried timeouts without limit | link dropped after 5 stalled timeouts |
| Checkpoint | trusted as read | ranges validated, damaged ones ignored |
| Import lists | unbounded | 5 MB / 10,000 entries |
