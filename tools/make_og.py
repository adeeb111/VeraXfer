"""Draw site/og.png (1200x630 link preview) with the current logo.

Needs rsvg-convert and the Barlow fonts installed as "Barlow Bold" and "Barlow SemiBold" (src/Veraxfer.App/assets/fonts).
Usage: python3 tools/make_og.py
"""
import pathlib
import subprocess

ROOT = pathlib.Path(__file__).resolve().parent.parent
INDIGO = "#5B5BF7"


def svg() -> str:
    # The piece bar: done pieces indigo, the ones being filled a lighter indigo, the rest waiting.
    cells = []
    for i in range(24):
        x = 90 + i * 42
        fill = INDIGO if i < 15 else "#A5A6FB" if i < 18 else "#243049"
        cells.append(f'<rect x="{x}" y="520" width="34" height="20" rx="5" fill="{fill}"/>')
    s = 100 / 28  # the logo is drawn on a 28-unit grid, shown 100 px wide
    return f"""<svg xmlns="http://www.w3.org/2000/svg" width="1200" height="630" viewBox="0 0 1200 630">
<rect width="1200" height="630" fill="#0B1220"/>
<g transform="translate(90 90) scale({s:.5f})">
  <rect width="28" height="28" rx="7" fill="{INDIGO}"/>
  <g fill="none" stroke="#fff" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round">
    <path d="M6.5 13.5L12 20.5L21.5 7.5"/><path d="M16.5 7.2H21.8V12.5"/>
  </g>
</g>
<text x="86" y="345" font-family="Barlow Bold" font-size="96" fill="#FFFFFF">VeraXfer</text>
<text x="90" y="410" font-family="Barlow SemiBold" font-size="38" fill="#CBD2E1">Downloads you can watch,</text>
<text x="90" y="460" font-family="Barlow SemiBold" font-size="38" fill="#CBD2E1">verify and deliver.</text>
{''.join(cells)}
</svg>"""


def main() -> None:
    src = ROOT / "site" / "og.svg.tmp"
    src.write_text(svg(), encoding="utf-8")
    try:
        subprocess.run(["rsvg-convert", "-w", "1200", "-h", "630", "-o", str(ROOT / "site" / "og.png"), str(src)], check=True, timeout=60)
    finally:
        src.unlink()


if __name__ == "__main__":
    main()
