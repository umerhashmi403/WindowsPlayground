"""Tests for Personal Embedded Media Blocker, in Chromium or Edge with the extension loaded unpacked.

    pip install playwright && playwright install chromium
    python3 tests/run_tests.py                       # Playwright's Chromium
    python3 tests/run_tests.py --browser /path/to/msedge

Nothing leaves the machine: every address is pointed at a small HTTPS server in
this script, which records what reaches it. "Blocked" means the request never
arrived. Every case also runs without the extension, where everything must
arrive, so a case can't pass because the stand-in page was broken.

Needs Chromium 145 or later (for excludedTopDomains) and openssl.
"""
import argparse
import json
import os
import shutil
import ssl
import subprocess
import sys
import tempfile
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from playwright.sync_api import sync_playwright

EXT = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'extension')
SEEN = set()      # addresses that reached the server
RESULTS = []

SITE = 'https://site.example/'
DRIVE = 'https://drive.google.com/'
YOUTUBE = 'https://www.youtube.com/'
MAIL = 'https://mail.google.com/'

# rule, page in the address bar, how it loads, address, does it load with the extension on?
CASES = [
    (1, SITE, 'iframe', 'https://www.youtube.com/embed/x', False),
    (1, YOUTUBE, 'iframe', 'https://www.youtube.com/embed/x', True),
    (1, SITE, 'tab', 'https://www.youtube.com/watch', True),
    (2, SITE, 'iframe', 'https://www.youtube-nocookie.com/embed/x', False),
    (2, YOUTUBE, 'iframe', 'https://www.youtube-nocookie.com/embed/x', True),
    (3, MAIL, 'img', 'https://mail.google.com/mail/u/0/?ui=2&view=fimg&th=1', False),
    (3, MAIL, 'img', 'https://mail.google.com/mail/u/0/icon.png', True),
    (4, MAIL, 'img', 'https://ci3.googleusercontent.com/meips/x', False),
    (4, SITE, 'img', 'https://ci3.googleusercontent.com/meips/x', False),
    (4, MAIL, 'img', 'https://lh3.googleusercontent.com/a/avatar', True),
    (5, SITE, 'img', 'https://lh3.googleusercontent.com/drive-storage/x', False),
    (5, DRIVE, 'img', 'https://lh3.googleusercontent.com/drive-storage/x', True),
    (6, SITE, 'iframe', 'https://youtube.googleapis.com/embed/x', False),
    (6, SITE, 'video', 'https://youtube.googleapis.com/videoplayback', False),
    (6, DRIVE, 'iframe', 'https://youtube.googleapis.com/embed/x', True),
]

LOAD = """([how, url]) => new Promise((done) => {
  const e = document.createElement(how);
  for (const ev of ['load', 'error', 'loadeddata']) e.addEventListener(ev, () => done());
  e.src = url;
  document.body.append(e);
  setTimeout(done, 1500);
})"""

PIP = """() => ({
  pip: document.pictureInPictureEnabled,
  camera: document.featurePolicy.allowsFeature('camera'),
  fullscreen: document.featurePolicy.allowsFeature('fullscreen'),
})"""


def record(name, ok, detail=''):
    RESULTS.append(bool(ok))
    print(('PASS ' if ok else 'FAIL ') + name + (f'  [{detail}]' if detail else ''), flush=True)


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        SEEN.add(f"https://{self.headers['Host']}{self.path}")
        self.send_response(200)
        self.send_header('Content-Type', 'text/html')
        self.send_header('Cache-Control', 'no-store')
        # What the site itself asks for: PiP allowed, camera refused.
        if 'site-policy' in self.path:
            self.send_header('Permissions-Policy', 'picture-in-picture=*, camera=()')
        self.end_headers()
        self.wfile.write(b'<!doctype html><title>stand-in</title><body></body>')

    def log_message(self, *args):
        pass


def serve(tmp):
    cert, key = os.path.join(tmp, 'c.pem'), os.path.join(tmp, 'k.pem')
    subprocess.run(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1', '-subj', '/CN=stand-in',
                    '-keyout', key, '-out', cert], check=True, capture_output=True)
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.load_cert_chain(cert, key)
    server = ThreadingHTTPServer(('127.0.0.1', 0), Handler)
    server.socket = ctx.wrap_socket(server.socket, server_side=True)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server.server_address[1]


def copy_ext(tmp, name, change=None):
    """Load a copy: the browser writes a _metadata folder into an unpacked extension."""
    dst = os.path.join(tmp, name)
    shutil.copytree(EXT, dst)
    if change:
        path = os.path.join(dst, 'rules.json')
        with open(path) as f:
            rules = json.load(f)
        change(rules)
        with open(path, 'w') as f:
            json.dump(rules, f)
    return dst


def other_ext(tmp):
    """A second extension that appends to the same header, as some content blockers do."""
    dst = os.path.join(tmp, 'other')
    os.makedirs(dst)
    with open(os.path.join(dst, 'manifest.json'), 'w') as f:
        json.dump({'manifest_version': 3, 'name': 'other', 'version': '1', 'permissions': ['declarativeNetRequest'],
                   'host_permissions': ['<all_urls>'], 'declarative_net_request': {
                       'rule_resources': [{'id': 'r', 'enabled': True, 'path': 'r.json'}]}}, f)
    with open(os.path.join(dst, 'r.json'), 'w') as f:
        json.dump([{'id': 1, 'priority': 1, 'action': {'type': 'modifyHeaders', 'responseHeaders': [
            {'header': 'permissions-policy', 'operation': 'append', 'value': 'browsing-topics=()'}]},
            'condition': {'resourceTypes': ['main_frame']}}], f)
    return dst


def launch(p, exe, port, exts):
    args = [f'--host-resolver-rules=MAP * 127.0.0.1:{port}', '--ignore-certificate-errors', '--no-proxy-server']
    if exts:
        args += ['--disable-extensions-except=' + ','.join(exts), '--load-extension=' + ','.join(exts)]
    where = {'executable_path': exe} if exe else {'channel': 'chromium'}
    c = p.chromium.launch_persistent_context(tempfile.mkdtemp(), headless=True, ignore_https_errors=True, args=args, **where)
    c.pages[0].wait_for_timeout(1000)   # let the browser index the rules
    return c


def arrives(c, top, how, url):
    page = c.new_page()
    page.goto(top)
    SEEN.discard(url)
    if how == 'tab':
        try:
            page.goto(url)
        except Exception:
            pass
    else:
        page.evaluate(LOAD, [how, url])
    page.close()
    return url in SEEN


def pip_state(c, url=SITE):
    page = c.new_page()
    page.goto(url)
    state = page.evaluate(PIP)
    page.evaluate(LOAD, ['iframe', 'https://frame.example/'])
    state['frame'] = page.frames[1].evaluate('document.pictureInPictureEnabled')
    page.close()
    return state


def main(p, exe):
    tmp = tempfile.mkdtemp()
    port = serve(tmp)
    ours = copy_ext(tmp, 'ours')

    print('Blocking rules')
    off, on = launch(p, exe, port, []), launch(p, exe, port, [ours])
    print('  browser:', on.browser.version if on.browser else 'unknown')
    for rule, top, how, url, loads in CASES:
        without, with_ext = arrives(off, top, how, url), arrives(on, top, how, url)
        name = f"rule {rule}: {how} {url.split('//')[1]} on {top.split('//')[1][:-1]} {'loads' if loads else 'is blocked'}"
        record(name, without and with_ext == loads, '' if without else 'did not load even without the extension')

    print('Picture-in-Picture (rule 7)')
    s = pip_state(off)
    record('control: allowed without the extension', s['pip'] and s['frame'], str(s))
    s = pip_state(on)
    record('off on a page that sends no policy, and in its frames', not s['pip'] and not s['frame'], str(s))
    s = pip_state(on, SITE + '?site-policy')
    record('off on a page whose own policy allows it', not s['pip'], str(s))
    record("the page's other policies still apply", not s['camera'] and s['fullscreen'], str(s))
    off.close()
    on.close()

    print('Next to another extension that appends to Permissions-Policy, in both load orders')
    other = other_ext(tmp)
    as_set = copy_ext(tmp, 'as-set', lambda rules: rules[6]['action']['responseHeaders'][0].update(operation='set'))
    lost = []
    for order in (0, 1):
        for ext, results in ((ours, None), (as_set, lost)):
            c = launch(p, exe, port, [ext, other][::-1 if order else 1])
            s = pip_state(c, SITE + '?site-policy')
            c.close()
            if results is None:
                record(f"still off, {'other first' if order else 'ours first'}", not s['pip'], str(s))
            else:
                results.append(s['pip'])
    record('why rule 7 appends: with "set" it is dropped in at least one order', any(lost), f'PiP allowed: {lost}')


if __name__ == '__main__':
    ap = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    ap.add_argument('--browser', metavar='PATH', help='Chromium-based browser to run, for example Microsoft Edge')
    with sync_playwright() as pw:
        main(pw, ap.parse_args().browser)
    print(f'{sum(RESULTS)}/{len(RESULTS)} passed')
    sys.exit(0 if all(RESULTS) else 1)
