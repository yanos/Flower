# Builds Flower's navigation glyphs (NavIcon*Geometry in Flower/App.axaml).
# pip install skia-python; python3 build.py  -> geoms.json + preview.png

import re, skia, json, sys
SW = 2.0      # stroke width on the 24 grid, before scaling
S = 1.08      # scale about the centre so glyphs reach ~1..23

def parse(d):
    p = skia.Path(); toks = re.findall(r'[MLHVACZ]|-?\d*\.?\d+', d); i = 0; cx = cy = 0
    def n():
        nonlocal i; i += 1; return float(toks[i-1])
    cmd = None
    while i < len(toks):
        if re.match(r'[A-Z]', toks[i]): cmd = toks[i]; i += 1
        if cmd == 'M': cx, cy = n(), n(); p.moveTo(cx, cy); cmd = 'L'
        elif cmd == 'L': cx, cy = n(), n(); p.lineTo(cx, cy)
        elif cmd == 'H': cx = n(); p.lineTo(cx, cy)
        elif cmd == 'V': cy = n(); p.lineTo(cx, cy)
        elif cmd == 'C': a=[n() for _ in range(6)]; p.cubicTo(*a); cx, cy = a[4], a[5]
        elif cmd == 'A':
            rx, ry, rot, la, sw, x, y = [n() for _ in range(7)]
            p.arcTo(rx, ry, rot, skia.Path.kLarge_ArcSize if la else skia.Path.kSmall_ArcSize,
                    skia.PathDirection.kCW if sw else skia.PathDirection.kCCW, x, y); cx, cy = x, y
        elif cmd == 'Z': p.close()
    return p

def circle(x, y, r): p = skia.Path(); p.addCircle(x, y, r); return p
def rrect(l, t, r, b, rad): p = skia.Path(); p.addRRect(skia.RRect.MakeRectXY(skia.Rect(l, t, r, b), rad, rad)); return p

def arc(r, a0, a1, cx=12, cy=12):
    p = skia.Path(); p.addArc(skia.Rect(cx-r, cy-r, cx+r, cy+r), a0, a1-a0); return p
def ring(x, y, ro, ri): return skia.Op(circle(x, y, ro), circle(x, y, ri), skia.kDifference_PathOp)

def stroked(p, fill=False, butt=False):
    paint = skia.Paint(Style=skia.Paint.kStrokeAndFill_Style if fill else skia.Paint.kStroke_Style, StrokeWidth=SW,
                       StrokeCap=skia.Paint.kButt_Cap if butt else skia.Paint.kRound_Cap, StrokeJoin=skia.Paint.kRound_Join)
    out = skia.Path(); paint.getFillPath(p, out, None, 16); return out

ICONS = {
 'Home': [('s', parse('M3.5,10.2 L12,3.4 L20.5,10.2 V19 A2,2 0 0 1 18.5,21 H15 V15.5 A1.5,1.5 0 0 0 13.5,14 H10.5 A1.5,1.5 0 0 0 9,15.5 V21 H5.5 A2,2 0 0 1 3.5,19 Z'))],
 'Songs': [('s', parse('M8.6,18 V5.6 L20.2,3.4 V15.8')), ('f', circle(5.9, 18, 2.9)), ('f', circle(17.5, 15.8, 2.9))],
 'Albums': [('s', circle(12, 12, 9.4)), ('s', arc(6.2, 195, 255)), ('s', arc(6.2, 15, 75)), ('f', ring(12, 12, 3.3, 1.1))],
 'Artists': [('s', circle(12, 7.6, 4.1)), ('s', parse('M4.2,21 V20.2 A6,6 0 0 1 10.2,14.2 H13.8 A6,6 0 0 1 19.8,20.2 V21'))],
 'Playlists': [('s', rrect(3.5, 7.5, 16.5, 20.5, 2.6)), ('s', parse('M7.5,3.5 H18 A2.5,2.5 0 0 1 20.5,6 V16.5')),
               ('f', circle(8.4, 16.4, 1.9)), ('s', parse('M10.3,16.4 V11.2 L12.8,12'))],
 'Queue': [('sf', parse('M3.6,4 L8.8,7.2 L3.6,10.4 Z')), ('s', parse('M12.8,7.2 H20.5')),
           ('s', parse('M3.6,13.5 H20.5')), ('s', parse('M3.6,19.8 H20.5'))],
 'History': [('s', parse('M3.2,12 A8.8,8.8 0 1 0 6.1,5.5 L2.9,8.1')), ('s', parse('M2.9,3.6 V8.1 H7.4')), ('s', parse('M12,7.4 V12 L15.2,14'))],
 'Search': [('s', circle(10.4, 10.4, 7.1)), ('b', parse('M15.95,15.95 L20.9,20.9')), ('f', circle(20.9, 20.9, 1))],
}

import math
def star(cx, cy, ro, ri, n=5, rot=-90):
    p = skia.Path()
    for k in range(2*n):
        r = ro if k % 2 == 0 else ri; a = math.radians(rot + k*180/n)
        (p.moveTo if k == 0 else p.lineTo)(cx + r*math.cos(a), cy + r*math.sin(a))
    p.close(); return p
def sparkle(cx, cy, r, w):
    # four-point star with concave sides
    return parse(f'M{cx},{cy-r} C{cx+w*0.25},{cy-w} {cx+w},{cy-w*0.25} {cx+r},{cy} C{cx+w},{cy+w*0.25} {cx+w*0.25},{cy+w} {cx},{cy+r} C{cx-w*0.25},{cy+w} {cx-w},{cy+w*0.25} {cx-r},{cy} C{cx-w},{cy-w*0.25} {cx-w*0.25},{cy-w} {cx},{cy-r} Z')
def gear(cx, cy, ro, ri, teeth=8, tw=0.42):
    p = skia.Path(); step = 2*math.pi/teeth; pts = []
    for k in range(teeth):
        a = k*step
        for da, r in [(-step/2 + 0.08, ri), (-tw/2 - 0.06, ri), (-tw/2 + 0.04, ro), (tw/2 - 0.04, ro), (tw/2 + 0.06, ri)]:
            pts.append((cx + r*math.cos(a+da), cy + r*math.sin(a+da)))
    p.moveTo(*pts[0])
    for q in pts[1:]: p.lineTo(*q)
    p.close(); return p
NOTE = [('f', circle(9.9, 15.6, 2.3)), ('s', parse('M12.2,15.6 V8 L15.8,9.1'))]
EXTRA = {
 'Playlist': [('s', rrect(3.5, 3.5, 20.5, 20.5, 3.4))] + NOTE,
 'SmartPlaylist': [('s', rrect(3.5, 3.5, 20.5, 20.5, 3.4)), ('sf', star(12, 12.4, 5.4, 2.5))],
 'VibePlaylist': [('s', sparkle(10.4, 13.4, 7.6, 2.6)), ('sf', sparkle(18.6, 5.4, 3.0, 1.0))],
 'Folder': [('s', parse('M3.2,7.2 A2.2,2.2 0 0 1 5.4,5 H9.3 L11.5,7.3 H18.6 A2.2,2.2 0 0 1 20.8,9.5 V17.8 A2.2,2.2 0 0 1 18.6,20 H5.4 A2.2,2.2 0 0 1 3.2,17.8 Z'))],
 'Duplicates': [('s', rrect(3.5, 8, 16, 20.5, 2.6)), ('s', parse('M8,5.4 A2.4,2.4 0 0 1 10.4,3 H18.1 A2.4,2.4 0 0 1 20.5,5.4 V13.1 A2.4,2.4 0 0 1 18.1,15.5'))],
 'Settings': [('s', gear(12, 12, 9.6, 7.0)), ('s', circle(12, 12, 2.9))],
 'Server': [('s', rrect(3.5, 3.8, 20.5, 11, 2.4)), ('s', rrect(3.5, 13, 20.5, 20.2, 2.4)),
            ('f', circle(7.4, 7.4, 1.2)), ('f', circle(7.4, 16.6, 1.2))],
}
ICONS.update(EXTRA)

def build(parts):
    b = skia.OpBuilder()
    for kind, p in parts:
        q = stroked(p, butt=True) if kind == 'b' else stroked(p, True) if kind == 'sf' else stroked(p) if kind == 's' else skia.Path(p)
        b.add(q, skia.kUnion_PathOp)
    r = b.resolve()
    m = skia.Matrix(); m.setScaleTranslate(S, S, 12 - 12*S, 12 - 12*S); r.transform(m)
    return r

def f(v): s = f'{v:.2f}'.rstrip('0').rstrip('.'); return '0' if s == '-0' else s
def to_svg(p):
    out = []
    for verb, pts in p:
        if verb == skia.Path.kMove_Verb: out.append(f'M{f(pts[0].x())},{f(pts[0].y())}')
        elif verb == skia.Path.kLine_Verb: out.append(f'L{f(pts[1].x())},{f(pts[1].y())}')
        elif verb == skia.Path.kQuad_Verb: out.append(f'Q{f(pts[1].x())},{f(pts[1].y())} {f(pts[2].x())},{f(pts[2].y())}')
        elif verb == skia.Path.kCubic_Verb: out.append('C' + ' '.join(f'{f(q.x())},{f(q.y())}' for q in pts[1:4]))
        elif verb == skia.Path.kClose_Verb: out.append('Z')
        else: raise Exception(verb)
    return ''.join(out)

def noconics(p):
    # rebuild with conics as quads
    q = skia.Path(); it = skia.Path.Iter(p, False)
    while True:
        verb, pts = it.next()
        if verb == skia.Path.kDone_Verb: break
        if verb == skia.Path.kMove_Verb: q.moveTo(pts[0])
        elif verb == skia.Path.kLine_Verb: q.lineTo(pts[1])
        elif verb == skia.Path.kQuad_Verb: q.quadTo(pts[1], pts[2])
        elif verb == skia.Path.kCubic_Verb: q.cubicTo(pts[1], pts[2], pts[3])
        elif verb == skia.Path.kConic_Verb:
            quads = skia.Path.ConvertConicToQuads(pts[0], pts[1], pts[2], it.conicWeight(), 2)
            for k in range(1, len(quads), 2): q.quadTo(quads[k], quads[k+1])
        elif verb == skia.Path.kClose_Verb: q.close()
    q.setFillType(p.getFillType()); return q

res = {}
for name, parts in ICONS.items():
    p = noconics(build(parts)); res[name] = (p, to_svg(p))
    b = p.computeTightBounds(); print(f'{name:10s} x {b.left():.1f}-{b.right():.1f}  y {b.top():.1f}-{b.bottom():.1f}  fill={p.getFillType()}', file=sys.stderr)
json.dump({k: v[1] for k, v in res.items()}, open('geoms.json', 'w'), indent=1)

# preview: a bar like the app's
order = list(ICONS)
Z = 3; W = 72*len(order)*Z; H = 90*Z
surf = skia.Surface(W, H); c = surf.getCanvas(); c.clear(skia.Color(245, 242, 240))
font = skia.Font(skia.Typeface('Helvetica'), 12*Z)
for i, name in enumerate(order):
    x0 = (i*72 + 24)*Z; y0 = 22*Z
    if i == 0:
        c.drawRRect(skia.RRect.MakeRectXY(skia.Rect(x0-14*Z, y0-12*Z, x0+38*Z, y0+44*Z), 14*Z, 14*Z), skia.Paint(Color=skia.Color(232, 222, 218)))
    col = skia.Color(30, 26, 24) if i == 0 else skia.Color(110, 100, 96)
    c.save(); c.translate(x0, y0); c.scale(Z, Z); c.drawPath(res[name][0], skia.Paint(Color=col, AntiAlias=True)); c.restore()
    w = font.measureText(name); c.drawString(name, x0 + 12*Z - w/2, y0 + 40*Z, font, skia.Paint(Color=col, AntiAlias=True))
surf.makeImageSnapshot().save('preview.png')
