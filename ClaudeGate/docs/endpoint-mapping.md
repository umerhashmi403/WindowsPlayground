# Classifier Gate: mapping claude.ai and chatgpt.com

claude.ai's API and page structure are private and change without notice. The extension keeps every assumption about them in two places:

- **`extension/src/shared/endpoints.js`**: which requests send a message to the model, which writes are harmless, and which are blocked outright.
- **`SEL` at the top of `extension/src/content/bridge.js`**: how to find the composer, the send button, user and assistant messages, and voice and upload controls.

The patterns shipped so far come from public descriptions of claude.ai and were tested only against the mock in `tests/e2e`. Check them on the real site before relying on the gate, and again whenever sending breaks.

chatgpt.com is mapped for one thing only: [blocking the browser](browser-blocking.md), planned for 1.2.0. The same recordings answer both.

## What a wrong map does

- A **model call** the map doesn't know is treated as an unknown write: blocked while a restriction is active. Sending breaks; nothing leaks.
- A **harmless write** the map doesn't know is blocked too: some feature (renaming a chat, feedback) fails while restricted.
- A **HARMLESS pattern that is too broad** is the one way the map can open a hole: a model call matching it would go through unchecked. Keep those exact.
- **Wrong DOM selectors** stop the composer gate from catching sends. The request gate still blocks them, but claude.ai shows its own error and may clear the composer. A reply that fails its check can't be hidden on screen either, only from the next load on.

The decision log names every blocked unknown write as `Unrecognized request blocked … (METHOD /path)`, with IDs shown as `{id}`. That is the fastest way to see what changed. The same line is logged at most once in 10 minutes, and a request that the page made in the background doesn't show a banner.

## Record it

About 20 minutes per site. DevTools are off for the restricted accounts, so do this on the administrator account, signed in to the plan that has the browser, with the extension not installed or no restriction active.

A recording (`.har`) holds everything that was said while it ran. **Never share the `.har` files.** [`tools/traffic-summary.html`](../tools/traffic-summary.html) turns them into a summary with only addresses, field names and event types.

### 1. Prepare

1. Open `edge://webrtc-internals` in a tab and leave it open.
2. In another tab, open claude.ai, already signed in. Press F12 → **Network**. Choose **All**, leave the filter box empty and tick **Preserve log**.
3. Don't reload the page while recording: the content of earlier answers would be lost. To load a chat again, click another chat and then back.

### 2. Ordinary recording, without the browser

Clear the log, then use throwaway text and let each reply finish:

- start a chat, and send a follow-up
- edit a sent message, and resend it
- retry a reply; stop another one halfway
- rename the chat, star it, give a thumbs up
- attach a file, paste an image, paste a very long text
- send one message with a custom writing style
- use voice or dictation, if you ever do
- send a message in a Project
- click another chat, and then back

Press the down arrow in the toolbar, **Export HAR (sanitized)**, and save it as `claude-ordinary.har`. "Sanitized" leaves out cookies and sign-in headers.

### 3. Browser recording

Clear the log, start a new chat, then:

1. Send: `Open example.com in your browser and tell me the heading.`
2. Open its panel, and watch until the page shows.
3. Take control, click the link on the page, and hand it back.
4. While the panel is open, look at `edge://webrtc-internals`: is there an entry for this site?
5. In **Elements**, select the panel (right-click it → **Inspect**, then go up until the whole panel is highlighted). In the summary page, press **Copy the console line**. Paste it into **Console** and press Enter. Edge may first ask you to type `allow pasting`. The outline is now on the clipboard: paste it into the summary page. Do the same for the browser's card in the chat, and add it below.
6. Close the panel. Send: `What is 2 + 2?`
7. Click another chat, and then back.

Export it as `claude-browser.har`. Use only example.com, and don't sign in to anything in there.

### 4. The same on chatgpt.com

Repeat steps 1 to 3 in ChatGPT, using Work for the browser recording. The ordinary recording can be shorter: start a chat, follow up, stop a reply, attach a file, voice, a project, another chat and back. If ChatGPT doesn't let you take control, note that. If Settings has a section for the browser, open it during the browser recording, and change its site access once and back.

### 5. Summarize and send

1. Open `tools/traffic-summary.html` in Edge. It works offline and can't connect to anything.
2. Load the two recordings of one site, and add the outline.
3. If you use a keyword blocker, put its words in the last box. The summary then has a `~` inside each of them, so it doesn't set off the rule when it is in a chat.
4. **Make summary**, read it through, and **Save as file**. A chat title or field name of a single lowercase word could still be in there.
5. Repeat for the other site. Attach both files to the chat, with your answers to A3 to A5 of the [checklist](testing-checklist.md#a-recordings).
6. Delete the `.har` files.

If the summary says "not in the recording" for a reply, open that request in DevTools, tab **EventStream**, and copy the names in the Type column.

## What 1.1.0 expects of claude.ai

This is what the summary is compared with. To check by hand instead, do each action with DevTools open, filter **Fetch/XHR**, and note the method and the path.

| Action | Assumption in 1.1.0 |
|---|---|
| Send a message in a new chat | `POST /api/organizations/{org}/chat_conversations` (harmless), then `POST …/chat_conversations/{id}/completion` with `prompt` |
| Send a follow-up | `POST …/completion` with `prompt` and `parent_message_uuid` |
| Edit a sent message and resend | `POST …/completion` with an older `parent_message_uuid` |
| Retry / regenerate | `POST …/chat_conversations/{id}/retry_completion` (no text) |
| Chat title appears | `POST …/chat_conversations/{id}/title` with `message_content`, a text of the form `Message 1:` followed by the message, and so on |
| Stop a reply | `POST …/chat_conversations/{id}/stop_response` (harmless) |
| Switch between versions of an edited message | `PUT …/chat_conversations/{id}/current_leaf_message_uuid` (harmless) |
| Sign in | `POST /api/auth/{step}` (harmless) |
| Open an existing chat | `GET …/chat_conversations/{id}?tree=True…`; response has `chat_messages` (`uuid`, `parent_message_uuid`, `sender`, `text` or `content`) and `current_leaf_message_uuid` |
| Rename or star a chat | `PUT …/chat_conversations/{id}` (harmless) |
| Thumbs up/down | `POST …/chat_messages/{id}/chat_feedback` (harmless) |
| Attach a file, paste an image | an upload path containing `upload`, `convert_document`, `files` or `wiggle` (blocked) |
| Paste a long text | becomes an entry in the completion body's `attachments` with `extracted_content` (judged with the message) |
| Send with a custom writing style | its text is in `personalized_styles[].prompt` (judged with the message) |
| Voice mode, dictation | a WebSocket or a path containing `voice`, `audio`, `transcri…` or `dictation` (blocked) |
| A Project chat | same completion endpoint, plus project knowledge |
| An artifact that calls Claude | check which origin makes the request and to which host |

Also check:

1. On the completion request, look through the **Payload** for text you typed that isn't in `prompt`, `attachments` or `personalized_styles`, and for fields that always carry long text you didn't write. The first kind is judged as `[Also sent: field]`. The second kind would be judged with every message, so add those names to `QUIET_FIELDS`.
2. Open **Response** (or **EventStream**) and check the stream shape: `content_block_delta` events with `delta.text`, or `delta.partial_json` for artifacts, and `message_start` with `message.uuid`. If `turn_message_uuids` appears in the request body, its `assistant_message_uuid` is used to remember hidden replies.
3. In **Elements**, check the selectors in `SEL`: the composer (`[data-testid="chat-input"]` or a `contenteditable` inside a `fieldset`), the send button (`aria-label="Send message"`), user messages (`[data-testid="user-message"]`) and assistant messages (`.font-claude-response` and others).
4. In **Application → Service workers**, see whether claude.ai has one, and in **Network** whether the completion request goes through it (a gear icon next to its name). Both cases are handled, but note which one it is.

## Updating

1. Edit `endpoints.js` (and `SEL` if needed). Add model calls to `MODEL_CALLS`, side jobs that resend approved text to `DERIVED_CALLS`, and only exact method-and-path matches to `HARMLESS`. The browser's network rules are built from the same lists. Keep `HARMLESS` patterns short: the browser refuses one that compiles to more than 2 KB, and the options page then says that an exception was left out.
2. Add or adjust cases in `tests/unit/endpoints.test.js` and run `npm test`.
3. If the change affects the page flow, update `tests/e2e/mock-claude.html` and `mock-server.js` to match. Run both browser suites either way: `browser_rules_agree_with_the_page` asks the browser itself about the new patterns.
4. Bump `version` in `manifest.json`, repackage and submit an update.
