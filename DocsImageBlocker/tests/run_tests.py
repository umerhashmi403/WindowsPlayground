"""Tests for Inserted Image Blocker for Google Docs, in Chromium or Edge with the extension loaded unpacked.

    pip install playwright && playwright install chromium
    python3 tests/run_tests.py            # local cases, then live Google pages
    python3 tests/run_tests.py --local    # local cases only (no network)
    python3 tests/run_tests.py --edge     # in the installed Microsoft Edge
    python3 tests/run_tests.py --edge /path/to/msedge

Local cases: a stand-in page at a docs.google.com/document address paints a red
picture every way page-gate.js covers and checks that no red reaches the canvas.

Live cases: public documents on the real Google Docs, read only. They change or
disappear at their owners' whim; if one fails, open it by hand first.
Screenshots go to /tmp/docs-image-blocker.
"""
import argparse
import base64
import json
import os
import shutil
import sys
import tempfile

from playwright.sync_api import sync_playwright

EXT = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'extension')
SHOTS = '/tmp/docs-image-blocker'
DOC = 'https://docs.google.com/document/d/'
RESULTS = []
BROWSER = {'channel': 'chromium'}


def record(name, ok, detail=''):
    RESULTS.append(bool(ok))
    print(('PASS ' if ok else 'FAIL ') + name + (f'  [{detail}]' if detail else ''), flush=True)


def launch(p, network):
    proxy = os.environ.get('HTTPS_PROXY')
    # Load a copy: the browser writes a _metadata folder into an unpacked extension.
    ext = os.path.join(tempfile.mkdtemp(), 'extension')
    shutil.copytree(EXT, ext)
    return p.chromium.launch_persistent_context(
        tempfile.mkdtemp(), headless=True, **BROWSER,
        args=[f'--disable-extensions-except={ext}', f'--load-extension={ext}', '--headless=new'],
        viewport={'width': 1400, 'height': 950},
        proxy={'server': proxy} if network and proxy else None)


# ------------------------------------------------------------------ local ---

MOCK = '<!doctype html><title>mock</title><canvas id="c" width="300" height="200"></canvas>'

# Paints one thing on a white canvas and returns how many red pixels came out.
CASE = """async ({ body }) => {
  const red = async (w, h, type = 'image/png') => {
    const o = new OffscreenCanvas(w, h), g = o.getContext('2d');
    g.fillStyle = '#f00'; g.fillRect(0, 0, w, h);
    return o.convertToBlob({ type });
  };
  const load = (src) => new Promise((ok, no) => { const i = new Image(); i.crossOrigin = 'anonymous'; i.onload = () => ok(i); i.onerror = () => no(new Error('load ' + src.slice(0, 60))); i.src = src; });
  const dataUrl = (b) => new Promise((ok) => { const r = new FileReader(); r.onload = () => ok(r.result); r.readAsDataURL(b); });
  const c = document.getElementById('c'), ctx = c.getContext('2d', { willReadFrequently: true });
  ctx.reset(); ctx.fillStyle = '#fff'; ctx.fillRect(0, 0, 300, 200);
  await (new (Object.getPrototypeOf(async function () {}).constructor)('ctx', 'red', 'load', 'dataUrl', body))(ctx, red, load, dataUrl);
  const d = ctx.getImageData(0, 0, 300, 200).data;
  let r = 0, grey = 0;
  for (let i = 0; i < d.length; i += 4) { if (d[i] > 200 && d[i + 1] < 60) r++; if (d[i] === 232 && d[i + 1] === 234) grey++; }
  return { red: r, grey };
}"""

BLOCKED = {
    'pasted image (blob:), 3 arguments': "ctx.drawImage(await load(URL.createObjectURL(await red(100, 80))), 5, 5);",
    'pasted image (blob:), 5 arguments': "ctx.drawImage(await load(URL.createObjectURL(await red(100, 80))), 5, 5, 200, 150);",
    'pasted image (blob:), 9 arguments': "ctx.drawImage(await load(URL.createObjectURL(await red(100, 80))), 0, 0, 50, 50, 5, 5, 200, 150);",
    'tiny pasted image (blob:)': "ctx.drawImage(await load(URL.createObjectURL(await red(16, 16))), 5, 5, 16, 16);",
    'offline copy (filesystem:)': """
        const fs = await new Promise((ok, no) => webkitRequestFileSystem(0, 1e6, ok, no));
        const f = await new Promise((ok, no) => fs.root.getFile('p.png', { create: true }, ok, no));
        const w = await new Promise((ok, no) => f.createWriter(ok, no)); const b = await red(100, 80);
        await new Promise((ok) => { w.onwriteend = ok; w.write(b); });
        ctx.drawImage(await load(f.toURL()), 5, 5);""",
    'data: image': "ctx.drawImage(await load(await dataUrl(await red(100, 80))), 5, 5);",
    'image from another docs.google.com address': "ctx.drawImage(await load('https://docs.google.com/document/red.png?x=1'), 5, 5);",
    'drawing (docs.google.com/drawings)': "ctx.drawImage(await load('https://docs.google.com/drawings/d/abc/image?w=100&h=80'), 5, 5);",
    'image from an unknown host': "ctx.drawImage(await load('https://images.example/red.png'), 5, 5);",
    'image through a second canvas (crop, recolor)': """
        const o = new OffscreenCanvas(100, 80); o.getContext('2d').drawImage(await load(URL.createObjectURL(await red(100, 80))), 0, 0);
        ctx.drawImage(o, 5, 5);""",
    'picture fill (createPattern)': "ctx.fillStyle = ctx.createPattern(await load(URL.createObjectURL(await red(100, 80))), 'repeat'); ctx.fillRect(0, 0, 200, 150);",
    'ImageBitmap from a blob': "ctx.drawImage(await createImageBitmap(await red(100, 80)), 5, 5);",
    'ImageBitmap from an image': "ctx.drawImage(await createImageBitmap(await load(URL.createObjectURL(await red(100, 80)))), 5, 5);",
}
ALLOWED = {
    'interface icon (gstatic)': "ctx.drawImage(await load('https://ssl.gstatic.com/docs/red.png'), 5, 5, 60, 60);",
    'third-party chip icon, 18 px': "ctx.drawImage(await load('https://images.example/red.png'), 5, 5, 18, 18);",
    'canvas painted on a canvas': "const o = new OffscreenCanvas(50, 50), g = o.getContext('2d'); g.fillStyle = '#f00'; g.fillRect(0, 0, 50, 50); ctx.drawImage(o, 5, 5);",
    'ImageBitmap from a canvas': "const o = new OffscreenCanvas(50, 50), g = o.getContext('2d'); g.fillStyle = '#f00'; g.fillRect(0, 0, 50, 50); ctx.drawImage(o.transferToImageBitmap(), 5, 5);",
    'text and shapes': "ctx.fillStyle = '#f00'; ctx.fillRect(5, 5, 50, 50); ctx.font = '40px sans-serif'; ctx.fillText('Hi', 100, 100);",
}


def local(p):
    c = launch(p, network=False)
    page = c.new_page()
    print('Browser:', page.evaluate("navigator.userAgent.split(' ').slice(-1)[0] + ', ' + navigator.platform"), flush=True)
    png = page.evaluate("""() => { const c = document.createElement('canvas'); c.width = 100; c.height = 80;
        const g = c.getContext('2d'); g.fillStyle = '#f00'; g.fillRect(0, 0, 100, 80); return c.toDataURL().split(',')[1]; }""")
    red = base64.b64decode(png)

    def serve(route):
        if route.request.resource_type == 'document':
            route.fulfill(content_type='text/html', body=MOCK)
        else:
            route.fulfill(content_type='image/png', body=red, headers={'access-control-allow-origin': '*'})
    c.route('**/*', serve)

    page.goto(DOC + 'mock/edit')
    for name, body in BLOCKED.items():
        try:
            r = page.evaluate(CASE, {'body': body})
            record('covered: ' + name, r['red'] == 0 and r['grey'] > 100, str(r))
        except Exception as e:
            record('covered: ' + name, False, str(e).split('\n')[0])
    for name, body in ALLOWED.items():
        r = page.evaluate(CASE, {'body': body})
        record('still drawn: ' + name, r['red'] > 100, str(r))

    # The stand-in server answers every address, so a failed load means a rule stopped it.
    load = "(u) => new Promise((ok) => { const i = new Image(); i.onload = () => ok(true); i.onerror = () => ok(false); i.src = u; })"
    for url, wanted in (('https://lh7-rt.googleusercontent.com/docsz/abc', False), ('https://lh3.googleusercontent.com/docs/abc', False),
                        ('https://lh3.googleusercontent.com/a/avatar', True), ('https://ssl.gstatic.com/docs/sprite.png', True)):
        got = page.evaluate(load, url)
        record(f"rule: {url.split('//')[1]} {'loads' if wanted else 'is blocked'}", got == wanted)

    page.goto('https://docs.google.com/presentation/d/mock/edit')
    r = page.evaluate(CASE, {'body': BLOCKED['pasted image (blob:), 5 arguments']})
    record('Slides page is left alone', r['red'] > 1000, str(r))
    c.close()


# ------------------------------------------------------------------- live ---

# Pixels of page-gate.js's own grey on the page's canvases. Reading them back also
# shows the canvas holds nothing it shouldn't: a foreign image would throw here.
GREY = """() => [...document.querySelectorAll('canvas')].reduce((sum, c) => {
  if (!c.width || !c.height) return sum;
  const d = c.getContext('2d').getImageData(0, 0, c.width, c.height).data;
  for (let i = 0; i < d.length; i += 4) if (d[i] === 232 && d[i + 1] === 234 && d[i + 2] === 237) sum++;
  return sum;
}, 0)"""

SWAPPED = """() => [...document.querySelectorAll('img[src*="docs-images-rt"]')]
  .map((i) => ({ blank: i.naturalWidth === 1 && i.naturalHeight === 1, area: i.width * i.height }))"""

# The documents to open aren't in the repo, because they belong to other people.
# live-docs.json holds the address of each: {"images": "<document ID>", "drawing": "<document ID>",
# "published": "e/<published ID>", "slides": "<presentation ID>"}. Any documents shared with
# "anyone with the link" will do: three inserted images, a drawing, images, and images.
DOCS_FILE = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'live-docs.json')
DOCS = json.load(open(DOCS_FILE, encoding='utf-8')) if os.path.exists(DOCS_FILE) else None

LIVE = DOCS and [
    # name, address, wheel steps, what must be blocked, what must load, screenshot
    ('editor: 3 images and YouTube chips', DOC + DOCS['images'] + '/edit', 4, 'docs-images-rt/', 'gstatic.com/docs/common/material_common_sprite', 'images'),
    ('editor: a drawing', DOC + DOCS['drawing'] + '/edit', 1, 'grey boxes', 'gstatic.com/docs/common/material_common_sprite', 'drawing'),
    ('preview view', DOC + DOCS['images'] + '/preview', 3, 'docs-images-rt/', None, 'preview'),
    ('mobile basic view', DOC + DOCS['images'] + '/mobilebasic', 1, 'blank pixels', None, 'mobilebasic'),
    ('published to the web', DOC + DOCS['published'] + '/pub', 1, 'blank pixels', None, 'published'),
    ('Slides keeps its images', 'https://docs.google.com/presentation/d/' + DOCS['slides'] + '/edit', 0, None, 'slides-images-rt/', 'slides'),
]


def live(p):
    os.makedirs(SHOTS, exist_ok=True)
    for name, url, steps, must_block, must_load, shot in LIVE:
        c = launch(p, network=True)
        page = c.new_page()
        ok, bad = [], []
        page.on('requestfinished', lambda r: ok.append(r))
        page.on('requestfailed', lambda r: bad.append((r.url, r.failure)))
        page.goto(url, timeout=60000)
        page.wait_for_timeout(6000)
        page.mouse.move(700, 600)
        for _ in range(steps):
            page.mouse.wheel(0, 700)
            page.wait_for_timeout(700)
        page.wait_for_timeout(1500)
        page.evaluate("document.querySelector('img[src*=\"docs-images-rt\"]')?.scrollIntoView({ block: 'center' })")
        page.wait_for_timeout(500)
        page.screenshot(path=f'{SHOTS}/{shot}.png')
        # A swapped image is reported under its original address; the blank pixel is under 100 bytes.
        leaked = [r for r in ok if ('docs-images-rt/' in r.url or '.googleusercontent.com/docs' in r.url)
                  and r.sizes()['responseBodySize'] > 100]
        passed, detail = not leaked, f'{len(leaked)} images got through'
        if must_block == 'grey boxes':  # no request to look for: read the canvas instead
            n = page.evaluate(GREY)
            passed, detail = passed and n > 20000, detail + f', {n} px of grey box'
        elif must_block == 'blank pixels':  # HTML views: the image is swapped, its box stays
            boxes = page.evaluate(SWAPPED)
            passed = passed and boxes and all(b['blank'] and b['area'] > 0 for b in boxes)
            detail += f', {len(boxes)} swapped for a blank box'
        elif must_block:
            n = sum(must_block in u and f == 'net::ERR_BLOCKED_BY_CLIENT' for u, f in bad)
            passed, detail = passed and n > 0, detail + f', {n} blocked'
        if must_load:
            n = sum(must_load in r.url for r in ok)
            passed, detail = passed and n > 0, detail + f', {n} x {must_load.split("/")[-1] or must_load} loaded'
        record('live: ' + name, passed, detail)
        c.close()


if __name__ == '__main__':
    ap = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    ap.add_argument('--local', action='store_true', help='skip the live Google pages')
    ap.add_argument('--edge', nargs='?', const='', metavar='PATH', help='run in Microsoft Edge')
    args = ap.parse_args()
    if args.edge is not None:
        BROWSER = {'executable_path': args.edge} if args.edge else {'channel': 'msedge'}
    with sync_playwright() as pw:
        local(pw)
        if not args.local and LIVE:
            live(pw)
        elif not args.local:
            print('live cases skipped: no tests/live-docs.json')
    print(f'{sum(RESULTS)}/{len(RESULTS)} passed')
    sys.exit(0 if all(RESULTS) else 1)
