# Classifier Gate: design

How version 1.1.0 works, and where it departs from the original requirements of 14 December 2026 (a private note that this file sums up where it matters). Known limitations are listed once, in the [audits index](audits/README.md#known-limitations-current).

## Layers

While at least one restriction is active, a message reaches the model only if every active restriction's classifier call returns a clean allow. Four layers enforce that, from the page outward:

| Layer | Where | What it does | Holds while the extension's worker is stopped | Needs a policy install |
|---|---|---|---|---|
| Composer gate | `content/bridge.js` (isolated world) | Catches Enter and the send button, asks the classifier first, re-sends on an allow, leaves the text in the box on a deny | Wakes it | No |
| Request gate | `content/main-gate.js` (page's own world, from the first moment) | Wraps `fetch`, `XMLHttpRequest`, `WebSocket`, `sendBeacon`, `getUserMedia`, speech recognition and the file pickers. Every write to claude.ai waits for a verdict; writes it doesn't know are refused | Wakes it | No |
| Network rules | `declarativeNetRequest`, defined in `shared/endpoints.js` | The browser itself refuses every write to claude.ai, except exact "harmless" requests and requests holding a pass | Yes | No |
| Message body check | `background/sw.js`, blocking `webRequest` | Compares the body of each model call with the one that was approved | No; the network rules cover that moment | Yes |

The browser keeps [dynamic rules](https://developer.chrome.com/docs/extensions/reference/api/declarativeNetRequest) across restarts and extension updates, which is why the block rules are of that kind. Manifest V3 allows blocking `webRequest` [only for extensions installed by policy](https://developer.chrome.com/docs/extensions/reference/api/webRequest).

The rules and the body check are on only while a restriction is active. With nothing pending or active, the extension passes every call straight through and makes no API calls.

### Network rules

| Kind | Priority | Rules |
|---|---|---|
| Block | 1 | Every `POST`, `PUT` and `PATCH` to claude.ai, whatever sends it: the page, a frame, a web worker, claude.ai's own service worker, a form |
| Allow | 2 | The `HARMLESS` list: exact method and path (rename a chat, stop a reply, sign in, feedback and so on) |
| Allow (pass) | 3 | One approved request |
| Block | 10 | Always: uploads, document conversion, voice, live connections, the Anthropic API called from a claude.ai page or an artifact, and an artifact's own server |

- **The page and the browser use one list.** `endpoints.js` holds the patterns for both, and the tests check that both give the same answer.
- **A pass** is opened when a message is approved. It fits one address and method, in one tab, and closes when a request uses it, or after 10 seconds. If claude.ai's own service worker relays the page's requests, the browser counts them as coming from no tab, so the pass allows that too.
- **Pattern size.** The browser refuses a pattern that is too big (2 KB once compiled), and refuses the whole batch with it. So the blocks are added first, on their own, and the exceptions one at a time. An exception that doesn't fit costs a feature, not the gate; the options page shows how many were left out.

## Flow of one message

1. The user presses Enter. The composer gate stops the event, shows "Checking…", gets the last few turns and sends the text to the worker.
2. The worker calls the classifier once per active restriction, in parallel. If another restriction starts meanwhile, it is asked too. A clean allow from all of them stores an approval for that text in that conversation: single use, 30 seconds.
3. The composer gate clicks the send button. claude.ai's request reaches the request gate, which passes the body to the worker.
4. The worker reads the message **from the body that will be sent**. If the approval fits, it is used up. Any restriction that wasn't asked in step 2 is asked now. The worker then opens a pass and answers.
5. The request goes out through the pass. Under a policy install, the body check compares it with the approved one.
6. When the reply ends, or the page stops listening to it, the reply is judged (see below).

Editing and retrying skip the composer, so step 4 does all the judging.

### What is judged

| Part of a request | Treatment |
|---|---|
| The message, and pasted text that claude.ai turned into an attachment | Judged |
| Text of a custom writing style | Judged |
| Any other field with more than 40 characters of text, unless it is known to be harmless (IDs, time zone, tool descriptions) | Judged, labeled with the field's name |
| Files, images, synced sources, attachments without readable text | Blocked |
| A retry, which carries no message | Judged by the message actually being retried, looked up in the conversation. If it can't be found, or it had files, the retry is blocked. |
| Chat titles | Allowed only for text approved in the last 10 minutes |

### Replies

Each approved message leaves a note that its reply hasn't been checked. The note is stored, and goes away only when the whole reply has been judged. So stopping a reply, reloading or closing the browser doesn't skip the check: the next time the conversation loads, open notes are settled before the page gets the text.

A reply that fails is replaced by a notice, and stays replaced on every load until its restriction ends. If the classifier can't be reached, the reply is hidden and checked again on the next load. If the page can't reach the worker at all, the conversation isn't shown.

To hide a reply already on screen, the extension has to find it. claude.ai shows formatted text, not the text the server sent, so it compares the words of the two and picks the best match.

## Channel between worlds

The request gate creates a `MessageChannel` before any page script runs and hands one end to the isolated-world script. Verdicts travel only over that port. Nothing that arrives through `window.postMessage` is ever treated as a verdict. If page code ever sent a fake port first, the real gate would get no answers, and no answer means blocked.

## Commitments

- The worker has exactly one write for commitments, `addRestriction`. It sets the ID and the time itself, and checks the label, text, delay, duration and cap against policy. Nothing removes, shortens, edits or re-times a restriction.
- Only the extension's own pages may call it. `externally_connectable` is empty, so web pages and other extensions can't message the worker.
- **Saved first, in force second.** If saving fails, the user is told that the commitment was not made.
- Commitments are stored twice. At start-up the copies are merged, and where they differ the longer window counts. If anything changes them behind the worker's back, they are put back and the log says "tamper".
- Whether a restriction is pending, active or over is worked out from the clock, never stored.

### On disk: Folder Guard

The extension can stop other extension code from rewriting its commitments, but it can't protect its own files on disk. Commitments, the log and, if it is used, the local API key are in Edge's profile folder in AppData, and there is no other copy (open question 6). They are only as safe as that folder.

So the setup needs a tool that protects the folder from the restricted accounts. This one uses Folder Guard. Edge itself is the one program that may write there, so the setup also has to close what Edge could be told to do to its own profile. See [deployment, step 6](deployment.md#6-browser-policies-to-confirm).

The local API key can be replaced or cleared at any time. That is safe: a missing or wrong key blocks every message while a restriction is active, so changing it can only make the gate stricter.

## Clock

A restriction starts when either the local clock or the server's reaches its start. It ends only when both have passed its end. The server's time comes from the `Date` header on every answer from `api.anthropic.com`. When the local clock says a restriction is over, the worker asks for the time with a request that needs no key. Until the server confirms, the restriction stays in force and the popup says so.

This is stricter than the request's 5-minute tolerance: no restriction ends early at all. If an answer ever has no readable `Date` header, the worker uses the local clock and logs it.

## Log

The decision log is kept in segments, so a new line rewrites a small piece instead of the whole log. Extension storage holds 10 MB in all; the log keeps to 6 MB by dropping its oldest segments, and gives up half of what it has if a commitment can't be saved for lack of room. Entries past the retention period are deleted daily. Background requests that are blocked over and over make one line per 10 minutes.

## Open questions: what was built

The original requirements left eight questions open, each with a default. All the defaults were kept:

| Question | Built |
|---|---|
| 1. Pending restrictions | Locked from commit |
| 2. Cap | 3, from policy |
| 3. Bounds | 7 days delay, 30 days duration, from policy |
| 4. Admin escape hatch | None |
| 5. Reply check | On by default (`ReplyCheck` policy) |
| 6. Durability | Extension storage only (two copies, tamper repair) |
| 7. Deployment | Edge Add-ons, Hidden visibility, force-installed by policy |
| 8. Log | 30 days, full text (`LogRetentionDays`, `LogMessageText`) |

## Departures from the original requirements

- **No `temperature`.** API version `2026-10-21` answers 400 to `temperature`, `top_p` and `top_k` on every model, and Claude Haiku 5.5's own page says to omit them.
- **Structured output, not a forced tool call.** Several current models refuse a forced tool call. The model comes from policy, so the verdict uses a JSON schema (`output_config.format`), which they all accept.
- **Stricter expiry** (see Clock).
- **Network rules and the body check** were added; the request asked only for the page-level gates.
- **Local API key.** Used only when policy sets no key. It is there in case Edge doesn't deliver extension policy on a PC without a domain, and for store reviewers.
- **Pasted text is judged; files are blocked.**
- **Every write to any `*.claude.ai` host** is gated, not only `/api/`.
- **Reasons are cut to 200 characters** ([L5](audits/README.md#by-design-or-accepted)).
- **Minimum duration 1 minute**, and the log has a size limit besides the age limit.
