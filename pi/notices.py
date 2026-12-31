#!/usr/bin/env python3
"""The licences of what is inside veraxfer-pi, for one platform. Fails when a package inside has no text here."""
import json, pathlib, re, sys

rid = sys.argv[1]
root = pathlib.Path(__file__).resolve().parent.parent
deps = json.loads((root / f'src/Veraxfer.Pi/bin/Release/net10.0/{rid}/veraxfer-pi.deps.json').read_text())
packages = [k.split('/') for k, v in deps['libraries'].items() if v['type'] == 'package']
line = '=' * 78
known, title = {}, None
text = (root / 'THIRD-PARTY-NOTICES.txt').read_text(encoding='utf-8').split(line + '\n')
for heading, body in zip(text[1::2], text[2::2]): known[heading.strip()] = body

def show(heading, body): print(f'{line}\n{heading}\n{line}\n\n{body.strip()}\n')

print('veraxfer-pi is GPL-3.0-only (see LICENSE). These parts are inside it, each under its own licence.\n')
pack = max(pathlib.Path.home().glob(f'.nuget/packages/microsoft.netcore.app.runtime.{rid}/*'), key=lambda p: p.stat().st_mtime)
same = {'BouncyCastle.Cryptography': 'Bouncy Castle Cryptography', 'Microsoft.Extensions.Logging.Abstractions': 'Microsoft.Extensions.DependencyInjection.Abstractions'}
for name, version in packages:
    if name.startswith('runtimepack') or name == 'SMBLibrary': continue
    body = next((t for k, t in known.items() if same.get(name, name) in k), None)
    if body is None or 'Permission is hereby granted' not in body: sys.exit(f'No licence text for {name} {version}')
    show(f'{name} {version} - MIT', body)
smb = next(v for n, v in packages if n == 'SMBLibrary')
show(f'SMBLibrary {smb} - LGPL-3.0-or-later', '''Copyright (c) Tal Aloni and contributors. Source: https://github.com/TalAloni/SMBLibrary
Unchanged. To use another version of it, change the version in src/Veraxfer.Pi/Veraxfer.Pi.csproj and run pi/package.sh:
all of the program's source is at https://github.com/adeeb111/VeraXfer. The LGPL adds to the GPL, which is in LICENSE.

''' + (root / 'pi/LGPL-3.txt').read_text())
show('Microsoft .NET runtime - MIT', (pack / 'LICENSE.TXT').read_text(encoding='utf-8-sig'))
show('Inside the .NET runtime', (pack / 'THIRD-PARTY-NOTICES.TXT').read_text(encoding='utf-8-sig'))
