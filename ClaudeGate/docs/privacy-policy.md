# Classifier Gate: privacy policy

Effective 26 December 2026 (version 1.1.0).

Classifier Gate is a self-control tool. Its user sets restrictions on what they may send to claude.ai, and the extension checks messages against those restrictions.

## What the extension handles

- **Restrictions you write**: their text, label and times. Stored in the browser's extension storage on your device, and kept after they end, until the extension is removed.
- **Messages and replies on claude.ai, only while a restriction is active.** The message you are about to send, text sent along with it (pasted text, a custom writing style), a few recent turns of the conversation for context, and the reply you receive are sent to the Anthropic API (`api.anthropic.com`) together with your restriction, to be checked against it. No message or reply is sent while no restriction is active.
- **A decision log**: time, conversation ID, verdict, reason and, unless the administrator turns it off, the text of the message or reply. Stored in extension storage on your device. Entries are deleted within a day after the retention period (30 days unless the administrator sets another), or earlier if the log reaches its size limit. Deletion waits while the browser is closed.
- **Notes about replies**: the IDs of replies that are hidden or still to be checked, with the reason. Stored on your device and deleted once no restriction needs them.
- **An API key**, if one is entered on the extension's own page instead of being set by an administrator. Stored on your device and sent only to the Anthropic API.

## Your consent

The extension sends nothing until you commit a restriction. The screen where you commit says what will be sent, where, and what is kept, and asks you to type a sentence before it goes ahead. A committed restriction can't be withdrawn before it ends. To stop messages from being checked, don't send any on claude.ai until then.

## Where data goes

- To the Anthropic API, using an API key that your administrator supplies, solely to get an allow or deny verdict. When a restriction is due to end, the extension also asks the same server for the current time; that request carries no key and no content. Anthropic's handling of API data is described in its own policies.
- Nowhere else. The extension has no analytics, no remote logging and no servers of its own. It doesn't sell or share data.

## Permissions

- Access to claude.ai: to check messages before they are sent, to hide replies that fail, and to block uploads and voice input while a restriction is active.
- Access to api.anthropic.com: to request verdicts and the current time.
- Storage, alarms, network request rules: to keep restrictions, run timers and block requests while a restriction is active.

## Contact

Questions about this policy: open an issue with the publisher through the extension's Edge Add-ons listing.

Classifier Gate is not made by, affiliated with or endorsed by Anthropic.
