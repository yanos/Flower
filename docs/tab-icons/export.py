# Flower app icon in every size each head uses.
# pip install skia-python pillow; python3 export.py [light|dark] [outdir]
import sys, io
exec(open('appicon.py').read())
from PIL import Image
theme = sys.argv[1] if len(sys.argv) > 1 else 'light'
out = sys.argv[2] if len(sys.argv) > 2 else 'appicon-out'
import os; os.makedirs(out, exist_ok=True)
def pil(img): return Image.open(io.BytesIO(bytes(img.encodeToData())))
pil(square(1024, theme)).convert('RGB').save(f'{out}/icon-1024.png')                 # iOS: full bleed, no alpha
for n, px in [(16,16),(16,32),(32,32),(32,64),(128,128),(128,256),(256,256),(256,512),(512,512),(512,1024)]:
    name = f'icon_{n}x{n}' + ('@2x' if px != n else '') + '.png'
    pil(mac(px, theme)).save(f'{out}/{name}')
pil(square(512, theme, rounded=True, alpha=True)).save(f'{out}/flower-icon.png')     # window icon, Dock source
ico = [pil(square(s, theme, rounded=True, alpha=True)) for s in [256,128,64,48,32,24,16]]
ico[0].save(f'{out}/flower-icon.ico', sizes=[(i.width, i.height) for i in ico], append_images=ico[1:])
# Android drawable: the flower alone, as before
surf = skia.Surface(432, 432); c = surf.getCanvas(); c.clear(skia.ColorTRANSPARENT)
draw_flower(c, 216, 216, 432*0.80, CRIMSON, weight(432)[0]); pil(surf.makeImageSnapshot()).save(f'{out}/Icon.png')
pil(square(256, theme)).convert('RGB').save(f'{out}/favicon.png')
print(sorted(os.listdir(out)))
