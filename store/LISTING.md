# Microsoft Store: what to fill in

Upload `out/store/VeraXfer-<version>-win-x64.msix` in Partner Center. Microsoft signs it after review.

## Listing

**Name:** VeraXfer

**Category:** Utilities & tools

**Short description**

Download files, check them, send them to your servers and check them there.

**Description**

VeraXfer downloads files, checks them against a SHA-256, sends them to your servers and checks them again there. Every transfer stays in the history with what was checked.

- Downloads that pause, resume and check themselves
- SFTP, SCP, FTP, FTPS, S3, WebDAV and network shares
- Flows: download, check, ask you, send, check on the server, keep the record
- Roll back to the file that was there before
- A record of each run that shows if somebody changed it
- Explorer, network tools and a terminal

No account and no ads.

## Notes for certification

VeraXfer is a desktop app (.NET, Windows Forms). It needs no sign-in. To try it: Transfers > Download, paste any https link, Download.

**Why `runFullTrust`:** it is a classic desktop app.

**Why `unvirtualizedResources`:** the user can connect VeraXfer to Chrome, Edge and Firefox with Settings > Connect browser. Browsers find such helpers through their documented registry keys (`HKCU\Software\...\NativeMessagingHosts\com.veraxfer.host`) and a small file in `%LOCALAPPDATA%\VeraXfer`. If those writes are virtualised, the browsers cannot see them. VeraXfer writes them only when the user presses that button. Its settings are kept in the same folder, so they stay when a user moves from the installer version to the Store version.
