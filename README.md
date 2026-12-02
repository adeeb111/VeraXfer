# VeraXfer

Network-aware download and delivery manager for Windows 10 and 11. Free and open source (GPL-3.0).

- ⬇️ **Download** fast over every connection you allow, with resume
- ✅ **Verify** every file with SHA-256
- 📤 **Deliver** to SFTP, SCP, FTP or FTPS servers, checked at the other end
- 🔒 No admin rights, no telemetry, passwords stay with you

**Get it:** [veraxfer.com](https://veraxfer.com) · [latest release](https://github.com/adeeb111/VeraXfer/releases/latest)
(unzip, run `VeraXfer.exe`; `START-HERE.txt` inside explains the rest).

## Build

```
dotnet build Veraxfer.sln -c Release
dotnet test tests/Veraxfer.Tests
```

Needs the .NET 8 SDK. Before committing: `python3 tools/ci_checks.py`.

## More

[Security policy](SECURITY.md) · [Privacy](PRIVACY.md) · [Security docs](docs/security/) · [Changelog](CHANGELOG.md) · [Licence](LICENSE)
