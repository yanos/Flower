# Flower's app icon: a tulip, one flat shape on one flat colour.
# export.py draws it in every size and place the heads use.
import pathlib, re
import skia

REPO = pathlib.Path(__file__).resolve().parents[2]
# the tile is the app's accent, which is the same in both themes
TILE = re.search(r'x:Key="PaletteAccent">(#[0-9A-Fa-f]{6})<', (REPO/'Flower/Theme.axaml').read_text()).group(1)
INK = '#F5F4F4'
CORNER = 0.2237   # tile corner radius / tile side, Apple's ratio

# On a 100 grid. Stroked as well as filled, in the same colour: the stroke is what rounds the tips.
TULIP = ('M19,30 C28,31 35,36 39,43 C41,34 45,26 50,20 C55,26 59,34 61,43 C65,36 72,31 81,30 '
         'C79,37 81,48 77,60 C73,73 63,80 50,80 C37,80 27,73 23,60 C19,48 21,37 19,30 Z')
STROKE = 7

def colour(h, a=0xFF): return skia.Color(int(h[1:3], 16), int(h[3:5], 16), int(h[5:7], 16), a)

def tulip_path():
    p = skia.Path(); toks = TULIP.replace(',', ' ').split(); i = 0
    while i < len(toks):
        cmd, n = toks[i][0], {'M': 2, 'C': 6, 'Z': 0}[toks[i][0]]
        a = [float(t.lstrip('MC')) for t in toks[i:i + n]]
        i += max(n, 1)
        if cmd == 'M': p.moveTo(*a)
        elif cmd == 'C': p.cubicTo(*a)
        else: p.close()
    return p

def draw(c, x, y, side, radius):
    # the tile, and the tulip on it
    c.drawRoundRect(skia.Rect(x, y, x + side, y + side), radius, radius, skia.Paint(Color=colour(TILE), AntiAlias=True))
    c.save(); c.translate(x, y); c.scale(side/100, side/100)
    c.drawPath(tulip_path(), skia.Paint(Color=colour(INK), AntiAlias=True, Style=skia.Paint.kStrokeAndFill_Style,
                                        StrokeWidth=STROKE, StrokeJoin=skia.Paint.kRound_Join))
    c.restore()

def canvas(px):
    surf = skia.Surface(px, px); c = surf.getCanvas(); c.clear(skia.ColorTRANSPARENT)
    return surf, c

def square(px, rounded=True):
    surf, c = canvas(px); draw(c, 0, 0, px, px*CORNER if rounded else 0)
    return surf.makeImageSnapshot()

def mac(px):
    # Apple's grid: an 824/1024 tile, centred, with a soft shadow below
    surf, c = canvas(px); t = px*824/1024; o = (px - t)/2; r = t*CORNER
    sh = skia.Paint(AntiAlias=True, Color=colour('#000000', 0x4D),
                    MaskFilter=skia.MaskFilter.MakeBlur(skia.kNormal_BlurStyle, max(0.5, px*10/1024)))
    c.drawRoundRect(skia.Rect(o, o + px*10/1024, o + t, o + t + px*10/1024), r, r, sh)
    draw(c, o, o, t, r)
    return surf.makeImageSnapshot()

def tulip(px):
    # the tulip alone, in the tile's colour, for a launch screen
    surf, c = canvas(px); c.scale(px/100, px/100)
    c.drawPath(tulip_path(), skia.Paint(Color=colour(TILE), AntiAlias=True, Style=skia.Paint.kStrokeAndFill_Style,
                                        StrokeWidth=STROKE, StrokeJoin=skia.Paint.kRound_Join))
    return surf.makeImageSnapshot()

def android_vector(size, scale, fill):
    # The tulip alone as an Android vector drawable, centred on a square of `size` dp.
    # Android wants a colour per path, so the stroke repeats the fill.
    d = (size - 100*scale)/2
    return f'''<?xml version="1.0" encoding="utf-8"?>
<!-- Written by docs/tab-icons/export.py. -->
<vector xmlns:android="http://schemas.android.com/apk/res/android"
        android:width="{size}dp"
        android:height="{size}dp"
        android:viewportWidth="{size}"
        android:viewportHeight="{size}">
  <group android:scaleX="{scale}" android:scaleY="{scale}"
         android:translateX="{d:g}" android:translateY="{d:g}">
    <path android:pathData="{TULIP}"
          android:fillColor="{fill}"
          android:strokeColor="{fill}"
          android:strokeWidth="{STROKE}"
          android:strokeLineJoin="round" />
  </group>
</vector>
'''
