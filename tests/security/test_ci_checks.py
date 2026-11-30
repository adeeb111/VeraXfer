"""Tests for tools/ci_checks.py: `//` inside strings is never a comment; only comments after code are flagged."""
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
import ci_checks  # noqa: E402


def hits(src, js=False):
    parts = ci_checks.Lexer(src, js).run()
    return [t for _, t in ci_checks.trailing(src, parts)]


class LexerTests(unittest.TestCase):
    def test_csharp_strings_are_not_comments(self):
        self.assertEqual([], hits('var u = "http://example.com";\n'))
        self.assertEqual([], hits('var v = @"C:\\a//b ""x//y""";\n'))
        self.assertEqual([], hits('var w = $"{a}//{(b ? "c//d" : "e")}";\n'))
        self.assertEqual([], hits('var r = """\n  https://x//y\n  """;\n'))
        self.assertEqual([], hits("var c = '/'; var d = '\\'';\n"))
        self.assertEqual([], hits('var cert = @"-----BEGIN\nAB//CD\n-----END";\n'))

    def test_csharp_trailing_comment_is_flagged(self):
        self.assertEqual(["// note"], hits('DoThing(); // note\n'))
        self.assertEqual(["// after"], hits('var u = "http://x"; // after\n'))
        self.assertEqual([], hits('    // whole line\n/// <summary>doc</summary>\n'))
        self.assertEqual([], hits('DoThing(); /* block */ More();\n'))

    def test_javascript(self):
        self.assertEqual([], hits("const r = /\\/\\//g;\n", js=True))
        self.assertEqual([], hits("const t = `${a}//${b}`;\n", js=True))
        self.assertEqual([], hits("const u = 'https://x';\n", js=True))
        self.assertEqual(["// c"], hits("const x = a / b; // c\n", js=True))
        self.assertEqual(["// c"], hits("const r = /x\\/y/; // c\n", js=True))

    def test_fix_keeps_code_identical(self):
        src = 'A(); // one\nvar u = "http://x"; // two */ tricky\n// whole\n'
        parts = ci_checks.Lexer(src, False).run()
        fixed = src
        for st, t in sorted(ci_checks.trailing(src, parts), key=lambda h: -h[0]):
            fixed = fixed[:st] + "/* " + t[2:].strip().replace("*/", "* /") + " */" + fixed[st + len(t):]
        self.assertEqual([], hits(fixed))
        before = "".join(t for k, t, _ in parts if k in ("code", "string"))
        after = "".join(t for k, t, _ in ci_checks.Lexer(fixed, False).run() if k in ("code", "string"))
        self.assertEqual(before.split(), after.split())


if __name__ == "__main__":
    unittest.main()
