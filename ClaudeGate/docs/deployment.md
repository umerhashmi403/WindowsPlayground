# Classifier Gate: deployment on Windows

From a fresh build to a force-installed extension on the restricted accounts. Run everything as administrator unless a step says otherwise.

Version 1.1.0, checked 26 December 2026. The Windows steps haven't been run yet; what was tested instead is in the [README](../README.md#tests).

## 1. API key

Do this as administrator, and keep the Console off the restricted accounts' allowlist.

1. In the Claude Console, open **Settings → Workspaces → Create workspace** and name it for the gate (for example `classifier-gate`). Only organization admins can create workspaces.
2. In that workspace's **Spend limits** tab, set a monthly limit and an alert. Rough sizing: Claude Haiku 5.5 costs [$0.10 per million tokens in and $0.50 out](https://platform.claude.com/docs/en/about-claude/pricing) for prompts of this size, so a classifier call costs well under a tenth of a cent, and each message makes two calls per active restriction (the message, then the reply), so a few dollars a month covers heavy use. Measure it with `tests/live/classifier-live.mjs`, which prints tokens and cost. If the limit is reached, the classifier stops answering and every message is blocked while a restriction is active, so leave headroom.
3. On the workspace's **API Keys** tab, create two keys:
   - **A test key** for trying things out (the live check, store reviewers). Delete it when testing is done.
   - **The production key.** It goes only into the registry (step 4): never into a chat, the repo or the store package.

A key pasted into a chat stays in that conversation's history, which any session signed in to the same claude.ai account can open, restricted accounts included. That is why only the test key should ever be pasted, and why it is deleted afterwards.

## 2. Package

From the `ClaudeGate` folder:

```
powershell -ExecutionPolicy Bypass -File tools\package.ps1
```

This writes `dist\classifier-gate-<version>.zip` with `manifest.json` at its root. The script refuses a manifest that carries a `key` field.

## 3. Publish to Edge Add-ons as Hidden

Read [`store/compliance.md`](store/compliance.md) first: four things have to be ready before submitting. Then, in Partner Center, under the Edge program:

1. **Create new extension** and upload the zip.
2. **Availability → Visibility: Hidden.** A hidden extension doesn't appear in search or browsing; it is reachable only through its listing URL, and it still goes through certification.
3. **Properties:** category Productivity. Privacy policy: required, because message text is sent to the Anthropic API. Partner Center needs a public URL. While this repository is public, the address of [`privacy-policy.md`](privacy-policy.md) on GitHub will do.
4. **Store listing:** text in [`store/listing.md`](store/listing.md), logo `store/logo300.png`, screenshots in `screenshots/`.
5. **Notes for certification:** paste the reviewer notes from `store/listing.md`. Reviewers can test with a key entered on the extension's options page (the local key fallback), so include a temporary key with a small spend limit there, and revoke it after review.
6. Submit. After it is published, note the **extension ID** on the extension's overview page.

The manifest asks for `webRequestBlocking`, which Manifest V3 [grants only to extensions installed by policy](https://developer.chrome.com/docs/extensions/reference/api/webRequest). If certification objects to it, delete that one entry from `permissions`, repackage and resubmit. Little is lost: since 1.1.0 the network rules do the blocking, and this permission only adds the [message body check](design.md#layers).

## 4. Machine policy

1. Copy `tools\policy-template.reg` to a folder outside the repo. Replace `EXTENSION_ID` (three places) and `API_KEY`.
2. Make sure the value name under `ExtensionInstallForcelist` (`"10"` in the template) isn't taken by another entry.
3. Import it as administrator (double-click, or `reg import`).
4. Delete the filled-in copy.

Every setting is in `HKLM`. Set all of them there even when the default is fine: Edge also reads `HKCU\Software\Policies`, and a value present only there would apply. Machine values win when both exist. Check that the restricted accounts can't write to `HKCU\Software\Policies\Microsoft\Edge` (by default that key is read-only for standard users).

## 5. Check the install

Sign in to a restricted account, open Edge and check:

1. `edge://policy` → **Reload policies**. `ExtensionInstallForcelist` shows status OK. While there, look for a section named after the extension: if there is one, it shows the API key (see step 6).
2. Open the extension's options page (Decision log). Under **Admin policy**, "API key: set by policy" and no "(default)" mark next to the values set in step 4 mean Edge is delivering the extension policy. This is the place to check; `edge://policy` doesn't have to list it. Right after the first install the values can take a few seconds. If they still show "(default)" after restarting Edge, enter the key under **Local API key** instead; it is stored in extension storage in AppData.
3. `edge://extensions`: Classifier Gate is on, shows "Installed by your organization", and has no remove or turn-off control.
4. The toolbar popup opens and shows no warnings.
5. Commit a short restriction (say 5 minutes) and check the options page: **Network rules: active**, with nothing left out, and **Message body check: active**. "unavailable (not installed by policy…)" means the extension isn't force-installed.
6. While it is active, send one message that fits and one that doesn't. If every message comes back as "classifier unavailable", look at the reason in the log: a wrong key, a spend limit that has been reached, or Family Safety filtering the extension's calls.

## 6. Browser policies to confirm

These are outside the extension but it relies on them:

| Policy | Value | Why |
|---|---|---|
| `InPrivateModeAvailability` | 1 | Extensions [aren't force-installed in InPrivate windows](https://learn.microsoft.com/en-us/deployedge/microsoft-edge-policies/extensioninstallforcelist). [EdgeGuard](../../EdgeGuard/README.md) refuses the switch as well. |
| `BrowserGuestModeEnabled` | 0 | A guest window is a separate profile with none of this profile's commitments |
| `BrowserAddProfileEnabled` | 0 | A new profile starts with no commitments |
| `DeveloperToolsAvailability` | 2 | DevTools on claude.ai would let page code be run. Even the default (0) already keeps DevTools off policy-installed extensions. |
| `URLBlocklist` | `edge://serviceworker-internals`, `edge://inspect`, `edge://extensions-internals`, `javascript://*` | Stopping the worker, inspecting the extension, running page scripts |
| `ExtensionInstallBlocklist` | Claude's own browser extensions | Other routes to the model |
| Family Safety allowlist | `api.anthropic.com` must be reachable by the extension | If the extension's requests are filtered, every message is blocked while restricted |
| Console / Workbench | Kept off the allowlist | Unfiltered chat with the same key |
| Windows right "Change the system time" | Not granted to Not Administrators | Standard users don't have it by default; the server-time check covers it anyway |
| Folder Guard, or another tool that protects folders | Protects `%LOCALAPPDATA%\Microsoft\Edge\User Data` for every restricted account | Commitments and the log are files in the profile, so they are only as safe as that folder. Check that the rule covers every profile the restricted accounts use. |

Edge itself is the one program Folder Guard lets write to the profile, so anything Edge can be told to do to its own profile matters too. Go through those one by one: resetting settings, adding or removing profiles, DevTools, and anything that opens a file dialog.

**The API key on `edge://policy`.** Edge 159 on Linux doesn't list extension settings there, so the key isn't shown. If Edge on this PC does (step 5.1), anyone who can open the page can read the key. Then either add `edge://policy` to the restricted accounts' `URLBlocklist`, or accept it: the key is only useful in a program that can call the API. The registry value itself can be read by standard accounts too, unless its permissions are changed.

## 7. Map the sites and test

The mapping doesn't need the extension installed, and is best done **before step 3**, so that the version that goes to the store already works on the real sites. The same goes for [blocking the browser](browser-blocking.md) (planned for 1.2.0), which adds chatgpt.com to the extension's access.

Follow the [testing checklist](testing-checklist.md): parts A and B before the store, C on the administrator account before and on a restricted account after the install. The automated run on Linux (see the [README](../README.md#tests)) covers the same ground against a mock.

## Updates

Edge updates store extensions on its own. Commitments, the log and the network rules carry over. After an update, open claude.ai tabs block every write until reloaded; the page shows a banner saying so. To change endpoint patterns, bump `version` in `manifest.json`, repackage and upload a new submission.

## Extension policy on a PC without a domain

Checked 14 December 2026, and again with a real Edge on 26 December.

- **Force-install:** on a Windows PC not joined to a domain, Edge [force-installs only extensions from Edge Add-ons](https://learn.microsoft.com/en-us/deployedge/microsoft-edge-policies/extensioninstallforcelist). That goes for `ExtensionSettings` with `installation_mode: force_installed` too, which is why the extension goes through the store. [`ExtensionSettings`](https://learn.microsoft.com/en-us/deployedge/microsoft-edge-manage-extensions-ref-guide) adds nothing that this setup needs, apart from optionally pinning the toolbar icon (`"toolbar_state": "force_shown"`).
- **Extension settings (`3rdparty`, read through `chrome.storage.managed`):**
  - *Microsoft doesn't document them.* One [answer on Microsoft's forum](https://learn.microsoft.com/en-us/answers/questions/753622/ms-edge-3rd-party-extension-policy-settings) says that Edge has no such policy.
  - *Vendors rely on them.* [Ghostery](https://www.ghostery.com/enterprise-privacy-solutions/documentation/edge), [Push Security](https://pushsecurity.com/help/audience/administrators/docs/install-the-browser-extension/managed-deployment-using-microsoft-group-policy) and [Userlane](https://docs.userlane.com/deployment/rollout/roll-out-the-extension) tell their customers to configure their Edge extensions through the same registry path. The parts read for this guide don't say whether that needs a domain.
  - *The code has no domain check on that path.* [Chromium's Windows loader](https://source.chromium.org/chromium/chromium/src/+/main:components/policy/core/common/policy_loader_win.cc) reads it from `HKLM` and `HKCU`. Its filter for PCs without a domain covers only the browser's own "sensitive" policies. Edge's own code isn't public.
  - *Edge itself was tested on Linux.* Edge 159 delivered the settings from a policy file on an unmanaged machine: under 2 seconds after the first install, and about 0.1 second after each later start.
- **Conclusion:** very likely to work, and still to be confirmed on Windows by step 5.2. If it doesn't, the local key works the same way, and the limits fall back to the defaults (3 restrictions, 7 days, 30 days), which match the original requirements.
