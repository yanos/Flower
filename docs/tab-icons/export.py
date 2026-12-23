# Writes the app icon into every head, in every size each one uses.
# pip install skia-python pillow; python3 docs/tab-icons/export.py
import io, re
from PIL import Image
from appicon import INK, REPO, TILE, android_vector, mac, square, tulip

def pil(img): return Image.open(io.BytesIO(bytes(img.encodeToData())))
def out(path):
    p = REPO/path; p.parent.mkdir(parents=True, exist_ok=True); return p

# iOS rounds the corners itself, and refuses an alpha channel
pil(square(1024, rounded=False)).convert('RGB').save(out('Flower.iOS/Resources/Assets.xcassets/AppIcon.appiconset/icon-1024.png'))
# the tulip on LaunchScreen.xib, which lays it out at 320 points
for x in (1, 2, 3):
    pil(tulip(320*x)).save(out(f'Flower.iOS/Resources/Assets.xcassets/LaunchTulip.imageset/tulip@{x}x.png'))

for n in (16, 32, 128, 256, 512):
    for px, suffix in ((n, ''), (2*n, '@2x')):
        pil(mac(px)).save(out(f'Flower.MacOS/Resources/Assets.xcassets/AppIcon.appiconset/icon_{n}x{n}{suffix}.png'))

# window icon, the About box, and what MacDockIcon starts from
pil(square(512)).save(out('Flower/Assets/flower-icon.png'))
ico = [pil(square(s)) for s in (256, 128, 64, 48, 32, 24, 16)]
ico[0].save(out('Flower/Assets/flower-icon.ico'), sizes=[i.size for i in ico], append_images=ico[1:])
pil(square(256)).save(out('Flower.Web/wwwroot/favicon.png'))

# Android: a whole tile for 7.x, the adaptive icon's layer from 8.0, and the splash screen's tulip
RES = 'Flower.Android/Resources'
pil(square(192)).save(out(f'{RES}/mipmap-xxxhdpi/icon.png'))
out(f'{RES}/drawable/icon_foreground.xml').write_text(android_vector(108, 0.68, INK))
out(f'{RES}/drawable/splash_tulip.xml').write_text(android_vector(120, 1.2, TILE))
colors = out(f'{RES}/values/colors.xml')
colors.write_bytes(re.sub(rb'(name="icon_background">)#\w+', rb'\g<1>' + TILE.encode(), colors.read_bytes()))
