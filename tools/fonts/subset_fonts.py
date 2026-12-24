#!/usr/bin/env python3
"""Cuts the app's three fonts down to the scripts it needs and writes them to Assets/Fonts.

    python3 tools/fonts/subset_fonts.py <folder with the original .ttf files>

All three are under the SIL Open Font License (Assets/Fonts/LICENSE.txt). The Japanese originals are
several megabytes each; without kanji (which fall back to the system's font) they are a few dozen KB.
"""
import glob, os, sys
from fontTools import subset
from fontTools.ttLib import TTFont

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'Sentrychan.UI', 'Assets', 'Fonts')
KEEP = [(0x20, 0x24F), (0x370, 0x52F), (0x1E00, 0x1EFF), (0x2000, 0x206F), (0x20A0, 0x20BF), (0x2100, 0x214F),
        (0x2190, 0x21FF), (0x2200, 0x22FF), (0x25A0, 0x266F), (0x2713, 0x2717), (0x3000, 0x30FF), (0xFF01, 0xFF9F)]
WANTED = {'DelaGothicOne_400Regular': None, 'PixelifySans_400Regular': 400, 'PixelifySans_700Bold': 700,
          'MPLUSRounded1c_400Regular': 400, 'MPLUSRounded1c_500Medium': 500, 'MPLUSRounded1c_700Bold': 700,
          'MPLUSRounded1c_800ExtraBold': 800}

os.makedirs(OUT, exist_ok=True)
for path in glob.glob(os.path.join(sys.argv[1], '**', '*.ttf'), recursive=True):
    name = os.path.splitext(os.path.basename(path))[0]
    if name not in WANTED:
        continue
    font = TTFont(path)
    s = subset.Subsetter(subset.Options(layout_features=['kern', 'liga', 'mark', 'mkmk', 'ccmp', 'locl'], notdef_outline=True, name_IDs=['*']))
    s.populate(unicodes=[c for a, b in KEEP for c in range(a, b + 1)])
    s.subset(font)
    if WANTED[name]:
        # Every weight answers to one family name, so FontWeight picks between them on every system.
        table = font['name']
        family = 'Rounded Mplus 1c' if name.startswith('MPLUS') else 'Pixelify Sans'
        for r in list(table.names):
            if r.nameID in (16, 17, 21, 22) or r.langID not in (0x409, 0): table.removeNames(r.nameID, r.platformID, r.platEncID, r.langID)
            elif r.nameID == 1: r.string = family
        font['OS/2'].usWeightClass = WANTED[name]
    font.save(os.path.join(OUT, name + '.ttf'))
    print(name, os.path.getsize(os.path.join(OUT, name + '.ttf')) // 1024, 'KB')
