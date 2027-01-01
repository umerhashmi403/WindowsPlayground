# Docs Image Blocker

Store name: **Inserted Image Blocker for Google Docs™**

A Manifest V3 extension for Microsoft Edge that hides the images and drawings inserted in Google Docs documents. A grey box takes each one's place, so the text doesn't move. Toolbar icons, menus, smart chips, equations and comment avatars stay visible, which is the difference from Edge's `ImagesBlockedForUrls` policy: that one blocks every image on the site, the interface included.

It has no popup, options, storage or service worker. There is nothing in it to switch off, reset or stop: it is on wherever it is installed.

**Version:** 1.0.1, 26 December 2026. Tested in Microsoft Edge 159 and Chromium on Linux, against the real Google Docs signed out (details under Tests). Not yet run on Windows or signed in with editing rights. Changes from 1.0.0: new name and icon, one permission fewer ([why](docs/store/compliance.md#changed-because-of-this-review)).

## Layout

| Path | What |
|---|---|
| `extension/` | The extension, ready to load or zip. No build step. |
| `extension/rules.json` | Network rules (`declarativeNetRequest`) |
| `extension/page-gate.js` | Canvas gate, in the page's MAIN world |
| `extension/page.css` | Covers images that are page elements |
| `docs/store/compliance.md` | Review against the Edge Add-ons policies, and what to do before submitting |
| `docs/store/listing.md` | Listing text, permission reasons and reviewer notes, ready to paste |
| `docs/store/logo300.png` | Logo for the store listing |
| `tests/run_tests.py` | Local and live tests |
| `tools/package.ps1`, `tools/package.sh` | Build the store zip |
| `tools/make_icons.py` | Draws the icons and the logo |

## How it works

Google Docs loads its interface icons from `gstatic.com` and inserted images from its own address, `docs.google.com/docs-images-rt/`. It then paints the page onto a canvas, where text, bullets, equations and chip icons are text and vector shapes, and inserted pictures are the only things painted as images. (Observed on live documents, 26 December 2026. Google doesn't document it and can change it.)

| Layer | Covers |
|---|---|
| Network rules | Images saved in a document, in every view. They are never downloaded. |
| Canvas gate | What the network rules can't see: images just pasted, images from Docs' offline copy, drawings. Anything it doesn't recognize is covered too. |
| Stylesheet | Drawings, and the grey boxes, in the published and mobile basic views |

An image blocked by the network rules shows Docs' own "couldn't load" box, with a warning triangle. One covered by the canvas gate is a plain grey box.

Charts and diagrams are pictures to Docs, so they are hidden as well. Equations aren't, and stay.

Slides uses a different address (`slides-images-rt`) and isn't affected.

## Install

**To try it:** in `edge://extensions`, turn on Developer mode, choose **Load unpacked** and pick the `extension` folder. Reload any open document. Installed this way, it can be turned off or removed by anyone who can open that page.

**To lock it in:** the route is the same as [Classifier Gate's](../ClaudeGate/docs/deployment.md), because on a PC not joined to a domain Edge force-installs only extensions from Edge Add-ons.

1. Run `powershell -ExecutionPolicy Bypass -File tools\package.ps1`. It writes `dist\docs-image-blocker-<version>.zip`.
2. Do the two steps in [`docs/store/compliance.md`](docs/store/compliance.md#before-submitting), then submit the zip in Partner Center with Hidden visibility. The text to paste is in [`docs/store/listing.md`](docs/store/listing.md).
3. As administrator, add the extension ID to `ExtensionInstallForcelist` under `HKLM\Software\Policies\Microsoft\Edge`, under a value name that isn't taken.
4. Remove `docs.google.com` from `ImagesBlockedForUrls` if it is there, or the icons stay hidden.
5. As `UserA`, check that `edge://extensions` shows it with no remove or turn-off control, then open a document with an image.

## Not covered

| Where a picture can still appear | Why |
|---|---|
| Insert → Image pickers (web search, Drive, Photos) | They show pictures that aren't in the document yet |
| The drawing editor, opened from a drawing | It is a separate Google app inside the page |
| Document thumbnails on the Docs and Drive home pages | They are small renderings of the first page |
| Print preview, and PDF or Word downloads | Google builds these files on its servers |
| Slides, Sheets, Drawings | Outside this extension's purpose |
| Another browser or app, or an InPrivate window | The extension isn't there; other layers of the setup handle these |

If Google changes how Docs loads images, the canvas gate still covers them. If it also stops painting with a 2D canvas, images could show again. Run the tests if anything looks off.

## Tests

```
python3 tests/run_tests.py            # local cases, then live Google pages
python3 tests/run_tests.py --local    # no network needed
python3 tests/run_tests.py --edge     # in the installed Microsoft Edge
```

Needs Python Playwright and its Chromium. The local cases paint a red picture in 13 ways and check that none of it reaches the canvas, then check that icons, text and plain canvas work still do, and that the network rules stop the right addresses. The live cases open shared documents, read only. Their addresses aren't in this repo, because the documents belong to other people: put your own in `tests/live-docs.json` (the format is in `run_tests.py`), or the live cases are skipped.

Results of the last run (26 December 2026): 29/29 in Edge 159, 29/29 in Chromium. Editor (images, drawing), preview, mobile basic and published views covered; Slides unaffected. Separately, 12 screens of a document with equations, tables, a drawing and charts were compared with the extension on and off: identical except inside the pictures' boxes. As a control, all 13 local "covered" cases fail with the extension absent, and the live ones fail with the network rules emptied.

Not made by, affiliated with or endorsed by Google. Google Docs and Google Slides are trademarks of Google LLC.
