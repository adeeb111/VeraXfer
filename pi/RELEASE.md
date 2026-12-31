VeraXfer for the Raspberry Pi: one program that sends or fetches a file, checks it with SHA-256, and ends. For 64-bit ARM Linux, Debian 13. No screens and no service. Not for Windows: that app has its own release.

- Sends to SFTP, a Windows share, WebDAV or S3. A file gets its real name only after the copy there is checked.
- Fetches over https and goes on after a cut. Also from a private GitHub release, with a token.
- Can keep 7 daily copies and one per month. It only deletes files it sent itself.
- One command per job: JSON in, JSON lines out, with an exit code for each problem.

Unpack it, run `./veraxfer-pi selftest`, and read `README.md` inside.

Tested on 64-bit ARM Linux in Debian 13 against OpenSSH, Samba, Apache and MinIO. Not yet tested on a Raspberry Pi 5 itself, or against a share on a real Windows PC.
