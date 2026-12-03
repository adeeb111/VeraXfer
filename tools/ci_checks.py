#!/usr/bin/env python3
"""
VeraXfer source checks that CI enforces (python3 tools/ci_checks.py; run it before committing).

Rule 1 - no `//` comment after code on the same line (C# and JavaScript).
    DoThing();   // note        <- anything later appended to this line silently becomes part of the comment
    DoThing();   /* note */     <- code appended after a block comment still runs
  Whole-line `//` and `///` comments are fine.

  --fix         converts every trailing `//` comment to `/* ... */`
  --fingerprint prints a hash per file of the code with all comments removed (before/after a --fix must match)

The lexer follows strings across lines: C# "..", @"..", $"..{..}..", raw \"\"\"..\"\"\", char literals; JavaScript
'..', "..", `..${..}..` and regex literals, so a `//` inside a string or a URL is never taken for a comment.
Standard library only.
"""
from __future__ import annotations

import hashlib
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SKIP_DIRS = {"bin", "obj", ".git", "node_modules", "out", "pkg"}


class Lexer:
    """Splits source into ('code'|'line'|'block'|'string', text, start) pieces; strings are kept as code."""

    def __init__(self, src: str, js: bool):
        self.s, self.js, self.i, self.out = src, js, 0, []

    def run(self):
        self.code(stop_at_brace=False)
        return self.out

    def emit(self, kind, start, end):
        if end > start:
            self.out.append((kind, self.s[start:end], start))

    def code(self, stop_at_brace: bool):
        s, n = self.s, len(self.s)
        depth = 0
        start = self.i
        while self.i < n:
            c = s[self.i]
            nxt = s[self.i + 1] if self.i + 1 < n else ""
            if c == "/" and nxt == "/":
                self.emit("code", start, self.i)
                e = s.find("\n", self.i)
                e = n if e < 0 else e
                self.emit("line", self.i, e)
                self.i = start = e
                continue
            if c == "/" and nxt == "*":
                self.emit("code", start, self.i)
                e = s.find("*/", self.i + 2)
                e = n if e < 0 else e + 2
                self.emit("block", self.i, e)
                self.i = start = e
                continue
            if self.js and c == "/" and self.regex_allowed():
                self.emit("code", start, self.i)
                self.regex()
                start = self.i
                continue
            if c in "\"'`@$" and self.string_start():
                self.emit("code", start, self.i)
                self.string()
                start = self.i
                continue
            if stop_at_brace:
                if c == "{":
                    depth += 1
                elif c == "}":
                    if depth == 0:
                        self.emit("code", start, self.i)
                        return
                    depth -= 1
            self.i += 1
        self.emit("code", start, self.i)

    def prev_significant(self):
        j = self.i - 1
        while j >= 0 and self.s[j] in " \t\r\n":
            j -= 1
        return self.s[j] if j >= 0 else ""

    def regex_allowed(self):
        p = self.prev_significant()
        if p == "" or p in "(,=:[!&|?{};+-*%<>~^":
            return True
        # after a keyword such as return / typeof
        m = re.search(r"([A-Za-z_]+)\s*$", self.s[max(0, self.i - 20):self.i])
        return bool(m and m.group(1) in ("return", "typeof", "case", "do", "else", "in", "of", "void", "yield"))

    def regex(self):
        s, n = self.s, len(self.s)
        self.i += 1
        in_class = False
        while self.i < n and s[self.i] != "\n":
            c = s[self.i]
            if c == "\\":
                self.i += 2
                continue
            if c == "[":
                in_class = True
            elif c == "]":
                in_class = False
            elif c == "/" and not in_class:
                self.i += 1
                while self.i < n and s[self.i].isalpha():
                    self.i += 1
                return
            self.i += 1

    def string_start(self):
        s, i = self.s, self.i
        if self.js:
            return s[i] in "\"'`"
        if s[i] == "'":
            return True
        if s[i] == '"':
            return True
        if s[i] in "@$":
            j = i
            while j < len(s) and s[j] in "@$":
                j += 1
            return j < len(s) and s[j] == '"' and j - i <= 3
        return False

    def string(self):
        s, n = self.s, len(self.s)
        start = self.i
        if self.js:
            q = s[self.i]
            self.i += 1
            while self.i < n:
                c = s[self.i]
                if c == "\\":
                    self.i += 2
                    continue
                if q == "`" and c == "$" and self.i + 1 < n and s[self.i + 1] == "{":
                    self.emit("string", start, self.i + 2)
                    self.i += 2
                    self.code(stop_at_brace=True)
                    start = self.i
                    continue
                if c == q or (q != "`" and c == "\n"):
                    self.i += 1
                    break
                self.i += 1
            self.emit("string", start, self.i)
            return
        # C#
        prefix = ""
        while s[self.i] in "@$":
            prefix += s[self.i]
            self.i += 1
        if s[self.i] == "'":
            self.i += 1
            while self.i < n and s[self.i] != "'":
                self.i += 2 if s[self.i] == "\\" else 1
            self.i += 1
            self.emit("string", start, self.i)
            return
        quotes = 0
        while self.i < n and s[self.i] == '"':
            quotes += 1
            self.i += 1
        interp = prefix.count("$")
        if quotes >= 3:                                   # raw string literal
            close = '"' * quotes
            while self.i < n:
                if interp and s[self.i] == "{" and s.startswith("{" * interp, self.i) and not s.startswith("{" * (interp + 1), self.i):
                    self.emit("string", start, self.i + interp)
                    self.i += interp
                    self.code(stop_at_brace=True)
                    self.i += interp
                    start = self.i
                    continue
                if s.startswith(close, self.i):
                    self.i += quotes
                    break
                self.i += 1
            self.emit("string", start, self.i)
            return
        if quotes == 2:                                   # empty "" string
            self.emit("string", start, self.i)
            return
        verbatim = "@" in prefix
        while self.i < n:
            c = s[self.i]
            if verbatim and c == '"' and self.i + 1 < n and s[self.i + 1] == '"':
                self.i += 2
                continue
            if not verbatim and c == "\\":
                self.i += 2
                continue
            if interp and c == "{":
                if self.i + 1 < n and s[self.i + 1] == "{":
                    self.i += 2
                    continue
                self.emit("string", start, self.i + 1)
                self.i += 1
                self.code(stop_at_brace=True)
                start = self.i
                continue
            if c == '"':
                self.i += 1
                break
            if not verbatim and c == "\n":
                break
            self.i += 1
        self.emit("string", start, self.i)


def files():
    for p in sorted(ROOT.rglob("*")):
        if any(part in SKIP_DIRS for part in p.relative_to(ROOT).parts):
            continue
        if p.suffix in (".cs", ".js"):
            yield p, p.read_text(encoding="utf-8-sig"), p.suffix == ".js"
        elif p.suffix == ".html":
            text = p.read_text(encoding="utf-8")
            if "<script" in text:
                yield p, text, True


def pieces(path, text, js):
    if path.suffix == ".html":
        # plain string search for the inline script blocks of our own page (no HTML-parsing regex)
        out = []
        pos = 0
        # every <script ...> tag, with or without attributes; data blocks (type="application/json") are not code
        while (open_at := text.find("<script", pos)) >= 0:
            tag_end = text.find(">", open_at)
            if tag_end < 0:
                break
            tag = text[open_at:tag_end + 1]
            body = tag_end + 1
            close_at = text.find("</script>", body)
            if close_at < 0:
                break
            if tag[len("<script")] in " >\t\r\n" and "application/json" not in tag:
                out += [(k, t, st + body) for k, t, st in Lexer(text[body:close_at], True).run()]
            pos = close_at + len("</script>")
        return out
    return Lexer(text, js).run()


def trailing(text, parts):
    """Line comments that have code before them on the same line."""
    hits = []
    for k, t, st in parts:
        if k != "line":
            continue
        line_start = text.rfind("\n", 0, st) + 1
        if text[line_start:st].strip():
            hits.append((st, t))
    return hits


def fingerprint(text, parts):
    code = "".join(t for k, t, _ in parts if k in ("code", "string"))
    if parts and parts[0][2] > 0:          # html: only the script parts are lexed; hash the rest too
        code = text
        for k, t, st in sorted(parts, key=lambda p: -p[2]):
            if k in ("line", "block"):
                code = code[:st] + code[st + len(t):]
    return hashlib.sha256(re.sub(r"\s+", "", code).encode()).hexdigest()[:16]


def main(argv):
    mode = argv[1] if len(argv) > 1 else "--check"
    if mode not in ("--check", "--fix", "--fingerprint"):
        print(f"ci_checks: unknown option {mode} (use --check, --fix or --fingerprint)")
        return 2
    bad = 0
    for path, text, js in files():
        parts = pieces(path, text, js)
        rel = path.relative_to(ROOT)
        if mode == "--fingerprint":
            print(f"{fingerprint(text, parts)}  {rel}")
            continue
        hits = trailing(text, parts)
        if mode == "--fix" and hits:
            for st, t in sorted(hits, key=lambda h: -h[0]):
                body = t[2:].strip().replace("*/", "* /")
                text = text[:st] + f"/* {body} */" + text[st + len(t):]
            path.write_text(text, encoding="utf-8")
            print(f"fixed {len(hits):4}  {rel}")
            bad += len(hits)
            continue
        for st, t in hits:
            line = text.count("\n", 0, st) + 1
            print(f"{rel}:{line}: comment after code - use /* ... */ or put it on its own line: {t[:60]}")
        bad += len(hits)
    if mode == "--check":
        print(f"ci_checks: {bad} trailing // comment(s)" + ("" if bad else " - clean"))
        return 1 if bad else 0
    if mode == "--fix":
        print(f"converted {bad} trailing comments")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
