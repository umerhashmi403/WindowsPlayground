# First audit, 2026-12-26

| | |
|---|---|
| **Scope** | All of version 1.0.0 (14 December 2026): the [extension](../../extension/), its [tests](../../tests/) and its documents |
| **Version audited** | 1.0.0. Every fix is in 1.1.0. |
| **Method** | Self-review: the same assistant wrote the code, though a newer model did the audit. Read-through and tests. Every finding is backed by a test that fails on the 1.0.0 code. |
| **Result** | Nothing found that lets the restricted account remove, shorten or edit a commitment. **8 high, 7 medium, 8 low** and several nits, all fixed. |
| **Tests** | On 1.0.0, 18 of the 35 worker tests and 22 of the 28 browser regressions fail. On 1.1.0 everything passes. Not yet tested on Windows, against the real claude.ai or with the real classifier. |

Threat model, severity scale and known limitations: see the [audits index](README.md).

## The main change: the browser holds the line

In 1.0.0 the page gate did most of the work, and the strongest check behind it needed a running worker and a policy install. In 1.1.0, block rules stored by the browser refuse every write to claude.ai while a restriction is active, and each approved message gets a short single-use exception. That holds without a policy install, while the extension's worker is stopped, and for requests that the page gate can't see. See [design](../design.md#network-rules).

## Findings

"Test" names the check that failed on 1.0.0 and passes now: `W` for the [worker tests](../../tests/worker/worker.test.js), `B` for the [browser regressions](../../tests/e2e/run_regressions.py), `A` for the [acceptance run](../../tests/e2e/run_e2e.py), `U` for the [unit tests](../../tests/unit/).

### High

| ID | Finding | Fix | Test |
|---|---|---|---|
| H1 | A restriction that started between a message's approval and its sending, or while the classifier was thinking, was never asked about that message. | An approval remembers which restrictions were asked. Any other that is active by then is asked before the message goes out. | W |
| H2 | An approval given in one conversation could be used in another, where the same words can mean something else. | An approval belongs to its conversation. | W |
| H3 | Retrying an older message could be judged by the latest message instead. | The retried message is looked up in the conversation. If it can't be found, the retry is blocked. | B |
| H4 | Files and pasted text of a retried message weren't considered. | Pasted text is judged with the message; files block the retry. | B, W |
| H5 | Text that reaches the model from outside the message box, such as a custom writing style, wasn't judged. | It is judged with the message. So is long text in any field the extension doesn't know. | B, U |
| H6 | Stopping a reply, or reloading during it, skipped the reply check. | Every approved message leaves a stored note until its whole reply has been judged. | B, W |
| H7 | A failed reply with formatting (lists, bold, code) wasn't recognized on the page, so it stayed visible or came back on the next redraw. A late verdict could hide a different reply. | Replies are matched by their words, not by exact text. | B |
| H8 | Text that a reply put into an artifact wasn't read by the reply check. The 1.0.0 test for this passed for the wrong reason. | Artifact text is judged with the rest of the reply. | B |

### Medium

| ID | Finding | Fix | Test |
|---|---|---|---|
| M1 | Requests from web workers got through without a policy install. With one, they could still get through at the moment when the extension's worker was starting (1 of 6 tries). | Block rules stored by the browser (above). | B, A |
| M2 | If claude.ai's own service worker relayed the page's requests, every approved message would have been refused. Whether claude.ai does that isn't known. | The exception for an approved message covers relayed requests. | B, A |
| M3 | Signing in was blocked, so an expired session locked the user out of claude.ai until the restriction ended. | Sign-in requests are on the harmless list. | B |
| M4 | A reply hidden because the classifier was down stayed hidden after it came back. | It is checked again on the next load. | B, W |
| M5 | A log full of long messages could use up the storage, so that a new commitment couldn't be saved. A commitment that failed to save still looked committed. | The log has a size limit and gives up space when a commitment needs it. A commitment counts only once it is saved. | W |
| M6 | If the two stored copies of a commitment differed, the shorter one could win. This needs changed files, which Folder Guard prevents. | The longer window wins. | W, U |
| M7 | After an extension update, a claude.ai tab that was already open still loaded conversations, hidden replies included. | Such a tab shows no conversation until it is reloaded. | B |

### Low

| ID | Finding | Fix | Test |
|---|---|---|---|
| L1 | The worker took the message text from the page gate's description of the request instead of from the request itself. | It reads the request. | W |
| L2 | Log entries past their retention stayed until the next entry was written. | Deleted daily. | W |
| L3 | While the API couldn't be reached at the end of a restriction, each open tab asked again more and more often (276 messages in 25 s). | One timer per tab. | B |
| L4 | Chat titles were never made while restricted, because the title request wasn't read correctly. | Read in the form that claude.ai is described as using. | B, U |
| L5 | The page gate and the network rules could disagree about an address with a word like `files` where an ID belongs. | One list for both, compared on 30,000 addresses in Node and 1,296 requests in the browser. | U, B |
| L6 | With a long `ClassifierTimeoutSeconds`, the page could give up before the classifier's second try. | Limited to 40 seconds. | U |
| L7 | Notes about hidden replies stayed in storage after their restriction ended. | Deleted when it ends. | W |
| L8 | The commit screen didn't say that messages would be sent to the Anthropic API and kept in the log. The store's rules ask for the user's consent. | It says so, and typing the phrase is the consent ([compliance review](../store/compliance.md)). | A |

### Nits (fixed)

- **Log:** one block made two lines, and background requests filled the log and raised banners.
- **Popup and options page:** an opened "Full text" or log message closed again at the next refresh. "New restriction" could be pressed while the extension wasn't answering.

## Documentation

| Problem | Change |
|---|---|
| Limitations were listed in `design.md`, repeated in part elsewhere, and mixed untested things with accepted ones | One list, in the [audits index](README.md#known-limitations-current), split into the two kinds |
| No audit record, unlike CTEnforcer | This folder, in the same format |
| Claims about Edge and extension policy had no sources | Sources linked in the [deployment guide](../deployment.md#extension-policy-on-a-pc-without-a-domain), and vendor guides added as evidence |
| The guide relied on `edge://policy` to show the extension's settings | Checked with a real Edge: it doesn't list them on Linux. The guide now uses the options page. |
| InPrivate, guest windows and new profiles weren't mentioned, though none of them has the commitments | Added to the [policies to confirm](../deployment.md#6-browser-policies-to-confirm) |
| The privacy policy didn't mention the notes about replies, a locally entered key, or the time check | Added. Checking its wording against the code also turned up L7. |
| Nothing recorded how the extension meets the store's rules | [Compliance review](../store/compliance.md) added, in DocsImageBlocker's format |
| Test results were repeated in several places | Kept in the [README](../../README.md#results) and, for this version, below |

## Verification

| Suite | 1.0.0 | 1.1.0 |
|---|---|---|
| Unit | not comparable (new functions) | 37/37 |
| Worker (new) | 17/35 | 35/35 |
| Browser regressions (new), Chrome for Testing 158 | 6/28 | 28/28 |
| Browser regressions, Edge 159 | not run | 28/28 |
| Acceptance, policy and unpacked, Chrome for Testing 158 | 71/71 on 14 December, with fewer checks | 79/79 |
| Acceptance, policy and unpacked, Edge 159 | not run | 79/79 |

A few of the new tests fail on 1.0.0 only because they use something that 1.0.0 doesn't have.

- **Random walks:** 600 random sequences of 60 steps (commits, messages, clock changes, stopped workers, lost network, edited storage) against a simple reference model. After each step, no commitment may have become shorter or disappeared, and nothing an active restriction forbids may have been approved.
- **Deliberate faults:** 24 faults were put into copies of the code, one at a time. The unit and worker tests caught 21 at once. Three needed more tests, and now all 24 are caught.
- **Edge:** Edge 159.0.4402.72 on Linux, with the extension force-installed by policy, its settings from policy, and an update through a store-style address.
- **Not covered:** Windows, the real claude.ai and the real classifier (T1 to T4 in the [index](README.md#not-tested-yet)). The mock was written by the same author as the extension, so a wrong idea about claude.ai would be in both.
