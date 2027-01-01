# Embedded Media Blocker

Store name: **Personal Embedded Media Blocker**

A Manifest V3 extension for Microsoft Edge that blocks video and images in places where they turn up uninvited: YouTube players embedded in other sites, media hosted on Google Drive but shown elsewhere, and images in Gmail. It also turns off Picture-in-Picture everywhere. YouTube and Google Drive themselves work as usual.

It is a manifest, seven rules and two icons. There is no code in it: no scripts, service worker, popup, options or storage. There is nothing to switch off, reset or stop; it is on wherever it is installed.

**Version:** 3.1, published 29 August 2026 on Edge Add-ons (Hidden listing). The files in `extension/` are the published ones, byte for byte. Tested in Chromium 159 on Linux against stand-in pages, 27 December 2026 (details under [Tests](#tests)).

## Layout

| Path | What |
|---|---|
| `extension/` | The extension, ready to load or zip. No build step. |
| `extension/rules.json` | The seven network rules (`declarativeNetRequest`) |
| `docs/store/listing.md` | Listing text, permission reasons and reviewer notes, ready to paste |
| `tests/run_tests.py` | Local tests of every rule |
| `tools/package.ps1` | Builds the store zip |

## What it blocks

| Rule | Blocks | Except |
|---|---|---|
| 1, 2 | Frames from `youtube.com` and `youtube-nocookie.com` | When the address bar shows `youtube.com` |
| 3 | Previews of images attached to Gmail messages (`view=fimg`) | |
| 4 | Remote images in Gmail messages, which Google relays through `ci<number>.googleusercontent.com` | |
| 5 | Files hosted on Drive (`googleusercontent.com`, path `/drive-storage/`) | When the address bar shows `drive.google.com` |
| 6 | The player for videos hosted on Drive (`youtube.googleapis.com`) | When the address bar shows `drive.google.com` |
| 7 | Picture-in-Picture, by adding `Permissions-Policy: picture-in-picture=()` to every page | |

Opening a YouTube video in its own tab isn't blocked. Which sites load at all is the job of other layers in this repo.

Google doesn't document the addresses in rules 3 to 6 and can change them. They were found by watching real pages in August 2026.

## Design notes

- **Exceptions follow the address bar.** Rules 1, 2, 5 and 6 use `excludedTopDomains`, which looks at the site you are visiting. The older `excludedInitiatorDomains` looks at whichever frame made the request, so it would treat a frame inside a frame differently.
- **Edge 145 or later.** `excludedTopDomains` [arrived in Chromium 145](https://developer.chrome.com/docs/extensions/reference/api/declarativeNetRequest). `minimum_chrome_version` makes an older browser refuse the extension instead of installing it with rules it can't read.
- **Rule 7 is why it asks for all sites.** Blocking needs no access to sites; changing a header does. Without `<all_urls>`, rule 7 does nothing and reports no error. With no code in the package, the access can't be used to read a page.
- **Rule 7 appends; it doesn't set.** When another extension has already appended to a header, the browser [drops a `set`](https://developer.chrome.com/docs/extensions/reference/api/declarativeNetRequest) from an extension with lower priority. Version 3.0 used `set` and lost Picture-in-Picture blocking next to a content blocker that adds to the same header. `append` works in either order, and it leaves the page's own policies in force. The tests cover both.
- **Rule 7 applies to top-level pages only.** Frames inherit the policy from the page they are in.

## Install

**To try it:** in `edge://extensions`, turn on Developer mode, choose **Load unpacked** and pick the `extension` folder. Installed this way, it can be turned off or removed by anyone who can open that page.

**To lock it in:** the route is the same as [Classifier Gate's](../ClaudeGate/docs/deployment.md), because on a PC not joined to a domain Edge force-installs only extensions from Edge Add-ons.

1. Raise `version` in `extension/manifest.json`; the store refuses a version it already has.
2. Run `powershell -ExecutionPolicy Bypass -File tools\package.ps1`. It writes `dist\personal-embedded-media-blocker-<version>.zip`.
3. Submit the zip in Partner Center with Hidden visibility. The text to paste is in [`docs/store/listing.md`](docs/store/listing.md).
4. As administrator, add the extension ID to `ExtensionInstallForcelist` under `HKLM\Software\Policies\Microsoft\Edge`, under a value name that isn't taken.

Then check it **in the account it is meant for**, with the store version installed. A copy loaded unpacked in another account runs next to different extensions and policies, which is how the fault in 3.0 was missed.

| Look at | Expect |
|---|---|
| `edge://extensions` | The new version number, and no remove or turn-off control |
| A page with an embedded YouTube video | The player doesn't load |
| A Gmail message with images | No images or attachment previews |
| A video on `youtube.com`, right-clicked twice | It plays, and the menu can't start Picture-in-Picture |

## Not covered

| Where media can still appear | Why |
|---|---|
| YouTube and Drive players placed by something other than an `<iframe>` | Rules 1, 2 and 6 don't list that request type. Adding `"object"` to their `resourceTypes` covers it. |
| Document Picture-in-Picture, a newer and separate browser feature | The `picture-in-picture` policy doesn't govern it, and it makes no network request to block |
| Video hosted anywhere else | The rules name YouTube, Gmail and Drive only |
| Images in Google Docs | [Docs Image Blocker](../DocsImageBlocker/README.md) handles those |
| Another browser or app, or an InPrivate window | The extension isn't there; other layers of the setup handle these |

## Tests

```
python3 tests/run_tests.py                             # Playwright's Chromium
python3 tests/run_tests.py --browser /path/to/msedge   # another Chromium-based browser
```

Needs Python Playwright, its Chromium (145 or later) and openssl. Nothing leaves the machine: every address points at a small server inside the script, which records which requests reach it. Each case also runs without the extension, where the request must get through.

Results of the last run (27 December 2026): 22/22 in Chromium 159 on Linux. That covers each rule and its exceptions, and Picture-in-Picture alone, against a page that allows it, and next to a second extension that changes the same header.

The tests show that the rules do what they say. They can't show that Gmail and Drive still use these addresses; the checks under Install do that.

## Versions

| Version | Change |
|---|---|
| 3.1 | Rule 7 appends its header, so it works next to other extensions that change it |
| 3.0 | Picture-in-Picture (rule 7), and with it access to all sites |
| 2.0 | Gmail and Drive (rules 3 to 6); exceptions follow the address bar; new name |
| 1.0 | YouTube frames only |

Not made by, affiliated with or endorsed by Google or Microsoft. YouTube, Gmail and Google Drive are trademarks of Google LLC.
