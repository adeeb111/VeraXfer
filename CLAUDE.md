# VeraXfer - rules for coding sessions

Taking over? Read [docs/HANDOVER.md](docs/HANDOVER.md) first: state, map, what is proven and what is not, next steps.

- **No `//` comment after code on the same line** (C# and JavaScript). Anything later appended to such a line
  silently becomes part of the comment. Put the comment on its own line, or use `/* ... */` after code.
  CI fails the build on it. Run `python3 tools/ci_checks.py` before committing (`--fix` converts them).
- Security rules are build errors (Directory.Build.props). Do not suppress one without a written reason on the line.
- Never store a password unless the user chose Remember; never write through a link; remote names go through
  `RemotePath.Combine` (single segment, no control characters).
- Remote control (`src/Veraxfer.Remote`): every request checks its right in `Rights` for itself; a new ability is a new right
  that is off until ticked. Nothing from the other side reaches a command line, path or address except through `Target`,
  `Files.Place` and `Reach.FindAsync`. Files move only through the engine (`JobManager`), never a second way.
- Commits are credited to Ahasanul Adeeb Khan <48024041+adeeb111@users.noreply.github.com>.
