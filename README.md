# WindowsPlayground

Self-binding tools for one Windows PC. An administrator account installs them so that the PC's two standard accounts can't undo them later. Each folder is a standalone project with its own README, build steps and tests.

## Before you use any of this

These are personal tools, published as they are, with no warranty and no support.

- **They are made to be hard to undo.** Keep an administrator account that they don't restrict, and keep its password within reach.
- **CTEnforcer** runs as LocalSystem. It closes programs, signs accounts out and can power the PC off.
- **EdgeGuard** is a kernel driver. A fault in one can crash Windows, and loading a test-signed one means [turning Secure Boot off](EdgeGuard/README.md#secure-boot).
- **Classifier Gate** sends what you write on claude.ai to the Anthropic API while a restriction is active.
- **The audits were part of development,** not the work of an outside security firm. Several parts haven't been tested on Windows; each README says which.

## Projects

| Folder | What | Kind | Status |
|---|---|---|---|
| [`CTEnforcer/`](CTEnforcer/README.md) | Sign-in schedule, per-account Edge site blocking, blocksets of programs, window titles and websites, temporary blocks, timed download restrictions and the timed pause. Replaces Cold Turkey Blocker's frozen schedule. | LocalSystem service with a title agent and a request window (C# 5, .NET Framework 4.8) | 25 December 2026 build; tested on Linux under Mono, Windows checklist in its [install guide](CTEnforcer/docs/install.md) |
| [`EdgeGuard/`](EdgeGuard/README.md) | Refuses to start Microsoft Edge when its command line carries a switch that turns off or sidesteps its extensions (`--disable-extensions`, `--load-extension`, `--remote-debugging…` and others). | Windows kernel driver (C, WDK) | 1 September 2026 build, tested on Windows (Debug x64) |
| [`ClaudeGate/`](ClaudeGate/README.md) | Classifier Gate: time-locked restrictions on what is sent to claude.ai. While one is active, every message is checked by a classifier model through the Anthropic API and blocked if it fails. | Edge extension, Manifest V3, force-installed from Edge Add-ons (Hidden listing) | 1.1.0, 26 December 2026; tested on Linux in Edge and Chrome against a mock claude.ai, not yet on Windows |
| [`DocsImageBlocker/`](DocsImageBlocker/README.md) | Hides images and drawings inserted in Google Docs documents, and leaves the interface icons alone. | Edge extension, Manifest V3 | 1.0.1, 26 December 2026; tested in Edge on Linux against the real Google Docs, not yet on Windows |
| [`EmbeddedMediaBlocker/`](EmbeddedMediaBlocker/README.md) | Blocks YouTube players embedded in other sites, Drive-hosted media outside Drive, images in Gmail, and Picture-in-Picture everywhere. | Edge extension, Manifest V3, rules only, on Edge Add-ons (Hidden listing) | 3.1, 29 August 2026; rules tested in Chromium on Linux against stand-in pages |

## How the layers fit

The projects are pieces of a larger setup. Most of it is Windows and Edge configuration rather than code in this repo:

| Layer | Holds back | Where |
|---|---|---|
| Group Policy and registry | Tampering with Edge extensions; Command Prompt and Task Manager | Windows configuration |
| AppLocker | Running programs from anywhere but Program Files and the Windows folder | Windows configuration |
| Folder Guard | Editing or deleting Edge's profile files in AppData, extension storage included | Third-party tool |
| CTEnforcer | When each account may be signed in, which sites and programs are blocked, downloads | `CTEnforcer/` |
| EdgeGuard | Launching Edge without its extensions | `EdgeGuard/` |
| Edge policies (`URLBlocklist`, `ExtensionInstallForcelist`, `DeveloperToolsAvailability`) | Blocked sites (managed by CTEnforcer), removing force-installed extensions, DevTools | Registry, partly written by CTEnforcer |
| Microsoft Family Safety allowlist (default-deny), LeechBlock NG | Which sites load at all, and time limits on allowed ones | Third-party and Microsoft services |
| Classifier Gate | What may be asked on claude.ai while a restriction is active | `ClaudeGate/` |
| Docs Image Blocker | Seeing images inserted in Google Docs | `DocsImageBlocker/` |
| Embedded Media Blocker | Video and images embedded outside YouTube and Drive, and Picture-in-Picture | `EmbeddedMediaBlocker/` |
| BitLocker, firmware password | Boot-time and offline attacks | Firmware and Windows configuration. Secure Boot would add to this, but a test-signed EdgeGuard needs it off ([why](EdgeGuard/README.md#secure-boot)). |

No single layer has to stop every bypass alone, but none may open a new one.

## Shared conventions

- **Threat model.** The adversary is a standard account with no administrator password. Anything that needs administrator rights, or physical or boot-time access, is out of scope. [Full statement](docs/threat-model.md).
- **Commitments only tighten.** Wherever a standard account can commit to something (a blockset, a temporary block, a download restriction, a classifier restriction), it can add or make things stricter but can't cancel, shorten or loosen them before they end.
- **Fail safe, not open.** When a check can't be made, the tools keep enforcing: CTEnforcer falls back to its last known-good rules when `policy.json` is broken, and Classifier Gate blocks messages when the classifier can't be reached or claude.ai sends something it doesn't recognize.
- **Weaknesses are described by property.** Audits and limitation tables say what could go wrong and how it was handled, never step by step how to exploit it. Open ones are listed too.
- **Layout.** Each project README opens with what it is, then a Layout table, build or install steps, and tests. Design notes and audits live in the project's `docs/` folder.
- **Tests on GitHub.** `.github/workflows/` holds one workflow per project that has one. They run only while this repository is public, where standard runners are free.
- **No secrets or private settings in the repo.** Keys, signing certificates, filled-in policy files and the real `policy.json` stay out; each project's `.gitignore` covers its own.
- **For coding agents:** [`AGENTS.md`](AGENTS.md) has the commands and the rules that must hold.

## Licence

[MIT](LICENSE).

Not made by, affiliated with or endorsed by Microsoft, Google, Anthropic or the makers of Cold Turkey Blocker.
