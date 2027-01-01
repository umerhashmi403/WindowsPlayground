"""Screenshots of the popup, the confirmation screen, the log page and a block
banner, for the docs. Uses the e2e mock and an unpacked install.

    sudo python3 tests/e2e/screenshots.py

Writes docs/screenshots/*.png.
"""
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import run_e2e as R  # noqa: E402
from playwright.sync_api import sync_playwright  # noqa: E402

OUT = os.path.join(R.ROOT, 'docs', 'screenshots')


def main():
    os.makedirs(OUT, exist_ok=True)
    ext_id, ext_dir, server = R.setup(True)
    try:
        with sync_playwright() as p:
            ctx = R.launch(p, ext_id, ext_dir, True, os.path.join(R.WORK, 'profile-shots'))
            ext = R.Ext(ctx, ext_id)
            ext.msg({'t': 'setLocalKey', 'key': 'sk-test-key'})
            ext.commit('Linear algebra only', 'Only questions about linear algebra coursework are allowed: vectors, matrices, '
                       'determinants, eigenvalues, vector spaces and linear maps.', 2 * 3600_000)
            ext.commit('Evening wind-down', 'No questions about programming or computers.', 90 * 60_000, 3 * 3600_000)

            pop = ctx.new_page()
            pop.set_viewport_size({'width': 400, 'height': 560})
            pop.goto(f'chrome-extension://{ext_id}/src/ui/popup.html')
            time.sleep(1)
            pop.evaluate('() => document.querySelector("#live details").open = true')
            pop.screenshot(path=os.path.join(OUT, 'popup-status.png'), full_page=True)

            pop.click('#newBtn')
            pop.fill('#text', 'Only questions about number theory: divisibility, primes and congruences.')
            pop.fill('#label', 'Number theory only')
            pop.check('input[name="start"][value="after"]')
            pop.fill('#delayM', '20')
            pop.fill('#durH', '3')
            time.sleep(0.3)
            pop.screenshot(path=os.path.join(OUT, 'popup-new.png'), full_page=True)
            pop.click('#reviewBtn')
            pop.fill('#phraseInput', R.PHRASE)
            time.sleep(0.3)
            pop.screenshot(path=os.path.join(OUT, 'popup-confirm.png'), full_page=True)

            page = R.open_chat(ctx)
            page.set_viewport_size({'width': 900, 'height': 640})
            R.type_enter(page, 'What is the best pizza place near campus?')
            R.wait_banner(page, 'Blocked by')
            time.sleep(0.3)
            page.screenshot(path=os.path.join(OUT, 'banner-blocked.png'))

            log = ctx.new_page()
            log.set_viewport_size({'width': 1280, 'height': 800})
            log.goto(f'chrome-extension://{ext_id}/src/ui/log.html')
            log.wait_for_selector('#rows tr')
            time.sleep(0.5)
            log.screenshot(path=os.path.join(OUT, 'log-page.png'))
            ctx.close()
    finally:
        R.teardown(server)
    print('screenshots in', OUT)


if __name__ == '__main__':
    main()
