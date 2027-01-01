# Classifier Gate

A Manifest V3 extension for Microsoft Edge that gates what is sent to claude.ai. The user commits restrictions in plain text, each starting now or after a delay and lasting a fixed time. While at least one is active, every message bound for the model is checked by a classifier model through the Anthropic API, and a message that fails any active restriction is never sent. A committed restriction can't be removed, shortened, edited or loosened until it ends. With nothing active, the extension does nothing and makes no API calls.

It is one layer of the self-binding setup in this repo, next to [CTEnforcer](../CTEnforcer/README.md) and [EdgeGuard](../EdgeGuard/README.md). It shares no code or settings with them.

Classifier Gate is not made by, affiliated with or endorsed by Anthropic.

**Version:** 1.1.0, 26 December 2026. Tested on Linux against a mock claude.ai, in Microsoft Edge 159 and Chrome for Testing 158 ([results](#results)). Not yet run on Windows, against the real claude.ai or with the real classifier.

## Layout

| Path | What |
|---|---|
| `extension/` | The extension, ready to zip. No build step. |
| `extension/src/shared/core.js` | Pure logic: policy defaults, restriction state, commit validation, the classifier request and verdict parsing |
| `extension/src/shared/endpoints.js` | Every assumption about claude.ai's private API, and the browser's network rules built from them |
| `extension/src/background/sw.js` | Service worker: commitments, classifier calls, clock check, network rules, message body check |
| `extension/src/background/logstore.js` | The decision log's storage |
| `extension/src/content/main-gate.js` | Request gate, in the page's MAIN world |
| `extension/src/content/bridge.js` | Composer gate, upload and voice blocks, banner, relay to the worker |
| `extension/src/ui/` | Toolbar popup and the options page (decision log, policy view) |
| `extension/managed_schema.json` | Admin policy settings |
| [`docs/design.md`](docs/design.md) | How it works, and departures from the original requirements |
| [`docs/audits/`](docs/audits/README.md) | Audits: findings, fixes, threat model, current known limitations |
| [`docs/deployment.md`](docs/deployment.md) | Partner Center (Hidden listing), registry policy, checks on Windows |
| [`docs/endpoint-mapping.md`](docs/endpoint-mapping.md) | How to record the real sites, and check and update the map |
| [`docs/testing-checklist.md`](docs/testing-checklist.md) | What to test by hand, with IDs to report back |
| [`docs/browser-blocking.md`](docs/browser-blocking.md) | Plan for 1.2.0: stop claude.ai's and chatgpt.com's own browser |
| `docs/privacy-policy.md`, `docs/store/` | Privacy policy; store listing text, compliance review, logo |
| `docs/screenshots/` | Popup, confirmation screen, block banner and log page (rendered on Linux by `tests/e2e/screenshots.py`) |
| `tools/package.ps1`, `tools/package.sh` | Build the store zip |
| [`tools/traffic-summary.html`](tools/traffic-summary.html) | Offline page that turns DevTools recordings into a summary without any message text |
| `tools/policy-template.reg` | Machine policy template (no key in it) |
| `tools/make_icons.py` | Draws the icons and the store logo |
| `tests/unit/` | Node tests for `core.js` and `endpoints.js` |
| `tests/worker/` | The real service worker under a fake clock, network and browser, including random walks |
| `tests/windows/` | Checks of the policy template and `package.ps1` |
| `tests/e2e/` | Mock claude.ai and classifier, the acceptance run and the browser regressions |
| `tests/live/` | Optional check of the classifier wrapper against the real API |

## How it works

Four layers enforce a restriction ([design](docs/design.md#layers)):

1. The **composer gate** catches Enter and the send button and asks the classifier first.
2. The **request gate** wraps every way claude.ai's page can send something, and refuses writes it doesn't know.
3. **Network rules**, stored by the browser, refuse every write to claude.ai that hasn't been approved, even while the extension itself isn't running.
4. When installed by policy, a **message body check** compares what goes out with what was approved.

Replies are checked after they arrive and hidden if they fail.

Admin policy (`HKLM\Software\Policies\Microsoft\Edge\3rdparty\extensions\<id>\policy`) holds the API key, the model and every limit. Commitments live in extension storage; the worker can add one and has no way to remove or change one. On disk, that storage is in Edge's AppData folder, which Folder Guard protects from the restricted accounts.

## Install

See [docs/deployment.md](docs/deployment.md). In short: package with `tools\package.ps1`, publish to Edge Add-ons with Hidden visibility, then set `ExtensionInstallForcelist` and the extension policy from `tools\policy-template.reg`. On a PC not joined to a domain, Edge force-installs only extensions from Edge Add-ons, which is why it goes through the store.

## Tests

| Suite | Command | Needs |
|---|---|---|
| Unit and worker | `npm test` | Node 18+ |
| Acceptance, installed by policy | `sudo python3 tests/e2e/run_e2e.py` | Linux, root, Node, openssl, Python Playwright, Chrome for Testing or Edge |
| The same, plus an unpacked install | `sudo python3 tests/e2e/run_e2e.py --unpacked` | Same |
| Acceptance on Windows: unpacked, settings from the registry | `python tests/e2e/run_e2e.py --settings --only-unpacked` | An elevated prompt on a test machine, Node, openssl, Python Playwright, Edge |
| Policy template and `package.ps1` | `python tests/windows/check_tools.py` | The same, on Windows |
| Browser regressions, one per audit finding | `sudo python3 tests/e2e/run_regressions.py [names]` | Same |
| Real classifier | `ANTHROPIC_API_KEY=... node tests/live/classifier-live.mjs` | A test key; costs a few calls |

- **On GitHub:** [`claudegate.yml`](../.github/workflows/claudegate.yml) runs all of these but the last on Windows and Linux after every change here, while the repository is public.
- **Another browser:** `CHROME=/path/to/msedge`. **Another copy of the extension:** `CG_EXT=<folder>`. **Longer random walks:** `CG_SEEDS=600`.
- **What the browser suites touch:** they write browser policy (files under `/etc/opt` on Linux, `HKLM` on Windows; removed afterwards) and listen on port 443. `claude.ai` and `api.anthropic.com` point at the mock, so nothing leaves the machine.
- **What acceptance covers:** the acceptance list from the original requirements, in order, plus a store-style update with a tab open.

### Results

Version 1.1.0, 26 December 2026, on Linux:

| Suite | Node | Edge 159 | Chrome for Testing 158 |
|---|---|---|---|
| Unit and worker (31 December) | 77/77 | | |
| Acceptance, installed by policy and unpacked | | 79/79 | 79/79 |
| Browser regressions | | 28/28 | 28/28 |

The mock stands in for claude.ai and the classifier, so these results say nothing about how well the real classifier judges, or whether the map of claude.ai is right. What isn't tested yet is listed in the [audits index](docs/audits/README.md#not-tested-yet).

## Before relying on it

1. Map claude.ai's endpoints and selectors on the admin account ([docs/endpoint-mapping.md](docs/endpoint-mapping.md)).
2. Confirm on the extension's options page that Edge delivers the extension policy on this PC ([step 5](docs/deployment.md#5-check-the-install)).
3. Run `tests/live/classifier-live.mjs` with a test key, your restriction text and a few probes, including messages that tell the classifier to allow them.
4. Confirm the browser policies listed in the deployment guide, and that Family Safety lets the extension reach `api.anthropic.com`.
