# VeraXfer

Network-aware download and delivery manager for Windows 10 and 11. Free and open source (GPL-3.0).

- ⬇️ **Download** fast over every connection you allow, with resume
- ✅ **Verify** every file with SHA-256
- 📤 **Deliver** to SFTP, SCP, FTP/FTPS, shares, WebDAV or S3, checked at the other end
- 🚀 **Deploy** an image to a group of devices: canary first, rollback per device
- 🖥️ **Control** your other PCs, and the routers behind them, straight and encrypted (new, no outside security test yet)
- 🌐 **Save** a website you may copy into one file: `VeraXfer web get`
- 🔒 No admin rights, no telemetry, passwords stay with you

**Get it:** [veraxfer.com](https://veraxfer.com) · [latest release](https://github.com/adeeb111/VeraXfer/releases/latest)
(run the setup, or unzip and run `VeraXfer.exe`; `START-HERE.txt` explains the rest).

## Build

```
dotnet build Veraxfer.sln -c Release
dotnet test tests/Veraxfer.Tests
```

Needs the .NET 10 SDK. Before committing: `python3 tools/ci_checks.py`.
Theory of Everything PDF: `python3 tools/toe/build_pdf.py` (needs `pip install playwright` and `playwright install chromium`).

## More

[How it works (Theory of Everything)](docs/VeraXfer-Theory-of-Everything.pdf) · [Security policy](SECURITY.md) · [Privacy](PRIVACY.md) · [Security docs](docs/security/) · [Changelog](CHANGELOG.md) · [Licence](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.txt)
