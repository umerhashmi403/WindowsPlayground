# Edge Add-ons listing text

**Name** (from the manifest): Classifier Gate

**Short description** (from the manifest): Self-imposed, time-locked restrictions on what you send to claude.ai, checked by a classifier. Unofficial.

**Category:** Productivity

**Visibility:** Hidden

**Mature content:** No

**Privacy policy URL:** the GitHub address of [`privacy-policy.md`](../privacy-policy.md)

## Description

Classifier Gate is a commitment device for claude.ai. You write a restriction in your own words, for example what topics you allow yourself to ask about, choose when it starts and how long it lasts, and commit to it. Until it ends:

- Every message you send on claude.ai is first checked against your restrictions by a classifier model (through the Anthropic API, with a key your administrator provides). A message that fails any active restriction is not sent; it stays in the box, and a banner says which restriction blocked it and why.
- Edits, retries and other ways of sending are checked too. Replies are checked after they arrive and hidden if they fail.
- File and image uploads and voice input are blocked.

A committed restriction can't be removed, shortened or edited before it ends. Your administrator sets the limits (how many restrictions at once, the longest delay and duration) and the API key through browser policy.

With no restriction active, the extension does nothing and sends nothing.

Classifier Gate is not made by, affiliated with or endorsed by Anthropic.

## Privacy page

**Single purpose:** Check what the user sends on claude.ai against restrictions the user has set.

**Remote code:** No.

**Data usage:** website content (messages and replies on claude.ai), and only while a restriction is active. Not sold, not used for anything else.

**Permissions:** as in the notes below.

## Notes for certification (private to reviewers)

This extension is meant to be force-installed by policy, with its API key supplied through extension policy (managed storage). To test it without policy:

1. Open the extension's options page (Decision log) and enter this temporary API key under "Local API key": `<TEMPORARY KEY WITH A SMALL SPEND LIMIT>`.
2. Click the toolbar icon → New restriction. Restriction: "Only questions about cooking." Label: "Cooking only". Start: Now. Lasts: 0 d 0 h 5 min. Review, type the confirmation phrase, Commit.
3. On https://claude.ai (signed in), send "How long should I boil an egg?" (sent normally) and "What is the capital of France?" (blocked with a banner naming "Cooking only").
4. After 5 minutes the restriction ends and claude.ai works normally again.

Permissions, all used only while a restriction is active unless noted:

- `declarativeNetRequest`: blocks everything the page writes to claude.ai except harmless requests and messages that passed the check; also uploads, voice connections and direct API calls from the page.
- `webRequest`: notices when an approved message has gone out, so that its exception can be closed again.
- `webRequestBlocking`: compares the message that goes out with the one that was approved. Manifest V3 enables this only for extensions installed by enterprise policy, which is how this one is deployed. Without it, everything else works.
- `storage` (always): the restrictions, the log and the settings. `alarms` (always): start and end times, and deleting old log entries.
- Host access is limited to claude.ai and api.anthropic.com. `api.anthropic.com` gives the verdicts and, when a restriction is due to end, the current time.
