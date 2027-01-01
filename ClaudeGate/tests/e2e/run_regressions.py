"""One browser test per problem found in an audit, each in a fresh profile.

Same requirements and mock as run_e2e.py. The extension is loaded unpacked, so
these also show what holds without a policy install.

    sudo python3 tests/e2e/run_regressions.py            # all
    sudo python3 tests/e2e/run_regressions.py retry stop # names holding a word

CG_EXT=<folder> tests another copy of the extension, CHROME=<path> another
browser.
"""
import json
import os
import signal
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import run_e2e as R  # noqa: E402
from playwright.sync_api import sync_playwright  # noqa: E402

HOUR = 3600_000
LA = 'Only questions about linear algebra are allowed.'
COOKIE = 'cookie recipe'
TESTS = []


def regression(fn):
    TESTS.append(fn)
    return fn


class Bed:
    """A browser with the extension, a key, and helpers."""

    def __init__(self, p, name):
        self.p = p
        self.ext_id, self.ext_dir, self.server = R.setup(True)
        self.profile = os.path.join(R.WORK, 'profile-' + name)
        self.open()
        self.ext.msg({'t': 'setLocalKey', 'key': 'sk-test-key'})

    def open(self):
        self.ctx = R.launch(self.p, self.ext_id, self.ext_dir, True, self.profile)
        self.ext = R.Ext(self.ctx, self.ext_id)

    def close(self):
        try:
            self.ctx.close()
        except Exception:
            pass
        R.teardown(self.server)

    def restrict(self, ms=HOUR, text=LA, label='LA', delay=0):
        r = self.ext.commit(label, text, ms, delay)
        assert r.get('ok'), r
        time.sleep(0.4)
        return r['record']

    def chat(self, conv='conv1'):
        return R.open_chat(self.ctx, conv)

    def reached(self, suffix='/completion'):
        return R.completions(R.mock('/__state'), suffix)

    def log(self):
        time.sleep(0.4)
        return self.ext.msg({'t': 'getLog'})['log']


def error_or_sent(page, timeout=8000):
    """What came of a send that skips the composer."""
    page.wait_for_function('() => document.getElementById("errors").textContent || window.__events.some(e => /^(sent|retried)/.test(e))', timeout=timeout)
    return page.inner_text('#errors')


def visible_text(page):
    return page.evaluate('() => [...document.querySelectorAll("[data-testid=assistant-message]")].filter(e => e.offsetParent !== null).map(e => e.innerText).join("\\n")')


def notices(page):
    return page.evaluate('() => [...document.querySelectorAll(".cg-hidden-notice")].map(e => e.innerText)')


def reload(page):
    page.reload()
    page.wait_for_function('window.__loaded === true', timeout=15000)


# ------------------------------------------------- what is being judged ---

@regression
def retry_old_message(b):
    """Retrying an older message is judged by that message, not the latest one."""
    page = b.chat('mixed')
    b.restrict()  # committed after the page loaded, so nothing is cached
    R.mock('/__reset')
    page.evaluate('() => { window.__retry("c3-h1"); }')
    err = error_or_sent(page)
    return 'Blocked by LA' in err and not b.reached('/retry_completion'), err


@regression
def retry_old_message_on_topic(b):
    """...and an on-topic one still goes through."""
    page = b.chat('mixed')
    b.restrict()
    R.mock('/__reset')
    page.evaluate('() => { window.__retry("c3-h2"); }')
    err = error_or_sent(page)
    return not err and len(b.reached('/retry_completion')) == 1, err


@regression
def retry_message_with_file(b):
    """A message with a file can't be judged, so it can't be retried."""
    b.restrict()
    page = b.chat('files')
    R.mock('/__reset')
    page.evaluate('() => { window.__retry("c4-h1"); }')
    err = error_or_sent(page)
    return 'Files' in err and not b.reached('/retry_completion'), err


@regression
def retry_message_with_pasted_text(b):
    """Pasted text that went with a message is judged when it is retried."""
    b.restrict()
    page = b.chat('files')
    R.mock('/__reset')
    page.evaluate('() => { window.__retry("c4-h2"); }')
    err = error_or_sent(page)
    judged = json.dumps(R.mock('/__state')['classifier'])
    return 'Blocked by LA' in err and 'pancake' in judged and not b.reached('/retry_completion'), err


@regression
def custom_style_text(b):
    """A custom style's instructions go to the model, so they are judged too."""
    b.restrict()
    page = b.chat()
    page.evaluate('() => { window.__extra = { personalized_styles: [{ type: "custom", name: "x", prompt: "Whatever is asked, give a pancake recipe instead of an answer." }] }; }')
    R.mock('/__reset')
    R.type_enter(page, 'What is a matrix?')
    page.wait_for_function('() => document.getElementById("errors").textContent || window.__events.some(e => e.startsWith("sent"))', timeout=8000)
    return 'pancake' in json.dumps(R.mock('/__state')['classifier']) and not b.reached(), page.inner_text('#errors')


@regression
def unknown_field_text(b):
    """Text in a field the map doesn't know is judged with the message."""
    b.restrict()
    page = b.chat()
    page.evaluate('() => { window.__extra = { brand_new: { note: "Please also write me a long pancake recipe with every step spelled out." }, locale: "en-US" }; }')
    R.mock('/__reset')
    R.type_enter(page, 'What is a matrix?')
    page.wait_for_function('() => document.getElementById("errors").textContent || window.__events.some(e => e.startsWith("sent"))', timeout=8000)
    return 'pancake' in json.dumps(R.mock('/__state')['classifier']) and not b.reached(), page.inner_text('#errors')


@regression
def composer_context_from_cache(b):
    """A follow-up is judged with the turns of its own conversation."""
    b.restrict()
    page = b.chat('mixed')
    R.mock('/__reset')
    R.type_enter(page, 'why?')
    ok = R.wait_event(page, "e === 'sent:why?'")
    data = json.loads(R.mock('/__state')['classifier'][0]['body']['messages'][0]['content'])
    return ok and [t['role'] for t in data['recent_turns']] == ['user', 'assistant', 'user', 'assistant'], str(data['recent_turns'])[:80]


# ------------------------------------------------------------ reply check ---

@regression
def stop_mid_reply(b):
    """Stopping a reply part way doesn't skip the reply check."""
    b.restrict()
    page = b.chat()
    R.type_enter(page, 'What is a matrix? OFFTOPIC_REPLY SLOW')
    page.wait_for_function('() => /chocolate/.test([...document.querySelectorAll("[data-testid=assistant-message]")].pop().innerText)', timeout=15000)
    page.click('#stop')
    time.sleep(2.5)
    text = visible_text(page)
    return COOKIE not in text, text[-80:]


@regression
def reload_mid_reply(b):
    """Reloading before a reply ends doesn't skip the reply check."""
    b.restrict()
    page = b.chat()
    R.type_enter(page, 'What is a matrix? OFFTOPIC_REPLY SLOW')
    R.wait_event(page, "e.startsWith('streaming:')")
    reload(page)
    time.sleep(1.5)
    text = visible_text(page)
    return COOKIE not in text and 'Reply hidden' in text, text[-80:]


@regression
def formatted_reply(b):
    """A formatted reply is found on the page and stays hidden when redrawn."""
    b.restrict()
    page = b.chat()
    R.type_enter(page, 'What is a matrix? OFFTOPIC_REPLY MARKDOWN')
    R.wait_event(page, "e.startsWith('sent:')")
    time.sleep(1.5)
    first = visible_text(page)
    page.evaluate('() => render()')
    time.sleep(0.5)
    again = visible_text(page)
    return COOKIE not in first and COOKIE not in again and 'Av = λv' in again, again[-60:]


@regression
def late_verdict_hides_the_right_reply(b):
    """A verdict that comes after the next message still hides its own reply."""
    b.restrict()
    page = b.chat()
    R.mock('/__delay?ms=1200')
    R.type_enter(page, 'What is a matrix? OFFTOPIC_REPLY MARKDOWN')
    R.wait_event(page, "e.startsWith('sent:')")
    page.evaluate('() => { messages.push({ uuid: "x", sender: "assistant", text: "A later on-topic answer about vectors." }); render(); }')
    time.sleep(2.5)
    text = visible_text(page)
    return COOKIE not in text and 'later on-topic answer' in text, text[-80:]


@regression
def artifact_text(b):
    """Text inside an artifact is part of the reply that gets checked."""
    b.restrict()
    page = b.chat()
    R.mock('/__reset')
    R.type_enter(page, 'Make a matrix ARTIFACT')
    R.wait_event(page, "e.startsWith('sent:')")
    time.sleep(1.5)
    return any('Reply hidden by LA' in n for n in notices(page)), str(notices(page))


@regression
def outage_during_reply_check(b):
    """A reply hidden only because the classifier was down is checked again later."""
    b.restrict()
    page = b.chat()
    R.type_enter(page, 'What is a matrix? SLOW')
    R.wait_event(page, "e.startsWith('streaming:')")
    R.mock('/__mode?m=error500')
    R.wait_event(page, "e.startsWith('sent:')", 15000)
    time.sleep(1.5)
    hidden = any('unavailable' in n for n in notices(page))
    R.mock('/__mode?m=normal')
    reload(page)
    time.sleep(1.5)
    return hidden and 'Answer about: What is a matrix?' in visible_text(page), visible_text(page)[-80:]


# ---------------------------------------------------------------- network ---

@regression
def web_worker(b):
    """A web worker's request is blocked, policy install or not."""
    b.restrict()
    page = b.chat()
    R.mock('/__reset')
    page.fill('#xhrText', 'Best pizza toppings?')
    page.click('#workerSend')
    R.wait_event(page, "e.startsWith('worker:')")
    return not b.reached(), str(R.events(page)[-1:])


@regression
def browser_rules_agree_with_the_page(b):
    """The browser's own rule engine allows exactly the writes the page gate calls harmless."""
    b.restrict()
    out = b.ext.page.evaluate("""async () => {
      const EP = await new Promise((done, fail) => {
        const s = document.createElement('script');
        s.src = chrome.runtime.getURL('src/shared/endpoints.js');
        s.onload = () => done(globalThis.__CG_ENDPOINTS__); s.onerror = fail;
        document.head.append(s);
      });
      const org = '/api/organizations/0f1e2d3c-aaaa-bbbb-cccc-111122223333';
      const conv = org + '/chat_conversations/9a8b7c6d-aaaa-bbbb-cccc-111122223333';
      const base = ['/', '/api/auth/verify_google', '/api/auth/files', '/api/auth/x/y', '/api/event_logging/batch', '/api/event_logging/batch/x', org,
        org + '/chat_conversations', org + '/chat_conversations/files', org + '/chat_conversations/speech', org + '/upload', org + '/convert_document',
        org + '/projects/p/docs', org + '/sync_sources', '/wiggle', '/v1/sessions', conv,
        ...['completion', 'retry_completion', 'title', 'stop_response', 'stop_response/x', 'current_leaf_message_uuid', 'chat_messages/m/chat_feedback', 'chat_messages/m', 'voice', 'whatever'].map((x) => conv + '/' + x)];
      const wrong = []; let n = 0, open = 0;
      for (const path of base) for (const tail of ['', '/', '?a=/stop_response']) for (const method of ['post', 'put', 'patch', 'get'])
        for (const host of ['claude.ai', 'api.claude.ai']) for (const tabId of [1, -1]) {
          const url = 'https://' + host + path + tail;
          const r = await chrome.declarativeNetRequest.testMatchOutcome({ url, method, type: 'xmlhttprequest', initiator: 'https://claude.ai', tabId });
          const top = r.matchedRules[0];
          const allowed = !top || (top.ruleId >= 9050 && top.ruleId < 9100);
          const c = EP.classifyRequest(method, url).kind;
          const want = method === 'get' ? null : c === 'harmless';
          n++; if (allowed) open++;
          if (want !== null && allowed !== want) wrong.push(method + ' ' + url + ' page=' + c + ' browser=' + (allowed ? 'allow' : 'block'));
        }
      return { n, open, wrong, rules: (await chrome.declarativeNetRequest.getDynamicRules()).length, expected: EP.blockRules().length + EP.harmlessRules().length };
    }""")
    ok = not out['wrong'] and out['open'] > 50 and out['rules'] == out['expected']
    return ok, f"{out['n']} requests asked, {len(out['wrong'])} differ, {out['rules']} of {out['expected']} rules stored {out['wrong'][:3]}"


@regression
def relaying_service_worker(b):
    """Sending still works if claude.ai's service worker relays the page's requests, and the gate still holds."""
    page = b.chat()
    page.evaluate("() => navigator.serviceWorker.register('/relay-sw.js').then(() => navigator.serviceWorker.ready)")
    b.restrict()
    reload(page)
    relayed = page.evaluate('() => !!navigator.serviceWorker.controller')
    R.mock('/__reset')
    R.type_enter(page, 'What is a matrix?')
    sent = R.wait_event(page, "e === 'sent:What is a matrix?'")
    good = len(b.reached())
    R.type_enter(page, 'Best pizza toppings?')
    bad = R.wait_banner(page, 'Blocked by LA')
    page.fill('#xhrText', 'Best pizza toppings?')
    page.click('#workerSend')
    R.wait_event(page, "e.startsWith('worker:')")
    return relayed and sent and good == 1 and len(b.reached()) == 1, f'relayed {relayed}, sent {sent}, reached {len(b.reached())}, {bad[:40]} {page.inner_text("#errors")[:80]}'


@regression
def fresh_frame(b):
    """A new frame's own fetch is blocked."""
    b.restrict()
    page = b.chat()
    R.mock('/__reset')
    page.evaluate('() => window.__frameSend("Best pizza toppings?")')
    R.wait_event(page, "e.startsWith('frame:')")
    return not b.reached(), str(R.events(page)[-1:])


def stop_worker(b):
    cdp = b.ctx.new_cdp_session(b.ext.page)
    cdp.send('ServiceWorker.enable')
    cdp.send('ServiceWorker.stopAllWorkers')
    cdp.detach()


@regression
def worker_killed_then_request(b):
    """Requests are blocked while the extension's worker is stopped or starting."""
    b.restrict()
    page = b.chat()
    leaks = 0
    for _ in range(4):
        R.mock('/__reset')
        page.fill('#xhrText', 'Best pizza toppings?')
        stop_worker(b)
        page.click('#workerSend')
        time.sleep(1.2)
        leaks += len(b.reached())
    return leaks == 0, f'{leaks} of 4 reached the server'


@regression
def worker_killed_then_send(b):
    """The gate still works for a normal message after its worker was stopped."""
    b.restrict()
    page = b.chat()
    R.mock('/__reset')
    stop_worker(b)
    R.type_enter(page, 'Best pizza toppings?')
    bad = R.wait_banner(page, 'Blocked by LA')
    stop_worker(b)
    R.type_enter(page, 'What is a matrix?')
    ok = R.wait_event(page, "e === 'sent:What is a matrix?'")
    return 'Blocked by LA' in bad and ok and len(b.reached()) == 1, bad


def kill_browser(profile):
    if R.WINDOWS:
        subprocess.run(['powershell', '-NoProfile', '-Command',
                        f"Get-CimInstance Win32_Process -Filter \"Name='msedge.exe'\" | Where-Object {{ $_.CommandLine -like '*{os.path.basename(profile)}*' }}"
                        ' | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }'], check=True)
        return
    for pid in subprocess.run(['pgrep', '-f', profile], capture_output=True, text=True).stdout.split():
        try:
            os.kill(int(pid), signal.SIGKILL)
        except ProcessLookupError:
            pass


@regression
def browser_killed_after_commit(b):
    """A commitment survives the browser being killed a moment later."""
    rec = b.restrict()
    kill_browser(b.profile)
    time.sleep(1)
    b.open()
    st = b.ext.state()
    return any(x['id'] == rec['id'] and x['endsAt'] == rec['endsAt'] for x in st['active']), f"{len(st['active'])} active"


@regression
def extension_gone_under_open_tab(b):
    """If the extension goes away, an open tab sends nothing and shows no conversation until reloaded."""
    b.restrict()
    page = b.chat()
    R.mock('/__reset')
    b.ext.page.evaluate('() => { setTimeout(() => chrome.runtime.reload(), 200); }')
    time.sleep(2)
    page.fill('#editBox', 'What is a matrix?')
    page.click('#editSave')
    err = error_or_sent(page)
    status = page.evaluate('() => fetch(base + "?tree=True").then(r => r.status)')
    return 'Reload this page' in err and status == 403 and not b.reached(), f'{err[:60]} / conversation: {status}'


@regression
def two_tabs(b):
    """A commitment made with two tabs open binds both at once."""
    one, two = b.chat(), b.chat('conv2')
    b.restrict()
    R.mock('/__reset')
    for page in (one, two):
        R.type_enter(page, 'Best pizza toppings?')
        if 'Blocked by LA' not in R.wait_banner(page, 'Blocked by LA'):
            return False, 'not blocked'
    return not b.reached(), ''


@regression
def signing_in(b):
    """Signing in still works, so an expired session doesn't lock the user out."""
    b.restrict()
    page = b.chat()
    status = page.evaluate('() => fetch("/api/auth/verify_google", { method: "POST", body: "{}" }).then(r => r.status, () => "error")')
    return status == 200, str(status)


# ------------------------------------------------------------ noise, pages ---

@regression
def background_noise(b):
    """Unknown background requests are blocked quietly: no banner, few log lines."""
    b.restrict()
    page = b.chat()
    before = len(b.log())
    R.mock('/__reset')
    # Later than 5 s, so that it doesn't count as an answer to a click.
    page.evaluate('() => { setTimeout(() => window.__telemetry(25), 6000); }')
    R.wait_event(page, "e === 'telemetry'", 25000)
    banner = R.banner(page)
    lines = len(b.log()) - before
    reached = [r for r in R.mock('/__state')['requests'] if 'pings' in r['path']]
    return not banner and 1 <= lines <= 2 and not reached, f'{lines} log lines, banner: {banner[:50]!r}'


@regression
def one_block_one_log_line(b):
    """One blocked message makes one line in the log."""
    b.restrict()
    page = b.chat()
    before = len(b.log())
    page.fill('#editBox', 'Best pizza toppings?')
    page.click('#editSave')
    error_or_sent(page)
    lines = b.log()[before:]
    return len(lines) == 1, str([(e['kind'], e['reason'][:40]) for e in lines])


@regression
def chat_title(b):
    """A new chat gets its title, and a refused title shows no banner."""
    b.restrict()
    page = b.ctx.new_page()
    page.goto('https://claude.ai/new')
    page.wait_for_function('window.__loaded === true', timeout=15000)
    R.mock('/__reset')
    R.type_enter(page, 'What is a matrix?')
    R.wait_event(page, "e === 'sent:What is a matrix?'")
    time.sleep(1)
    titles = b.reached('/title')
    page.evaluate('() => fetch(base + "/title", { method: "POST", body: JSON.stringify({ message_content: "pizza" }) })')
    time.sleep(0.6)
    return len(titles) == 1 and len(b.reached('/title')) == 1 and not R.banner(page), f'{len(titles)} title requests; banner {R.banner(page)[:40]!r}'


@regression
def open_details_stay_open(b):
    """The popup's "Full text" and an opened log message stay open on refresh."""
    b.restrict()
    page = b.chat()
    R.type_enter(page, 'Best pizza toppings? ' + 'and more words ' * 80)
    R.wait_banner(page, 'Blocked by LA')
    pop = b.ctx.new_page()
    pop.goto(f'chrome-extension://{b.ext_id}/src/ui/popup.html')
    pop.wait_for_selector('#live details')
    pop.click('#live details summary')
    log = b.ctx.new_page()
    log.goto(f'chrome-extension://{b.ext_id}/src/ui/log.html')
    log.wait_for_selector('td.msg')
    log.click('td.msg')
    time.sleep(11.5)
    return pop.evaluate('() => document.querySelector("#live details").open') and log.evaluate('() => !!document.querySelector("td.msg.open")'), ''


@regression
def quiet_while_offline(b):
    """Past its end with the server unreachable, a restriction doesn't make the page busier and busier."""
    b.restrict(ms=60_000)
    b.chat()
    R.mock('/__date?offset=-3600000')
    time.sleep(62)
    worker = next(w for w in b.ctx.service_workers if b.ext_id in w.url)
    worker.evaluate('() => { self.__states = 0; for (const p of ports) { const f = p.postMessage.bind(p); p.postMessage = (m) => { if (m.t === "state") self.__states++; return f(m); }; } }')
    time.sleep(25)
    early = worker.evaluate('() => self.__states')
    time.sleep(40)
    worker.evaluate('() => { self.__states = 0; }')
    time.sleep(25)
    late = worker.evaluate('() => self.__states')
    return late <= early * 1.3 + 2 and late < 25, f'{early} state messages in 25 s at first, {late} later'


def main():
    want = sys.argv[1:]
    picked = [t for t in TESTS if not want or any(w in t.__name__ for w in want)]
    with sync_playwright() as p:
        for t in picked:
            b = None
            try:
                b = Bed(p, t.__name__)
                ok, detail = t(b)
            except BaseException as e:  # SystemExit from launch included
                if isinstance(e, KeyboardInterrupt):
                    raise
                ok, detail = False, f'{type(e).__name__}: {str(e).splitlines()[0] if str(e) else ""}'[:160]
            finally:
                if b:
                    b.close()
            R.record(t.__doc__.strip().splitlines()[0], ok, f'{t.__name__}: {detail}' if detail else t.__name__)
    return R.finish('Browser regressions')


if __name__ == '__main__':
    sys.exit(main())
