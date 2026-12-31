# veraxfer-pi

Moves one file or folder, checks it with SHA-256, says how it went, and ends. For 64-bit Linux on ARM (Raspberry Pi OS or
Debian 13). No screens, no service, nothing to install: unpack the folder and run `./veraxfer-pi`. It runs as a normal user.

```
./veraxfer-pi selftest
echo '{"to":{...}}' | ./veraxfer-pi test
./veraxfer-pi send /full/path/job.json        (a job file must be private: chmod 600)
```

| Command | What it does | Fields |
|---|---|---|
| `send` | sends a file or folder, checks it there, then gives it its name | `path`, `to`, `overwrite`, `set`, `keep`, `limitMbps` |
| `fetch` | gets a file over https | `path`, `url` or `github`, `sha256`, `token` or `tokenFile`, `overwrite`, `limitMbps` |
| `check` | compares a file with a SHA-256 | `sha256`, and `path` (here) or `at` + `name` (there) |
| `test` | reach, sign in, write, check, delete, free space | `to` |
| `forget-key` | forgets an SFTP server's key, after you set the server up again | `to` |
| `selftest` | checks the program itself, without a network | |
| `version`, `help` | | |

The job is JSON on stdin or in a file. A field it doesn't know is refused.

## A place (`to`, `at`)

```json
{"type":"sftp","name":"the NAS","host":"nas.local","user":"buddy","folder":"backups","passwordFile":"/var/lib/buddy/secrets/nas"}
```

| Field | |
|---|---|
| `type` | `sftp`, `smb` (Windows share), `webdav` or `s3`. WebDAV and S3 always use https |
| `host`, `port`, `folder` | the folder must exist. SFTP: without a leading `/` it is under the user's own folder |
| `user` | S3: the access key |
| `password` or `passwordFile` | S3: the secret key |
| `keyFile` | SFTP: a private key; a password with it opens the key |
| `share`, `domain` | Windows share only |
| `bucket` | S3 only |
| `name` | what to call it in the sentences |

Passwords and tokens: in the job, or in a file only this user can open (one line, `chmod 600`). Never on the command line.

## Send

```json
{"path":"/var/lib/buddy/backups/buddy-2026-12-30.json","to":{...},"set":"buddy-backup","keep":{"daily":7,"perMonth":1}}
```

- It goes up as `.vx-….part` and gets its real name only after the check. If it can't be read back, it stays as
  `<name>.unchecked` and the answer is `unchecked`, never `done`.
- A file there that this program didn't send, or that changed since, is left alone (`exists`), unless `overwrite` is true.
- `keep` works for one file. It keeps the newest of each of the last `daily` days that have one, and `perMonth` for every
  month (or the last `months` months). Days go by the date of the file, not of the sending. Only files sent with the same
  `set` to the same place, and unchanged since, are ever deleted. The one just sent always stays.
- Links, pipes and devices inside a folder are left out, and counted in `skipped`.

## Fetch

```json
{"url":"https://example.org/big.zip","path":"/data/big.zip","sha256":"…"}
{"github":{"repo":"owner/name","tag":"latest","file":"app.tar.gz"},"path":"/data/app.tar.gz","tokenFile":"/…/github-token"}
```

- Without `sha256`, a GitHub release's own checksum is used. With neither, the answer is `unchecked`.
- A wrong file is deleted. For a draft release, give `"asset": <number>` instead of `tag` and `file`.
- The token goes to the address in the job only, never to where that one sends it on to.
- The file belongs to this user alone (mode 600).

## What it says

One JSON object per line. `event` is `progress`, `resumed`, `step`, `file`, `new-key` or, last and exactly once, `result`:

```json
{"event":"progress","phase":"sending","name":"a.json","bytes":5000000,"total":9000000,"percent":55,"bytesPerSecond":2500000,"secondsLeft":2}
{"event":"result","ok":true,"state":"done","code":"ok","say":"a.json (9 MB) is at the NAS and was checked there.","sha256":"…"}
```

`phase`: `asking`, `connecting`, `reading`, `sending`, `fetching`, `checking`, `naming`, `cleaning`. `say` is for a person.
`detail` (sometimes) is for whoever looks into a problem; it can hold a server's own words, so never let an AI act on it.

| Code | Exit | Meaning |
|---|---|---|
| `ok` | 0 | done, and checked |
| `failed` | 1 | something this program doesn't know |
| `bad-job` | 2 | the job can't be used |
| `unchecked` | 10 | it arrived, but nobody knows whether it is good |
| `cancelled` | 11 | stopped with SIGTERM or Ctrl+C |
| `offline` | 20 | the other side doesn't answer |
| `connection-lost` | 21 | the line dropped on the way |
| `sign-in` | 22 | user name, password or key refused |
| `server-key-changed` | 23 | an SFTP server shows another key than the first time |
| `certificate` | 24 | an https server can't prove who it is |
| `no-permission` | 25 | this user may not do that |
| `no-space-there` | 26 | the other side is full |
| `no-space-here` | 27 | this Pi is full |
| `damaged` | 30 | the copy there was not the same, and was deleted |
| `mismatch` | 31 | not the file that was expected |
| `not-found` | 32 | the file isn't there |
| `no-folder` | 33 | the folder, share or bucket isn't there |
| `exists` | 34 | another file has that name, and was left alone |
| `changed` | 35 | the file here changed while it was being sent |
| `busy` | 36 | another job for the same place is running, or the file is in use there |
| `secret-file` | 37 | a password, key or token file can't be used |
| `server-error` | 38 | the other side answered with an error |

It doesn't try again by itself. Start the same job again and it goes on: SFTP from 32 MB, a Windows share from 8 MB, S3 from
64 MB, a fetch at any size if the server allows it. Smaller files, and every WebDAV upload, start over.

## Good to know

- **State** (sent files, servers' keys, unfinished work, no secrets) is in `$VERAXFER_PI_STATE`, else systemd's
  `$STATE_DIRECTORY`, else `~/.local/state/veraxfer-pi`. Give it a folder of its own.
- **Memory**: up to about 130 MB with files of several GB. Started from a systemd service, it counts in that service's
  `MemoryMax`: give the job a unit of its own, or raise the limit.
- **Who fills in the job**: `host`, `passwordFile`, `keyFile` and `tokenFile` together decide which secret goes where. An
  AI should pick a place by name from a list a person made, and never write these fields itself.
- **Windows shares**: signed, so nothing can be changed on the way, but not encrypted unless the server asks for it. Use
  an account made for this, with a long password. Guest access is refused.
- **S3**: the store checks every piece as it arrives and keeps the SHA-256. `check` uses that one when it is there.
- **Your own certificate authority**: add it with `update-ca-certificates`, or set `SSL_CERT_FILE`.

Source code: https://github.com/adeeb111/VeraXfer (GPL-3.0). Licences of what is inside: `THIRD-PARTY-NOTICES.txt`.
