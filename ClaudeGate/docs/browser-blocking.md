# Blocking the browser: plan

**Status: planned for 1.2.0, not built.** Written 31 December 2026. It waits for the recordings in [endpoint-mapping.md](endpoint-mapping.md#record-it).

claude.ai and chatgpt.com can both work a browser on the company's own servers and show it in the chat. Through it, a restricted account can see and use sites that are blocked on this PC. This feature is an attempt to stop that in Edge.

Here it is called "the browser" and nothing else. A keyword blocker may check claude.ai pages for its other names, and text from this file may be pasted into a chat.

## What is known

| | claude.ai | chatgpt.com |
|---|---|---|
| Who has it | Pro, Max and Ultra, in beta. Not Free, Team or Enterprise. [1] | Paid plans in supported regions, not Free or Go, in ChatGPT Work [3] |
| How it starts | Not documented | ChatGPT decides by itself when to use it [3] |
| Using it by hand | "Take control" in a side panel, then hand it back [1] | A link to take over, when ChatGPT asks for help or on request [4] |
| Off switch for a personal account | None in the help article [1] | None found. Access per site: ask, allow or block [4] |
| Sign-ins | Kept for that chat or task [1] | Kept until cleared in Settings [2] |

OpenAI's own help pages couldn't be opened for this review, so its column rests on other sites that describe them.

## Why it isn't built yet

Nobody publishes how these parts work, and a guess would either miss the browser or break the sites:

1. **Start:** does the page ask for the browser in the message it sends, or does it only learn of it from the reply?
2. **Picture:** does it arrive over a live connection, a peer connection (WebRTC), a frame from another host, or as single images? From which host?
3. **Control:** which request or connection carries "Take control", clicks and typing?
4. **Ordinary use:** which live connections and frames do the sites need without the browser?

## Design

### Decisions

| | Planned | Instead |
|---|---|---|
| Where | This extension | An extension of its own. Simpler to certify, but one more to publish, force-install and keep up to date |
| When | **Always**, whether or not a restriction is active (decided 31 December 2026) | |
| Who can turn it off | The administrator, with a policy value `BlockBrowser` (on by default). The popup has no switch. | |
| ChatGPT messages | Not judged. Restrictions stay a claude.ai feature. | |

It needs no API key and makes no API calls.

### Layers

During a restriction, everything unknown is refused. That can't work here: with the block always on, it would break both sites. So the picture is refused unless its source is on a list, and the rest is matched by name.

| # | Layer | What it does | Built from |
|---|---|---|---|
| 1 | Picture | Network rules refuse live connections, frames and media on both sites unless the host is on a list. The page gate does the same for peer connections, which network rules don't cover. | Questions 2 and 4 |
| 2 | Control | A network rule refuses the requests that take control | Question 3 |
| 3 | Start | The page gate takes the browser out of a message before it is sent, or refuses the message if that isn't possible | Question 1 |
| 4 | Reply | The page gate watches the reply for the browser being opened, stops the reply with the site's own stop request, and shows a notice | Question 1 |
| 5 | Page | The browser's card and panel are hidden | Page outline |
| 6 | Settings | On chatgpt.com, the requests that loosen the browser's site access are refused | ChatGPT recording |

Layers 1 and 2 matter most. If they hold, the browser can still run on the company's side and describe a page in words, but it can't be watched or used by hand. Layers 3 and 4 stop the rest.

### What each answer leads to

| If the recordings show | Then |
|---|---|
| The message names the browser among its tools | Layer 3 removes it, and chats go on normally. This is the best case. |
| The message says nothing about it | Layer 3 can't work. Layer 4 does the job, a moment after the browser opens. |
| The picture comes from a host of its own | One rule for that host, which is hard to get around |
| The picture shares a host and a connection with ordinary use | Layer 1 has to look inside the connection, which is weaker. Layers 3 and 4 carry the weight. |
| A peer connection | Refused in the page gate. The gate must then be tested in frames too. |
| Single images in the chat | Matched by address, or hidden by layer 5 |

### Changes in the code

- `manifest.json`: access to `chatgpt.com`, and a content script for both sites. Best done before the first store submission, because a later request for more access can make people approve the extension again.
- New `src/shared/browser-map.js` (every assumption about both sites, like `endpoints.js`) and `src/content/browser-gate.js`.
- `sw.js`: a second set of stored rules that doesn't depend on restrictions.
- `managed_schema.json`, the policy template and the options page: `BlockBrowser`.
- Store texts: the single purpose becomes "keep AI chat sites within limits the user or administrator has set". The privacy policy says that nothing is read or sent on chatgpt.com.

### Limits to expect

- It is an attempt. A site update can change a name and open it again without any error. The log will count blocked attempts, and the [checklist](testing-checklist.md#d-browser-from-version-120) has a monthly check.
- Edge's `URLBlocklist` can't replace it: that policy blocks pages and frames, [not what a page loads by itself](https://textslashplain.com/2020/02/26/can-i-in-the-new-edge/). It is worth adding for the picture's host if that host serves a page or a frame.

| Other way to the same thing | Handled by |
|---|---|
| Desktop apps | AppLocker |
| Phone apps | The Android setup |
| Claude's and ChatGPT's own Edge or Chrome extensions | `ExtensionInstallBlocklist` |
| Apps inside a chat that show a computer of their own | Layer 1, if they use a frame or live connection |

## Until then

- **Version 1.1.0 covers a part, on claude.ai and during a restriction only:** the message that asks for the browser is judged like any other, and live connections to claude.ai's and Anthropic's hosts are refused. A picture from another host would get through.
- **A keyword blocker** on claude.ai (LeechBlock, for example) covers some of it.
- **ChatGPT:** in Settings, under the browser's section, block the sites that matter and leave access on "Always ask". Lockdown Mode [turns off live web access and an older browsing mode](https://openai.com/index/introducing-lockdown-mode-and-elevated-risk-labels-in-chatgpt/); whether it covers today's browser isn't confirmed. Both can be undone from the same account, so they slow things down and no more.

## Testing it

Against mocks of both sites built from the recordings, on Linux and on GitHub's Windows machines: each layer alone and together, with and without a restriction, ordinary use unharmed. On the real sites: [checklist, part D](testing-checklist.md#d-browser-from-version-120).

## Sources

Read on 31 December 2026.

1. [Claude Help Center, article 18442783](https://support.claude.com/en/articles/18442783)
2. [Notebookcheck on ChatGPT's browser and sign-ins](https://www.notebookcheck.net/ChatGPT-signs-in-to-your-accounts-now-and-stays-signed-in.1379126.0.html)
3. [MemoryLake on what replaced ChatGPT's older mode](https://www.memorylake.ai/en/blogs/chatgpt-agent-mode-gone), which quotes [OpenAI's article 20001280](https://help.openai.com/en/articles/20001280)
4. [Simular on the same](https://www.simular.ai/articles/chatgpt-agent-mode)
