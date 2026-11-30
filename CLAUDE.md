# VeraXfer - rules for coding sessions

- **No `//` comment after code on the same line** (C# and JavaScript). Anything later appended to such a line
  silently becomes part of the comment. Put the comment on its own line, or use `/* ... */` after code.
  CI fails the build on it. Run `python3 tools/ci_checks.py` before committing (`--fix` converts them).
- Security rules are build errors (Directory.Build.props). Do not suppress one without a written reason on the line.
- Never store a password unless the user chose Remember; never write through a link; remote names go through
  `RemotePath.Combine` (single segment, no control characters).
- Commits are credited to Ahasanul Adeeb Khan <48024041+adeeb111@users.noreply.github.com>.
