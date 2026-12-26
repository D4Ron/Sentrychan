#!/usr/bin/env python3
"""Draws Sentry-chan and Sentrykun, the pixel characters the app shows while it loads, waits or fails.

    python3 tools/sprites/make_sprites.py            # writes Sentrychan.UI/Assets/Sprites/*.png
    python3 tools/sprites/make_sprites.py preview.png  # also a big contact sheet to look at

Each character is one sheet: a row per animation, a column per frame, FRAME pixels each. The row
order and frame counts are repeated in Sentrychan.UI/Controls/PixelSprite.cs (a test compares them).
The censor bar over the eyes is a little display: it says what's going on.

There are three drawings of everybody, for Settings → Appearance: the small one, an edgy one (undercut,
studs, boots, a torn bar) and a grown-up one (adult proportions, a long coat). The animations are shared;
`p['look']` picks the drawing, and lift(p) says how much higher a grown-up's hands are.
"""
import math, os, sys
from PIL import Image, ImageDraw

W, H = 64, 56
CX = 32

INK = (21, 15, 32, 255)
SKIN, SKIN_D, BLUSH = (255, 226, 208, 255), (238, 184, 172, 255), (255, 145, 160, 255)
WHITE, SILVER, PAPER = (250, 248, 255, 255), (184, 186, 208, 255), (244, 236, 220, 255)
TAPE, TAPE_D = (255, 214, 74, 255), (222, 160, 40, 255)
BOX, BOX_D, BOX_L = (201, 146, 92, 255), (160, 106, 64, 255), (226, 178, 124, 255)
RED = (255, 84, 104, 255)
BAR = (8, 6, 14, 255)

CHAN = dict(hair=(58, 47, 104, 255), hair_d=(37, 29, 72, 255), hair_l=(122, 104, 196, 255), top=(122, 77, 192, 255),
            top_d=(84, 48, 146, 255), top_l=(160, 116, 226, 255), shirt=(26, 21, 38, 255), legs=(44, 36, 66, 255), legs_d=(30, 24, 48, 255), shoe=(122, 77, 192, 255), boy=False, look='small', main=True)
KUN = dict(hair=(40, 40, 58, 255), hair_d=(22, 22, 34, 255), hair_l=(96, 100, 140, 255), top=(34, 34, 46, 255),
           top_d=(20, 20, 30, 255), top_l=(62, 62, 82, 255), shirt=(34, 34, 46, 255), legs=(52, 70, 122, 255), legs_d=(36, 48, 90, 255), shoe=(220, 50, 60, 255), boy=True, look='small', main=True)

# Guests at a watch party: her outfit and hair in other colours. The file name's number is the variant.
def recolour(hair, top):
    dark = lambda c, k: tuple(int(v * k) for v in c) + (255,)
    light = lambda c, k: tuple(int(v + (255 - v) * k) for v in c) + (255,)
    return dict(CHAN, main=False, hair=hair + (255,), hair_d=dark(hair, .64), hair_l=light(hair, .38), top=top + (255,), top_d=dark(top, .68), top_l=light(top, .3), shoe=top + (255,))
GUESTS = [recolour((196, 92, 70), (46, 150, 140)), recolour((70, 116, 176), (232, 120, 60)), recolour((214, 122, 160), (74, 88, 170)),
          recolour((222, 186, 104), (196, 60, 84)), recolour((84, 140, 96), (240, 196, 80))]

def dressed(p, look):
    """The same person in another look."""
    p = dict(p, look=look)
    mix = lambda a, b, k: tuple(round(x + (y - x) * k) for x, y in zip(a[:3], b[:3])) + (255,)
    black = (18, 16, 24)
    if look == 'edge':
        # Everything goes towards black but one loud streak, in the colour the clothes used to have.
        loud = RED if p.get('main') else mix(p['top'], (255, 255, 255), .12)
        p.update(streak=loud, streak_d=mix(loud, black, .35), hair=mix(p['hair'], black, .55), hair_d=mix(p['hair_d'], black, .6), hair_l=mix(p['hair_l'], black, .25),
                 top=(40, 38, 50, 255), top_d=(24, 22, 32, 255), top_l=(92, 90, 110, 255), shirt=mix(loud, black, .45), legs=(46, 44, 56, 255), legs_d=(30, 28, 38, 255), shoe=(28, 26, 36, 255))
    if look == 'grown':
        p.update(streak=TAPE, streak_d=TAPE_D, top=mix(p['top'], (34, 34, 58), .5), top_d=mix(p['top_d'], black, .4), top_l=mix(p['top_l'], (90, 90, 130), .35),
                 shirt=(232, 226, 236, 255) if not p['boy'] else (60, 60, 76, 255), legs=(38, 36, 52, 255), legs_d=(26, 24, 38, 255), shoe=(58, 40, 40, 255))
    return p


def lift(p):
    return -9 if p['look'] == 'grown' else 0


# What the bar says, where a look has words of its own.
WORDS = {'edge': {'CENSORED': 'BACK OFF', 'LOADING': 'ON IT', 'NICE!': 'TOO EASY', 'GOT IT!': 'MINE!', 'ERROR': 'OH HELL', 'READING': 'SHHH!'},
         'grown': {'CENSORED': 'ON DUTY', 'COMING': 'INCOMING', 'NICE!': 'DONE.', 'GOT IT!': 'THANKS.', 'HYPE': 'NOW...', 'HYPE!': 'NOW...', 'HYPE!!': 'WOW!'}}


GLYPHS = {  # 3x5, row by row
 'A':"010101111101101", 'C':"011100100100011", 'D':"110101101101110", 'E':"111100110100111", 'F':"111100110100100",
 'G':"011100101101011", 'H':"101101111101101", 'I':"111010010010111", 'L':"100100100100111", 'M':"101111111101101",
 'N':"110101101101101", 'O':"111101101101111", 'P':"110101110100100", 'R':"110101110101101", 'S':"011100010001110",
 'T':"111010010010010", 'U':"101101101101111", 'V':"101101101101010", 'W':"101101111111101", 'Y':"101101010010010",
 'Z':"111001010100111", 'K':"101101110101101", '!':"010010010000010", '?':"110001010000010", '.':"000000000000010",
 '4':"101101111001001", '0':"111101101101111", '-':"000000111000000", ' ':"000000000000000", '>':"100010001010100", '<':"001010100010001",
 '^':"010101000000000", 'B':"110101110101110",
}


def new():
    return Image.new('RGBA', (W, H), (0, 0, 0, 0))


def text(im, s, x, y, col):
    for ch in s:
        g = GLYPHS[ch]
        for i, b in enumerate(g):
            if b == '1' and 0 <= x + i % 3 < W and 0 <= y + i // 3 < H:
                im.putpixel((x + i % 3, y + i // 3), col)
        x += 4


def outline(im, col=INK):
    """A one-pixel ink line around whatever is drawn, which is what makes it read at any size."""
    src = im.copy()
    a = src.getchannel('A').load()
    px = im.load()
    for y in range(H):
        for x in range(W):
            if a[x, y]:
                continue
            for dx, dy in ((1, 0), (-1, 0), (0, 1), (0, -1)):
                u, v = x + dx, y + dy
                if 0 <= u < W and 0 <= v < H and a[u, v]:
                    px[x, y] = col
                    break
    return im


def limb(d, pts, col, dark, w=3):
    for (x0, y0), (x1, y1) in zip(pts, pts[1:]):
        n = max(abs(x1 - x0), abs(y1 - y0), 1)
        for i in range(n + 1):
            x, y = round(x0 + (x1 - x0) * i / n), round(y0 + (y1 - y0) * i / n)
            d.rectangle((x - w // 2, y - w // 2, x + (w - 1) // 2, y + (w - 1) // 2), fill=col)
            d.point((x + (w - 1) // 2, y + (w - 1) // 2), fill=dark)


MOUTH = (150, 60, 80, 255)


def undercut(d, p):
    """Over the small head's hair: shaved on one side, a long sweep with a loud streak on the other."""
    hair, hd, hl, loud, loud_d = p['hair'], p['hair_d'], p['hair_l'], p['streak'], p['streak_d']
    if p['boy']:
        d.polygon([(30, -1), (36, 1), (30, 14), (27, 14)], fill=loud); d.line((31, 3, 28, 13), fill=loud_d)
    else:
        # the shaved side: stubble, and an ear full of rings
        d.rectangle((40, 5, 49, 31), fill=(0, 0, 0, 0))
        d.ellipse((30, 5, 45, 26), fill=hd); d.rectangle((41, 14, 45, 21), fill=hd)
        for y in range(8, 22, 2):
            for x in range(41 + y // 2 % 2, 46, 2): d.point((x, y), fill=hl)
        d.ellipse((21, 11, 43, 30), fill=SKIN); d.rectangle((21, 15, 43, 23), fill=SKIN); d.line((26, 30, 38, 30), fill=SKIN_D)
        d.rectangle((43, 20, 45, 26), fill=SKIN); d.point((44, 23), fill=SKIN_D)
        for y in (20, 24, 26): d.point((46, y), fill=SILVER)
        # the sweep, to a point well past the jaw
        d.polygon([(38, 3), (27, 2), (19, 7), (16, 15), (16, 30), (19, 36), (22, 28), (23, 19), (31, 16), (44, 14), (45, 9)], fill=hair)
        for off in (0, 1):   # one broad streak along the sweep, and a hair-thin one above it
            d.line([(41, 10 + off), (31, 10 + off), (24, 14 + off), (20 + off, 20), (19 + off, 33)], fill=loud)
        d.line([(41, 12), (31, 12), (24, 16), (22, 20), (21, 30)], fill=loud_d)
        d.line([(37, 5), (29, 6), (21, 12), (18, 19)], fill=loud)
        for x in range(23, 30): d.point((x, 5 + (29 - x) // 3), fill=hl)
        d.point((41, 7), fill=hl); d.point((42, 8), fill=hl)
        d.rectangle((39, 26, 40, 26), fill=BLUSH)


def grown_head(p, mouth):
    """Smaller, longer, on a real neck. Neck at (CX, 20)."""
    im = new(); d = ImageDraw.Draw(im)
    hair, hd, hl = p['hair'], p['hair_d'], p['hair_l']
    d.rectangle((30, 17, 34, 22), fill=SKIN_D)
    if p['boy']:
        for tip in ((22, 4), (26, 0), (32, -1), (38, 1), (43, 6)): d.polygon([tip, (CX - 7, 10), (CX + 7, 10)], fill=hair)
        d.ellipse((23, 1, 41, 16), fill=hair)
    else:
        d.ellipse((22, 0, 42, 18), fill=hair); d.rectangle((22, 9, 42, 20), fill=hair)
    d.polygon([(25, 6), (39, 6), (39, 14), (35, 19), (29, 19), (25, 14)], fill=SKIN)
    d.line((29, 19, 35, 19), fill=SKIN_D)
    if p['boy']:
        for x in (25, 29, 34): d.polygon([(x - 1, 4), (x + 5, 4), (x + 1, 9)], fill=hair)
        d.rectangle((24, 3, 40, 5), fill=hair)
        for x, y in ((27, 3), (28, 2), (35, 2), (36, 3)): d.point((x, y), fill=hl)
        for x in (28, 31, 33, 36): d.point((x, 18), fill=SKIN_D)
    else:
        # parted to one side, tucked behind the ear with a gold pin
        d.polygon([(36, 2), (25, 3), (22, 9), (23, 14), (27, 9), (35, 5)], fill=hair)
        d.polygon([(35, 2), (41, 5), (42, 13), (39, 11), (38, 6)], fill=hair)
        d.line((24, 8, 24, 13), fill=hd); d.line((40, 7, 40, 12), fill=hd)
        for x in range(26, 33): d.point((x, 3 if x > 28 else 4), fill=WHITE if x % 3 else hl)
        d.line((37, 4, 39, 5), fill=hl)
        d.rectangle((39, 7, 40, 8), fill=TAPE)
        d.point((39, 16), fill=TAPE)
        # long, and over one shoulder
        d.polygon([(22, 8), (25, 12), (26, 20), (28, 27), (26, 34), (23, 30), (21, 20)], fill=hair)
        d.line([(23, 12), (23, 20), (25, 28)], fill=hl); d.line([(26, 19), (27, 27), (26, 33)], fill=hd)
    if mouth == 'open': d.rectangle((31, 16, 33, 17), fill=(150, 50, 70, 255))
    elif mouth == 'sleep': d.point((32, 17), fill=MOUTH)
    elif mouth == 'wobble':
        for i, y in enumerate((17, 16, 17, 16)): d.point((30 + i, y), fill=MOUTH)
    else: d.line((31, 17, 33, 17), fill=MOUTH); d.point((34, 16), fill=MOUTH)
    return outline(im)


def head(p, bar='CENSORED', mouth='smile', glitch=0, bar_tilt=0):
    """The head on its own layer, so it can bob and tilt. Neck at (CX, 30)."""
    bar = WORDS.get(p['look'], {}).get(bar, bar)
    if p['look'] == 'grown':
        im = grown_head(p, mouth)
        im.alpha_composite(shift(sticker(p, bar, glitch, bar_tilt), 0, -10))
        return im
    im = new()
    d = ImageDraw.Draw(im)
    hair, hd, hl = p['hair'], p['hair_d'], p['hair_l']
    if p['boy']:
        # spikes
        for tip in ((18, 6), (23, 1), (30, -1), (37, 0), (43, 4), (47, 10), (16, 13)):
            d.polygon([tip, (CX - 9, 16), (CX + 9, 16)], fill=hair)
        d.ellipse((19, 5, 45, 27), fill=hair)
        d.rectangle((19, 16, 21, 23), fill=hd)
        d.rectangle((43, 16, 45, 23), fill=hd)
    else:
        d.ellipse((17, 3, 47, 29), fill=hair)
        d.rectangle((17, 15, 47, 28), fill=hair)
        d.polygon([(17, 24), (15, 31), (22, 30)], fill=hair)
        d.polygon([(47, 24), (49, 31), (42, 30)], fill=hair)
        d.rectangle((20, 22, 44, 30), fill=hd)
    # face
    d.ellipse((21, 11, 43, 30), fill=SKIN)
    d.rectangle((21, 15, 43, 23), fill=SKIN)
    d.line((26, 30, 38, 30), fill=SKIN_D)
    d.rectangle((23, 26, 24, 26), fill=BLUSH)
    d.rectangle((40, 26, 41, 26), fill=BLUSH)
    if p['boy']:
        for i, x in enumerate(range(21, 44, 4)):
            d.polygon([(x - 1, 10), (x + 4, 10), (x + (1 if i % 2 else 2), 17)], fill=hair)
        d.rectangle((21, 9, 43, 12), fill=hair)
        for x, y in ((25, 6), (26, 5), (33, 4), (34, 5), (40, 7)):
            d.point((x, y), fill=hl)
            d.point((x + 1, y), fill=hl)
    else:
        # blunt fringe, side locks down past the jaw, the white gleam across the crown
        d.rectangle((20, 9, 44, 16), fill=hair)
        d.line((21, 17, 43, 17), fill=hd)
        for x in (25, 31, 38):
            d.point((x, 17), fill=SKIN)
            d.point((x, 16), fill=hd)
        d.rectangle((17, 16, 21, 28), fill=hair)
        d.rectangle((43, 16, 47, 28), fill=hair)
        d.line((21, 18, 21, 27), fill=hd)
        d.line((43, 18, 43, 27), fill=hd)
        for x in range(22, 31):
            d.point((x, 9 - (1 if 24 <= x <= 28 else 0)), fill=WHITE if x % 4 else hl)
        for x in range(34, 41):
            d.point((x, 8 + (1 if x > 37 else 0)), fill=WHITE if x % 3 else hl)
        d.line((22, 11, 28, 11), fill=hl)
        d.line((36, 11, 41, 11), fill=hl)
        for y in (19, 23):
            d.point((18, y), fill=hl)
            d.point((46, y), fill=hl)
        d.point((20, 27), fill=SILVER)
        d.point((44, 27), fill=SILVER)
        d.point((20, 29), fill=WHITE)
        d.point((44, 29), fill=WHITE)
    if p['look'] == 'edge': undercut(d, p)
    # mouth
    if mouth == 'smile' and p['look'] == 'edge' and not p['boy']:
        d.line((30, 28, 34, 28), fill=MOUTH); d.line((35, 27, 36, 26), fill=MOUTH); d.point((34, 29), fill=WHITE)   # a smirk with a tooth in it
    elif mouth == 'smile':
        d.line((31, 28, 33, 28), fill=(150, 60, 80, 255)); d.point((30, 27), fill=(150, 60, 80, 255)); d.point((34, 27), fill=(150, 60, 80, 255))
    elif mouth == 'open':
        d.rectangle((30, 27, 34, 28), fill=(150, 50, 70, 255)); d.line((31, 29, 33, 29), fill=RED)
    elif mouth == 'sleep':
        d.rectangle((31, 27, 32, 28), fill=(150, 60, 80, 255)); d.point((34, 28), fill=(150, 210, 255, 255)); d.point((34, 29), fill=(200, 235, 255, 255))
    elif mouth == 'wobble':
        for i, y in enumerate((28, 27, 28, 27, 28, 27)):
            d.point((29 + i, y), fill=(150, 60, 80, 255))
    if p['boy'] and mouth in ('smile', 'open'):
        d.rectangle((27, 26, 37, 28), fill=WHITE); d.line((28, 29, 36, 29), fill=(150, 60, 80, 255))
        for x in (29, 32, 35): d.line((x, 26, x, 28), fill=SILVER)
    outline(im)
    im.alpha_composite(sticker(p, bar, glitch, bar_tilt))
    return im


def sticker(p, bar, glitch=0, bar_tilt=0):
    """The bar, over the outline: it's stuck on, not part of her."""
    b = new(); bd = ImageDraw.Draw(b)
    ink = WHITE
    w = max(len(bar) * 4 + 3, 27)
    x0 = CX - w // 2
    bd.rectangle((x0, 18, x0 + w - 1, 24), fill=BAR)
    if p['look'] == 'edge':
        ink = tuple(min(255, c + 50) for c in p['streak'][:3]) + (255,)
        for y, n in ((18, 2), (19, 0), (20, 1), (21, 3), (22, 1), (23, 2), (24, 0)):   # torn off the roll
            bd.line((x0 - n, y, x0, y), fill=BAR); bd.line((x0 + w - 1, y, x0 + w - 1 + (3 - n), y), fill=BAR)
    elif p['look'] == 'grown':
        bd.line((x0, 24, x0 + w - 1, 24), fill=TAPE_D)
    tx = CX - (len(bar) * 4 - 1) // 2
    if glitch:
        text(b, bar, tx - glitch, 19, (80, 240, 255, 255)); text(b, bar, tx + glitch, 19, (255, 70, 160, 255))
    text(b, bar, tx, 19, ink)
    if glitch:
        strip = b.crop((0, 21, W, 23)); b.paste((0, 0, 0, 0), (0, 21, W, 23)); b.paste(strip, (glitch * 2, 21))
    if bar_tilt:
        # Stepped between letters rather than rotated: a rotated 3x5 font can't be read.
        t = new()
        for n, x in enumerate(range(x0 - 4, x0 + w + 4, 4)):
            t.paste(b.crop((x + 1, 0, x + 5, H)), (x + 1, (n - 4) * bar_tilt // 2))
        b = t
    return b


def grown_body(p, larm, rarm, legs, dy, sit):
    """Arms and legs come in the small one's coordinates; the shoulders are at 21, the hips at 35."""
    im = new(); d = ImageDraw.Draw(im)
    up = lift(p)
    coat, dark, light = p['top'], p['top_d'], p['top_l']
    if not p['boy']:   # hair down the back
        d.polygon([(24, 17 + dy), (40, 17 + dy), (42, 31 + dy), (39, 34 + dy), (36, 31 + dy), (28, 31 + dy), (25, 34 + dy), (22, 31 + dy)], fill=p['hair_d'])
    if not sit:
        swing = legs[1][1] - legs[0][1]
        for x, y in legs:
            sx = 30 if x <= CX else 34
            limb(d, [(sx, 34 + dy), (sx + (x - CX > 0) - (x - CX < 0), 41 + dy // 2), (x, y - 1)], p['legs'], p['legs_d'], 4)
            d.rectangle((x - 2, y - 4, x + 1, y + 3), fill=p['shoe']); d.rectangle((x - 3 if x < CX else x - 2, y + 2, x + 1 if x < CX else x + 2, y + 4), fill=p['shoe'])
        # the skirts of the coat, open in front and swinging a little with the step
        d.polygon([(26, 32 + dy), (31, 34 + dy), (28 + swing // 3, 44 + dy), (22 + swing // 3, 43 + dy)], fill=coat)
        d.polygon([(38, 32 + dy), (33, 34 + dy), (36 + swing // 3, 44 + dy), (42 + swing // 3, 43 + dy)], fill=dark)
        d.line((30, 35 + dy, 28 + swing // 3, 43 + dy), fill=light)
    d.polygon([(25, 21 + dy), (39, 21 + dy), (38, 34 + dy), (26, 34 + dy)], fill=coat)
    d.polygon([(30, 20 + dy), (34, 20 + dy), (33, 33 + dy), (31, 33 + dy)], fill=p['shirt'])
    d.line((29, 21 + dy, 31, 30 + dy), fill=light); d.line((35, 21 + dy, 33, 30 + dy), fill=dark)
    d.line((26, 32 + dy, 38, 32 + dy), fill=p['legs_d']); d.point((32, 32 + dy), fill=TAPE)          # the belt
    d.rectangle((36, 24 + dy, 37, 25 + dy), fill=TAPE)                                              # a badge
    if p['boy']: d.line((32, 21 + dy, 32, 28 + dy), fill=RED)
    for arm in (larm, rarm):
        if arm:
            arm = [(x, y + up) for x, y in arm]
            limb(d, arm, coat, dark, 4)
            x, y = arm[-1]
            d.rectangle((x - 1, y - 1, x + 1, y + 1), fill=SKIN)
    return outline(im)


def body(p, larm, rarm, legs=((29, 46), (35, 46)), dy=0, sit=False):
    """Torso from the neck down. Arms and legs are given as points in frame coordinates."""
    if p['look'] == 'grown': return grown_body(p, larm, rarm, legs, dy, sit)
    im = new(); d = ImageDraw.Draw(im)
    if not sit:
        for x, y in legs:
            sx = 29 if x <= CX else 35
            limb(d, [(sx, 42 + dy), (x, y)], p['legs'], p['legs_d'], 4)
            d.rectangle((x - 3, y + 1, x + 2, y + 4), fill=p['shoe'])
            d.line((x - 3, y + 4, x + 2, y + 4), fill=WHITE)
            if p['look'] == 'edge':   # boots to the shin on a thick sole, laced
                d.rectangle((x - 2, y - 2, x + 2, y + 2), fill=p['shoe']); d.rectangle((x - 4, y + 3, x + 2, y + 4), fill=(66, 64, 80, 255))
                d.point((x, y - 1), fill=SILVER); d.point((x - 1, y + 1), fill=SILVER)
    d.polygon([(26, 31 + dy), (38, 31 + dy), (40, 42 + dy), (24, 42 + dy)], fill=p['top'])
    d.rectangle((29, 31 + dy, 35, 41 + dy), fill=p['shirt'])
    d.line((25, 42 + dy, 39, 42 + dy), fill=p['legs_d'])
    if p['boy']:
        d.rectangle((26, 31 + dy, 38, 42 + dy), fill=p['top']); d.line((30, 36 + dy, 34, 36 + dy), fill=RED); d.point((32, 37 + dy), fill=RED)
    else:
        d.line((28, 32 + dy, 27, 41 + dy), fill=p['top_l']); d.line((36, 32 + dy, 37, 41 + dy), fill=p['top_d'])
        d.rectangle((28, 30 + dy, 36, 31 + dy), fill=p['top'])          # the collar
        for x in (28, 30, 32, 34, 36): d.point((x, 30 + dy), fill=SILVER)   # and its spikes
    if p['look'] == 'edge':
        # an open jacket with studs, a bolt on the shirt, a chain at the hip
        for x, y in ((26, 33), (27, 36), (38, 33), (37, 36)): d.point((x, y + dy), fill=SILVER)
        for x, y in ((34, 33), (33, 34), (32, 35), (31, 36), (32, 36), (33, 36), (33, 37), (32, 38), (31, 39)): d.point((x, y + dy), fill=WHITE)
        for x, y in ((25, 41), (26, 42), (27, 43), (29, 43), (30, 42)): d.point((x, y + dy), fill=SILVER)
    for arm in (larm, rarm):
        if arm:
            limb(d, arm, p['top'], p['top_d'], 4)
            x, y = arm[-1]
            d.rectangle((x - 1, y - 1, x + 2, y + 2), fill=SKIN)
    return outline(im)


def shift(im, dx, dy, rot=0):
    out = new()
    out.paste(im, (dx, dy))
    return out


def shadow(im, w=11):
    s = new(); d = ImageDraw.Draw(s)
    d.ellipse((CX - w, 51, CX + w, 54), fill=(0, 0, 0, 70))
    s.alpha_composite(im)
    return s


def stand(p, bob=0, **kw):
    im = new()
    im.alpha_composite(body(p, kw.get('l', [(25, 34 + bob), (21, 38 + bob), (22, 42 + bob)]), kw.get('r', [(39, 34 + bob), (42, 38 + bob), (41, 42 + bob)]), kw.get('legs', ((29, 46), (35, 46))), bob))
    im.alpha_composite(shift(head(p, kw.get('bar', 'CENSORED'), kw.get('mouth', 'smile'), kw.get('glitch', 0), kw.get('tilt', 0)), kw.get('hx', 0), bob + kw.get('hy', 0), kw.get('rot', 0)))
    return im


def star(d, x, y, col=TAPE, big=False):
    d.line((x - 1, y, x + 1, y), fill=col); d.line((x, y - 1, x, y + 1), fill=col)
    if big: d.point((x - 2, y), fill=col); d.point((x + 2, y), fill=col); d.point((x, y - 2), fill=col); d.point((x, y + 2), fill=col)


# ── Animations ──────────────────────────────────────────────────────────

def idle(p):
    out = []
    for i in range(6):
        out.append(shadow(stand(p, bob=(0, 0, 1, 1, 1, 0)[i], glitch=1 if i == 4 else 0)))
    return out


def patrol(p):
    """Loading: on her rounds with a torch."""
    out = []
    for i in range(8):
        a = i / 8 * math.tau
        bob = 1 if i % 4 in (1, 2) else 0
        step = math.sin(a)
        legs = ((29, 46 - max(0, round(step * 4))), (35, 46 - max(0, round(-step * 4))))
        hand = (44, 36 + bob)
        up = lift(p); lamp = hand[1] + up
        beam = new(); d = ImageDraw.Draw(beam)
        sweep = round(math.sin(a) * 7)
        glow, core = ((255, 80, 100, 90), (255, 150, 160, 130)) if p['look'] == 'edge' else ((255, 226, 110, 90), (255, 240, 170, 130))
        d.polygon([(hand[0] + 5, lamp), (63, lamp - 9 + sweep), (63, lamp + 9 + sweep)], fill=glow)
        d.polygon([(hand[0] + 5, lamp), (63, lamp - 4 + sweep), (63, lamp + 4 + sweep)], fill=core)
        im = stand(p, bob, legs=legs, bar=['LOADING', 'LOADING'][0], r=[(39, 34 + bob), (42, 37 + bob), hand], l=[(25, 34 + bob), (21, 38 + bob), (21 + round(step * 2), 41 + bob)])
        t = new(); td = ImageDraw.Draw(t)
        td.rectangle((hand[0], lamp - 1, hand[0] + 3, lamp + 1), fill=SILVER); td.rectangle((hand[0] + 4, lamp - 2, hand[0] + 5, lamp + 2), fill=RED if p['look'] == 'edge' else TAPE)
        outline(t)
        beam.alpha_composite(im); beam.alpha_composite(t)
        out.append(shadow(beam))
    return out


def search(p):
    out = []
    for i in range(8):
        a = i / 8 * math.tau
        gx, gy = 45 + round(math.cos(a) * 4), 24 + round(math.sin(a) * 5)
        im = stand(p, bar='HMM...' if i < 4 else 'HMM.. ', mouth='open' if i in (2, 3) else 'smile', hx=(1 if i in (0, 1, 7) else 0), r=[(39, 34), (45, 36), (gx + 3, gy + 8)])
        g = new(); d = ImageDraw.Draw(g)
        gy += lift(p)
        d.line((gx + 3, gy + 4, gx + 4, gy + 9), fill=TAPE_D, width=2)
        d.ellipse((gx - 5, gy - 5, gx + 5, gy + 5), fill=TAPE)
        d.ellipse((gx - 3, gy - 3, gx + 3, gy + 3), fill=(168, 226, 255, 235))
        d.line((gx - 2, gy - 1, gx, gy - 3), fill=WHITE)
        outline(g)
        im.alpha_composite(g)
        out.append(shadow(im))
    return out


def box(d, x, y, tape=True):
    d.rectangle((x, y, x + 13, y + 9), fill=BOX); d.rectangle((x, y, x + 13, y + 2), fill=BOX_L); d.line((x, y + 9, x + 13, y + 9), fill=BOX_D)
    if tape: d.rectangle((x + 5, y, x + 8, y + 9), fill=TAPE); d.line((x + 5, y + 9, x + 8, y + 9), fill=TAPE_D)


def catch(p):
    """Downloading: parcels drop from above and she catches them."""
    out = []
    ys = (-10, -3, 6, 14, 27, 28, 27, 27)
    for i in range(8):
        caught = i >= 4
        bob = 2 if i == 4 else 1 if i == 5 else 0
        hands = 36 + bob if caught else 30
        up = i < 4
        l = [(25, 34 + bob), (20, 36 + bob), (26, hands)] if caught else [(25, 34), (15, 32), (11, 24)]
        r = [(39, 34 + bob), (44, 36 + bob), (37, hands)] if caught else [(39, 34), (49, 32), (52, 24)]
        im = new()
        im.alpha_composite(stand(p, bob, l=l, r=r, bar='GOT IT!' if caught else 'COMING', mouth='open'))
        b = new(); d = ImageDraw.Draw(b)
        box(d, CX - 7, (31 + bob + lift(p)) if caught else ys[i] - 8 + (lift(p) if i == 3 else 0))
        outline(b)
        if not caught:
            for k in (-4, 0, 4): d.line((CX + k, ys[i] - 14, CX + k, ys[i] - 11), fill=(255, 255, 255, 130))
        im.alpha_composite(b)
        if i == 4:
            sd = ImageDraw.Draw(im); star(sd, 14, 30); star(sd, 50, 29)
        out.append(shadow(im))
    return out


def sleep(p):
    """Nothing here: asleep at the kotatsu."""
    out = []
    for i in range(8):
        dy = (0, 0, 1, 1, 1, 1, 0, 0)[i]
        im = new()
        grown = p['look'] == 'grown'
        if grown:   # shoulders and all, slumped over the table
            im.alpha_composite(body(p, None, None, dy=22 + dy, sit=True))
        im.alpha_composite(shift(head(p, 'ZZZ', 'sleep', bar_tilt=1), -2, (21 if grown else 11) + dy))
        k = new(); d = ImageDraw.Draw(k)
        d.polygon([(9, 44), (55, 44), (62, 54), (2, 54)], fill=RED)
        for x in range(4, 62, 6):
            d.line((x + (3 if x < 32 else -2), 45, x, 54), fill=(200, 48, 74, 255))
        d.line((3, 53, 61, 53), fill=PAPER)
        d.rectangle((7, 41, 57, 44), fill=BOX_L); d.line((7, 44, 57, 44), fill=BOX_D)
        d.ellipse((46, 36, 52, 41), fill=(255, 160, 60, 255)); d.point((49, 36), fill=(90, 160, 70, 255)); d.point((48, 38), fill=(255, 205, 130, 255))
        outline(k)
        im.alpha_composite(k)
        d = ImageDraw.Draw(im)
        limb(d, [(18, 40), (24, 41)], p['top'], p['top_d'], 3)
        for n in range(3):
            t = (i + n * 3) % 9
            if t < 7: text(im, 'Z', 47 + t // 2 + n, max(0, 18 - t * 2 - n), WHITE if t < 5 else (250, 248, 255, 130))
        out.append(im)
    return out


def error(p):
    """Something broke: sat down hard, seeing stars, the bar knocked loose."""
    out = []
    for i in range(8):
        a = i / 8 * math.tau
        sway = round(math.sin(a) * 1.4)
        im = new(); d = ImageDraw.Draw(im)
        limb(d, [(29, 48), (22, 50), (17, 48)], p['legs'], p['legs_d'], 4); limb(d, [(35, 48), (42, 50), (47, 48)], p['legs'], p['legs_d'], 4)
        d.rectangle((13, 45, 17, 50), fill=p['shoe']); d.rectangle((47, 45, 51, 50), fill=p['shoe'])
        outline(im)
        low = 16 if p['look'] == 'grown' else 8
        fall = -lift(p)   # sitting, a grown-up's hands are on the floor too
        im.alpha_composite(body(p, [(25, 42 + fall // 2), (21, 46 + fall), (22, 50 + fall)], [(39, 42 + fall // 2), (43, 46 + fall), (42, 50 + fall)], dy=low, sit=True))
        im.alpha_composite(shift(head(p, 'ERROR', 'wobble', glitch=2 if i in (2, 6) else 0, bar_tilt=1), sway, low + 1))
        d = ImageDraw.Draw(im)
        for n in range(3):
            b = a + n * math.tau / 3
            x, y = CX + sway + round(math.cos(b) * (13 if fall else 17)), (15 if fall else 8) + round(math.sin(b) * 4)
            if math.sin(b) > -0.7: star(d, x, y, TAPE if n else WHITE, big=n == 0)
        drop = (i * 2) % 12
        d.rectangle((50, 18 + drop, 51, 20 + drop), fill=(140, 210, 255, 255)); d.point((50, 17 + drop), fill=(140, 210, 255, 255))
        out.append(im)
    return out


def cheer(p):
    """Done."""
    out = []
    conf = [(8, 4, RED), (14, 14, TAPE), (52, 6, (120, 220, 255, 255)), (57, 18, RED), (6, 24, (160, 240, 170, 255)), (58, 30, TAPE), (20, 1, (120, 220, 255, 255)), (46, 1, (200, 150, 255, 255))]
    for i in range(8):
        jump = (0, 1, -3, -6, -7, -5, -1, 1)[i]
        if p['look'] == 'grown': jump = (1, 1, 1, 0, 0, 0, 1, 1)[i]   # up on their toes; there's no more room above, nor need
        im = stand(p, 0, l=[(25, 34), (15, 30), (10, 21)], r=[(39, 34), (49, 30), (53, 21)], bar='NICE!', mouth='open',
                   legs=((28, 46), (36, 46)) if jump >= 0 else ((26, 44), (38, 45)))
        lifted = shift(im, 0, jump)
        base = shadow(new(), 11 + min(0, jump) // 2)
        base.alpha_composite(lifted)
        d = ImageDraw.Draw(base)
        for n, (x, y, c) in enumerate(conf):
            yy = (y + i * 3 + n * 2) % 44
            d.rectangle((x, yy, x + (1 if (i + n) % 2 else 0), yy + 1), fill=c)
        out.append(base)
    return out


def read(p):
    out = []
    for i in range(8):
        bob = 1 if i in (3, 4, 5) else 0
        im = stand(p, bob, bar='READING', l=[(25, 34 + bob), (21, 38 + bob), (24, 38 + bob)], r=[(39, 34 + bob), (43, 38 + bob), (39, 38 + bob)])
        b = new(); d = ImageDraw.Draw(b)
        y = 33 + bob + lift(p)
        d.polygon([(20, y - 1), (31, y + 1), (31, y + 11), (20, y + 9)], fill=RED)
        d.polygon([(44, y - 1), (33, y + 1), (33, y + 11), (44, y + 9)], fill=(214, 60, 84, 255))
        d.line((32, y + 1, 32, y + 11), fill=PAPER)
        d.rectangle((23, y + 2, 28, y + 5), fill=PAPER); d.rectangle((24, y + 3, 27, y + 4), fill=INK)
        d.rectangle((36, y + 3, 41, y + 3), fill=PAPER); d.rectangle((36, y + 5, 40, y + 5), fill=PAPER)
        if i in (5, 6, 7):
            x = (38, 32, 26)[i - 5]
            d.polygon([(32, y + 1), (x, y - 4), (x, y + 4), (32, y + 9)], fill=PAPER)
        outline(b); im.alpha_composite(b)
        out.append(shadow(im))
    return out


def watch(p):
    """Watch party: headphones, popcorn, the light of the screen."""
    out = []
    for i in range(8):
        bob = 1 if i in (2, 3, 6, 7) else 0
        reach = i in (3, 4)
        im = stand(p, bob, bar=('HYPE', 'HYPE!', 'HYPE!!', 'HYPE!')[i // 2], mouth='open' if i in (4, 5) else 'smile',
                   l=[(25, 34 + bob), (21, 38 + bob), (26, 39 + bob)], r=[(39, 34 + bob), (44, 33 + bob), (39, 28 + bob)] if i in (4, 5) else [(39, 34 + bob), (43, 38 + bob), (38, 34 + bob)])
        h = new(); d = ImageDraw.Draw(h)
        cans, cans_d = (p['streak'], p['streak_d']) if p['look'] == 'edge' else (TAPE, TAPE_D)
        if p['look'] == 'grown':
            d.arc((17, 0 + bob, 47, 24 + bob), 190, 350, fill=cans, width=1)
            d.rectangle((15, 7 + bob, 18, 14 + bob), fill=cans); d.rectangle((46, 7 + bob, 49, 14 + bob), fill=cans)
        else:
            d.arc((16, 1 + bob, 48, 33 + bob), 190, 350, fill=cans, width=2)
            d.rectangle((13, 16 + bob, 17, 26 + bob), fill=cans); d.rectangle((47, 16 + bob, 51, 26 + bob), fill=cans)
            d.line((13, 26 + bob, 17, 26 + bob), fill=cans_d); d.line((47, 26 + bob, 51, 26 + bob), fill=cans_d)
        outline(h); im.alpha_composite(h)
        b = new(); d = ImageDraw.Draw(b)
        y = 38 + bob + lift(p)
        d.polygon([(25, y), (38, y), (36, y + 10), (27, y + 10)], fill=WHITE)
        for x in (27, 31, 35): d.line((x, y, x + (1 if x < 31 else -1 if x > 31 else 0), y + 10), fill=RED, width=2)
        for x, yy in ((25, y - 2), (28, y - 3), (31, y - 4), (34, y - 3), (36, y - 2)): d.rectangle((x, yy, x + 2, yy + 2), fill=PAPER); d.point((x + 1, yy), fill=TAPE)
        outline(b); im.alpha_composite(b)
        d = ImageDraw.Draw(im)
        if i in (5, 6): d.rectangle((44, 24 - i + lift(p), 45, 25 - i + lift(p)), fill=PAPER)
        out.append(shadow(im))
    return out


ANIMATIONS = [('Idle', idle), ('Patrol', patrol), ('Search', search), ('Catch', catch), ('Sleep', sleep), ('Error', error), ('Cheer', cheer), ('Read', read), ('Watch', watch)]


def sheet(p):
    rows = [f(p) for _, f in ANIMATIONS]
    im = Image.new('RGBA', (W * max(map(len, rows)), H * len(rows)), (0, 0, 0, 0))
    for y, row in enumerate(rows):
        for x, fr in enumerate(row):
            im.paste(fr, (x * W, y * H))
    return im


if __name__ == '__main__':
    here = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', 'Sentrychan.UI', 'Assets', 'Sprites')
    os.makedirs(here, exist_ok=True)
    people = {'sentrychan': CHAN, 'sentrykun': KUN} | {f'guest{i + 1}': g for i, g in enumerate(GUESTS)}
    sheets = {name + ('' if look == 'small' else '-' + look): sheet(dressed(p, look)) for look in ('small', 'edge', 'grown') for name, p in people.items()}
    for name, im in sheets.items():
        im.save(os.path.join(here, name + '.png'), optimize=True)
    if len(sys.argv) > 1:
        # One frame of every pose for each of them; the guests stand idle at the bottom.
        z, who = 4, [n for n in sheets if not n.startswith('guest')]
        out = Image.new('RGB', (len(ANIMATIONS) * W * z, (len(who) + 3) * H * z), (35, 30, 53))
        put = lambda name, pose, frame, x, y: (lambda f: out.paste(f, (x * W * z, y * H * z), f))(sheets[name].crop((frame * W, pose * H, frame * W + W, pose * H + H)).resize((W * z, H * z), Image.NEAREST))
        for y, name in enumerate(who):
            for x in range(len(ANIMATIONS)): put(name, x, 5 if ANIMATIONS[x][0] == 'Catch' else 3, x, y)
        for y, look in enumerate(('', '-edge', '-grown')):
            for x in range(len(GUESTS)): put(f'guest{x + 1}{look}', 0, 0, x, len(who) + y)
        out.save(sys.argv[1])
