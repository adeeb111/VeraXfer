"""Pack the browser extension for the stores: one zip for Chrome and Edge, one for Firefox.

Usage: python3 tools/pack_extension.py [out_dir]   (default: dist/)
"""
import json
import pathlib
import sys
import zipfile

ROOT = pathlib.Path(__file__).resolve().parent.parent
SRC = ROOT / "browser-extension"
FILES = ["background.js", "popup.html", "popup.js", "icon16.png", "icon32.png", "icon48.png", "icon128.png"]


def pack(out: pathlib.Path, manifest_name: str, drop_key: bool) -> pathlib.Path:
    manifest = json.loads((SRC / manifest_name).read_text(encoding="utf-8"))
    if drop_key:
        manifest.pop("key", None)
    version = manifest["version"]
    target = out / f"veraxfer-extension-{'firefox' if 'firefox' in manifest_name else 'chromium'}-{version}.zip"
    with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED) as z:
        z.writestr("manifest.json", json.dumps(manifest, indent=2) + "\n")
        for name in FILES:
            z.write(SRC / name, name)
    return target


def main() -> int:
    out = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else ROOT / "dist"
    out.mkdir(parents=True, exist_ok=True)
    chrome = json.loads((SRC / "manifest.json").read_text(encoding="utf-8"))
    firefox = json.loads((SRC / "manifest.firefox.json").read_text(encoding="utf-8"))
    if chrome["version"] != firefox["version"]:
        print("manifest.json and manifest.firefox.json have different versions", file=sys.stderr)
        return 1
    # The Chrome Web Store sets the id itself and refuses a "key"; the unpacked copy keeps it.
    for path in (pack(out, "manifest.json", drop_key=True), pack(out, "manifest.firefox.json", drop_key=True)):
        print(path)
    return 0


if __name__ == "__main__":
    sys.exit(main())
