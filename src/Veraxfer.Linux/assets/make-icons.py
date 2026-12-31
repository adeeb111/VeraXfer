#!/usr/bin/env python3
"""icons.ttf: the pictures VeraXfer uses, taken from Microsoft's Fluent System Icons (MIT, npm @fluentui/react-icons),
under the numbers they have in Windows' own icon font, so the window's code is the same on both.
  make-icons.py <folder of the unpacked package> <out.ttf>"""
import json, sys
from fontTools.ttLib import TTFont
from fontTools import subset

USED = {0xE701: 'Wifi1', 0xE70D: 'ChevronDown', 0xE70E: 'ChevronUp', 0xE710: 'Add', 0xE711: 'Dismiss', 0xE712: 'MoreHorizontal', 0xE713: 'Settings', 0xE71A: 'Stop', 0xE72A: 'ArrowRight', 0xE72B: 'ArrowLeft',
        0xE72C: 'ArrowClockwise', 0xE72E: 'LockClosed', 0xE734: 'Star', 0xE73E: 'Checkmark', 0xE74A: 'ArrowUp', 0xE74D: 'Delete', 0xE753: 'Cloud', 0xE756: 'WindowConsole', 0xE768: 'Play', 0xE769: 'Pause', 0xE76B: 'ChevronLeft',
        0xE76C: 'ChevronRight', 0xE774: 'Globe', 0xE7BA: 'Warning', 0xE7C3: 'Document', 0xE7F8: 'Laptop', 0xE81C: 'History', 0xE838: 'FolderOpen', 0xE839: 'PlugConnected', 0xE83D: 'Shield', 0xE890: 'Eye', 0xE895: 'ArrowSync',
        0xE896: 'ArrowDownload', 0xE898: 'ArrowUpload', 0xE8AF: 'Remote', 0xE8B5: 'ArrowImport', 0xE8B7: 'Folder', 0xE8BD: 'Chat', 0xE8C8: 'Copy', 0xE8EC: 'Tag', 0xE8F9: 'BranchCompare', 0xE8FD: 'List', 0xE90F: 'Wrench',
        0xE915: 'Record', 0xE946: 'Info', 0xE968: 'Server', 0xE977: 'Desktop', 0xE9CE: 'QuestionCircle', 0xE9D5: 'TaskListLtr', 0xEB95: 'Certificate', 0xEC4A: 'TopSpeed', 0xEDA2: 'HardDrive', 0xF012: 'FolderZip'}
root, out = sys.argv[1:]
names = json.load(open(f'{root}/lib/utils/fonts/FluentSystemIcons-Regular.json'))
font = TTFont(f'{root}/lib/utils/fonts/FluentSystemIcons-Regular.ttf')
cmap = font.getBestCmap()
glyph = {}
for code, name in USED.items():
    key = next(k for k in (f'{name}20Regular', f'{name}24Regular', f'{name}16Regular') if k in names)
    glyph[code] = cmap[names[key] if isinstance(names[key], int) else int(str(names[key]), 0)]
o = subset.Options(); o.layout_features = []; o.name_IDs = ['*']; o.glyph_names = False
s = subset.Subsetter(o); s.populate(glyphs=set(glyph.values())); s.subset(font)
from fontTools.ttLib.tables._c_m_a_p import CmapSubtable
t = CmapSubtable.newSubtable(4); t.platformID, t.platEncID, t.language, t.cmap = 3, 1, 0, dict(glyph)
font['cmap'].tables = [t]
font.save(out)
print(len(glyph), 'pictures')
