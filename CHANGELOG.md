# Changelog

## [Unreleased]

- Fixed about 300 issues from a full review: security (passwords in URLs never stored, FTPS TLS floor before login,
  browser pipe checks, browser's own malware verdicts respected), reliability (no hangs on silent or trickling
  servers, safe resume, one reset no longer ends a download), and accuracy (honest labels, sizes and speeds agree).
- Optional master password for saved passwords.
- Folder pickers, clearer messages, readable server settings.
- `vxcli`: strict options, distinct exit codes, progress on stderr.
- Licence: GPL-3.0-or-later.

## [0.1.0] - 2026-11-30

First release: segmented multi-link downloads, verify, deliver over SFTP, SCP, FTP and FTPS, browser extension,
`vxcli`.
