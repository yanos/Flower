# Flower's app icon: the plum blossom drawn in the navigation icons' language
# (round-ended lines of one weight, solid heart). Rendered straight to pixels.
import skia, math, os, sys
exec(open('flower.py').read().split("def glyph(")[0])
CRIMSON = skia.Color(0xA3, 0x20, 0x3A)

def petal_outline():
    closed = skia.Path(PETAL); closed.close()
    b = skia.OpBuilder()
    for k in range(5): b.add(rot(closed, k*72), skia.kUnion_PathOp)
    b.add(circle(12, 12, 3.6), skia.kUnion_PathOp)
    outer = b.resolve()
    ang = math.radians(-90 + 36); r = 12.0
    while not outer.contains(12 + r*math.cos(ang), 12 + r*math.sin(ang)): r -= 0.02
    return outer, r

OUTER, NOTCH = petal_outline()
_b = OUTER.computeTightBounds(); DY = 12 - (_b.top() + _b.bottom())/2   # centre the flower by its bounds

def draw_flower(c, cx, cy, span, color, sw):
    # span: px the 24-unit glyph box covers; sw: line weight in glyph units
    c.save(); s = span/24; c.translate(cx - 12*s, cy - 12*s + DY*s); c.scale(s, s)
    p = skia.Paint(Color=color, AntiAlias=True, Style=skia.Paint.kStroke_Style, StrokeWidth=sw,
                   StrokeCap=skia.Paint.kRound_Cap, StrokeJoin=skia.Paint.kRound_Join)
    # the outline only away from the heart, where petals meet it the spokes take over
    c.save(); c.clipPath(circle(12, 12, 4.6), skia.ClipOp.kDifference, True); c.drawPath(OUTER, p); c.restore()
    for k in range(5):
        a = math.radians(-90 + 36 + k*72)
        c.drawLine(12 + 2.5*math.cos(a), 12 + 2.5*math.sin(a), 12 + NOTCH*math.cos(a), 12 + NOTCH*math.sin(a), p)
    c.drawCircle(12, 12, 3.0 + (sw - 1.35)*0.6, skia.Paint(Color=color, AntiAlias=True))
    c.restore()

def tile_paint(theme, top, bottom):
    cols = {'light': [skia.Color(0xFF,0xFF,0xFF), skia.Color(0xF3,0xEE,0xEB)],
            'dark':  [skia.Color(0xB8,0x2A,0x45), skia.Color(0x8E,0x1C,0x30)]}[theme]
    return skia.Paint(AntiAlias=True, Shader=skia.GradientShader.MakeLinear([(0, top), (0, bottom)], cols))

def ink(theme): return CRIMSON if theme == 'light' else skia.ColorWHITE

def weight(px):
    # heavier lines and a bigger flower when the icon is small, so it still reads at 16px
    t = min(1, max(0, (px - 24) / (128 - 24)))
    return 2.2 - 0.7*t, 0.80 - 0.15*t   # line weight in glyph units, flower span / tile

def square(px, theme, rounded=False, alpha=False):
    surf = skia.Surface(px, px); c = surf.getCanvas(); c.clear(skia.ColorTRANSPARENT if alpha else skia.ColorWHITE)
    rect = skia.Rect(0, 0, px, px); bg = tile_paint(theme, 0, px)
    if rounded: c.drawRRect(skia.RRect.MakeRectXY(rect, px*0.2237, px*0.2237), bg)
    else: c.drawRect(rect, bg)
    sw, span = weight(px); draw_flower(c, px/2, px/2, px*span, ink(theme), sw)
    return surf.makeImageSnapshot()

def mac(px, theme):
    # Apple's grid: an 824/1024 tile, centred, with a soft shadow below
    surf = skia.Surface(px, px); c = surf.getCanvas(); c.clear(skia.ColorTRANSPARENT)
    t = px*824/1024; o = (px - t)/2; rect = skia.Rect(o, o, o + t, o + t)
    rr = skia.RRect.MakeRectXY(rect, t*0.2237, t*0.2237)
    sh = skia.Paint(AntiAlias=True, Color=skia.Color(0, 0, 0, 0x4D),
                    MaskFilter=skia.MaskFilter.MakeBlur(skia.kNormal_BlurStyle, max(0.5, px*10/1024)))
    c.save(); c.translate(0, px*10/1024); c.drawRRect(rr, sh); c.restore()
    c.drawRRect(rr, tile_paint(theme, o, o + t))
    sw, span = weight(t); draw_flower(c, px/2, px/2, t*span, ink(theme), sw)
    return surf.makeImageSnapshot()

def glyph_only(px, theme='light'):
    surf = skia.Surface(px, px); c = surf.getCanvas(); c.clear(skia.ColorTRANSPARENT)
    sw, _ = weight(px); draw_flower(c, px/2, px/2, px*0.86, ink(theme), sw)
    return surf.makeImageSnapshot()
