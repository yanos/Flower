import skia, math
exec(open('build.py').read().split('res = {}')[0])
SW = 1.35
def rot(p, deg):
    q = skia.Path(p); m = skia.Matrix(); m.setRotate(deg, 12, 12); q.transform(m); return q
# one petal, axis pointing up from the centre (12,12)
PETAL = parse('M10.25,9.1 C5.6,7.0 6.4,0.9 12,0.9 C17.6,0.9 18.4,7.0 13.75,9.1')
STAMEN = parse('M12,9.5 V5.4')
def glyph(petal_tip=0.9, sw=None, stamen='spike'):
    global SW
    if sw: SW = sw
    closed = skia.Path(PETAL); closed.lineTo(12, 12); closed.close()
    b = skia.OpBuilder()
    for k in range(5): b.add(rot(closed, k*72), skia.kUnion_PathOp)
    outer = b.resolve()
    parts = [stroked(outer)]
    # where two petals meet: the last point inside the outline along the ray between them
    ang = math.radians(-90 + 36); r = 12.0
    while not outer.contains(12 + r*math.cos(ang), 12 + r*math.sin(ang)): r -= 0.05
    for k in range(5):
        parts.append(stroked(rot(parse(f'M12,9 V{12 - r}'), 36 + k*72)))
        if stamen == 'spike': parts.append(stroked(rot(parse('M12,9 V6.3'), k*72)))
        elif stamen == 'dot': parts.append(rot(circle(12, 12 - 5.6, 0.85), k*72))
    parts.append(circle(12, 12, 3.0))
    ob = skia.OpBuilder()
    for p in parts: ob.add(p, skia.kUnion_PathOp)
    return noconics(ob.resolve())
if __name__ == '__main__':
    g = glyph(); bb = g.computeTightBounds(); print(bb.left(), bb.top(), bb.right(), bb.bottom())
    s = skia.Surface(480, 480); c = s.getCanvas(); c.clear(skia.ColorWHITE); c.scale(20, 20)
    c.drawPath(g, skia.Paint(Color=skia.Color(0xA3,0x20,0x3A), AntiAlias=True)); s.makeImageSnapshot().save('g.png')
