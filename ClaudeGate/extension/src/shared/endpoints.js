/*
 * Classifier Gate: every assumption about claude.ai's private API lives here.
 *
 * claude.ai's endpoints are undocumented and change without notice. Map them
 * from the browser's Network tab while signed in on the admin account, and
 * update this file only (see docs/endpoint-mapping.md).
 *
 * The rule that keeps a stale map safe: while a restriction is active, any
 * write (POST, PUT, PATCH) to a claude.ai host that isn't listed below as
 * harmless or as a model call is blocked. A claude.ai update therefore breaks
 * sending instead of opening a hole. Keep HARMLESS narrow: a too-broad pattern
 * there is the one way this file can open a hole.
 *
 * The browser's network rules are built from the same lists (blockRules, harmlessRules), so
 * the page gate and the network layer can't disagree.
 *
 * Loaded as a classic script in the service worker (importScripts) and in the
 * page's MAIN world, and under Node by the unit tests. Sets
 * globalThis.__CG_ENDPOINTS__ (the MAIN-world gate deletes it at once).
 */
(function (root) {
  'use strict';

  const WRITE_METHODS = ['POST', 'PUT', 'PATCH'];
  const SEG = '[^/?#]+';
  const ORG = `/api/organizations/${SEG}`;
  const CONV = `${ORG}/chat_conversations/(${SEG})`;
  const re = (s) => new RegExp(`^${s}$`);

  // Requests that send a user message to the model.
  //   text: where the message text comes from
  const MODEL_CALLS = [
    { name: 'completion', methods: ['POST'], re: re(`${CONV}/completion`), text: 'prompt' },
    { name: 'retry', methods: ['POST'], re: re(`${CONV}/retry_completion`), text: 'lastUserMessage' },
  ];

  // Requests that send already-sent text to a model for a side job (the chat
  // title). Allowed only if the same text was approved in the last few minutes.
  const DERIVED_CALLS = [
    { name: 'title', methods: ['POST'], re: re(`${CONV}/title`), field: 'message_content' },
  ];

  // Writes that never reach the model. Exact method + path only.
  // Signing in is here on purpose: an expired session would otherwise lock the
  // user out of claude.ai until the restriction ends.
  const HARMLESS = [
    { name: 'sign-in', methods: ['POST'], re: re(`/api/auth/${SEG}`) },
    { name: 'create-conversation', methods: ['POST'], re: re(`${ORG}/chat_conversations`) },
    { name: 'update-conversation', methods: ['PUT', 'PATCH'], re: re(CONV) },
    { name: 'stop-response', methods: ['POST'], re: re(`${CONV}/stop_response`) },
    { name: 'switch-branch', methods: ['PUT'], re: re(`${CONV}/current_leaf_message_uuid`) },
    { name: 'message-feedback', methods: ['POST'], re: re(`${CONV}/chat_messages/${SEG}/chat_feedback`) },
    { name: 'event-logging', methods: ['POST'], re: re(`/api/event_logging/batch`) },
  ];

  // Blocked outright while restricted, with a clearer message than "unknown".
  // Uploads, document conversion, file sync and voice. Matched anywhere in the path.
  const BLOCKED = [
    { name: 'upload', re: /\/(upload|upload_file|upload-file|convert_document|files?)(\/|$)/i },
    { name: 'upload', re: /\/wiggle(\/|$)/i },
    { name: 'project-docs', re: /\/projects\/[^/]+\/docs(\/|$)/i },
    { name: 'sync', re: /\/sync[a-z_]*(\/|$)/i },
    { name: 'voice', re: /\/(transcri|voice|audio|dictation|speech)[a-z_]*(\/|$)/i },
  ];

  function isClaudeHost(host) {
    host = String(host || '').toLowerCase();
    return host === 'claude.ai' || host.endsWith('.claude.ai');
  }

  function isAnthropicApiHost(host) {
    return String(host || '').toLowerCase() === 'api.anthropic.com';
  }

  function isWrite(method) {
    return WRITE_METHODS.includes(String(method || 'GET').toUpperCase());
  }

  function parseUrl(url, base) {
    try {
      return new URL(url, base || 'https://claude.ai/');
    } catch (e) {
      return null;
    }
  }

  /**
   * Sort a request into one of:
   *   passthrough  not a write to claude.ai or the Anthropic API: never gated
   *   harmless     a known write that doesn't reach the model
   *   model        sends a user message to the model
   *   derived      sends already-sent text to a model (title)
   *   blocked      uploads, voice and the like
   *   external     a write to api.anthropic.com from the page (another route to the model)
   *   unknown      any other write to a claude.ai host
   */
  function classifyRequest(method, url, base) {
    const u = parseUrl(url, base);
    method = String(method || 'GET').toUpperCase();
    if (!u) return { kind: isWrite(method) ? 'unknown' : 'passthrough', method, path: String(url) };
    const host = u.hostname;
    const path = u.pathname.replace(/\/+$/, '') || '/';
    const out = { method, host, path, url: u.href };
    if (u.protocol === 'ws:' || u.protocol === 'wss:') return { ...out, kind: 'passthrough' };
    if (isAnthropicApiHost(host)) return { ...out, kind: isWrite(method) ? 'external' : 'passthrough' };
    if (!isClaudeHost(host) || !isWrite(method)) return { ...out, kind: 'passthrough' };

    for (const b of BLOCKED) if (b.re.test(path)) return { ...out, kind: 'blocked', name: b.name };
    for (const m of MODEL_CALLS) {
      const hit = m.methods.includes(method) && path.match(m.re);
      if (hit) return { ...out, kind: 'model', name: m.name, conversationId: hit[1] };
    }
    for (const d of DERIVED_CALLS) {
      const hit = d.methods.includes(method) && path.match(d.re);
      if (hit) return { ...out, kind: 'derived', name: d.name, field: d.field, conversationId: hit[1] };
    }
    for (const h of HARMLESS) {
      if (h.methods.includes(method) && h.re.test(path)) return { ...out, kind: 'harmless', name: h.name };
    }
    return { ...out, kind: 'unknown' };
  }

  // --------------------------------------------------------- network rules --
  // While a restriction is active the browser itself refuses every write to
  // claude.ai, except the harmless ones and requests holding a pass. The rules
  // are stored by the browser, so they hold while the worker is stopped, and
  // for requests the page gate can't see (web workers, claude.ai's own
  // service worker).

  const CLAUDE = 'claude.ai'; // in requestDomains, subdomains included
  const ARTIFACT_DOMAINS = ['claudeusercontent.com', 'claude.site'];
  const WRITES = WRITE_METHODS.map((m) => m.toLowerCase());
  const ALL_TYPES = ['main_frame', 'sub_frame', 'stylesheet', 'script', 'image', 'font', 'object',
    'xmlhttprequest', 'ping', 'csp_report', 'media', 'websocket', 'webtransport', 'webbundle', 'other'];
  const RULE_BASE = 9000;
  const HARMLESS_BASE = 9050;
  const PASS_BASE = 20000;
  const P_DENY = 1;
  const P_HARMLESS = 2;
  const P_PASS = 3;
  const P_ALWAYS = 10;

  const numbered = (base, action, rules) => rules.map((r, i) => ({ id: base + i, action: { type: action }, ...r }));

  function blockRules() {
    return numbered(RULE_BASE, 'block', [
      // Every write to claude.ai.
      { priority: P_DENY, condition: { requestDomains: [CLAUDE], requestMethods: WRITES, resourceTypes: ALL_TYPES } },
      // Uploads, conversion and voice, whatever the method and even with a pass.
      { priority: P_ALWAYS, condition: { requestDomains: [CLAUDE],
        regexFilter: '/(upload|upload_file|convert_document|wiggle|voice|audio|transcri[a-z]*|dictation)(/|\\?|$)',
        excludedResourceTypes: ['main_frame', 'stylesheet', 'script', 'image', 'font'] } },
      // The rest of BLOCKED, for writes. Without this, an exception below could match one of these words where it expects an id.
      { priority: P_ALWAYS, condition: { requestDomains: [CLAUDE], requestMethods: WRITES, resourceTypes: ALL_TYPES,
        regexFilter: '/(files?|upload-file|(sync|transcri|voice|audio|dictation|speech)[a-z_]*)(/|\\?|$)' } },
      // Live connections.
      { priority: P_ALWAYS, condition: { requestDomains: [CLAUDE], resourceTypes: ['websocket', 'webtransport'] } },
      // Other ways to a model: the API called from a claude.ai page or an artifact, and an artifact's own server.
      { priority: P_ALWAYS, condition: { requestDomains: ['api.anthropic.com'], initiatorDomains: [CLAUDE, ...ARTIFACT_DOMAINS] } },
      { priority: P_ALWAYS, condition: { requestDomains: ARTIFACT_DOMAINS, requestMethods: WRITES, resourceTypes: ALL_TYPES } },
      { priority: P_ALWAYS, condition: { requestDomains: ARTIFACT_DOMAINS, resourceTypes: ['websocket', 'webtransport'] } },
      { priority: P_ALWAYS, condition: { requestDomains: [CLAUDE], requestMethods: WRITES, initiatorDomains: ARTIFACT_DOMAINS, resourceTypes: ALL_TYPES } },
    ]);
  }

  /**
   * The exceptions, one per HARMLESS entry. The browser refuses a pattern that
   * is too big (2 KB compiled), so the worker adds these after the blocks and
   * leaves out any it can't take: that breaks a feature, not the gate.
   */
  function harmlessRules() {
    return numbered(HARMLESS_BASE, 'allow', HARMLESS.map((h) => ({ priority: P_HARMLESS, condition: {
      requestDomains: [CLAUDE],
      regexFilter: '^https://[^/]+' + h.re.source.slice(1, -1).replace(/\\\//g, '/').replace(/\(?\[\^\/\?#\]\+\)?/g, '[^/?]+') + '/*(\\?.*)?$',
      isUrlFilterCaseSensitive: true, requestMethods: h.methods.map((m) => m.toLowerCase()), resourceTypes: ['xmlhttprequest', 'ping', 'other'] } })));
  }

  /**
   * Lets one approved request through: this address, method and tab.
   *   relayed  claude.ai's service worker passes the page's requests on, and
   *            the browser counts those as coming from no tab (-1)
   */
  function passRule(id, method, url, tabId, relayed) {
    if (/[*^|]/.test(url)) return null; // these mean something else in a filter
    const condition = { urlFilter: `|${url}|`, isUrlFilterCaseSensitive: true, requestMethods: [method.toLowerCase()], resourceTypes: ['xmlhttprequest'] };
    if (Number.isInteger(tabId) && tabId >= 0) condition.tabIds = relayed ? [tabId, -1] : [tabId];
    return { id: PASS_BASE + id, priority: P_PASS, action: { type: 'allow' }, condition };
  }

  // --------------------------------------------------------- request bodies --

  function attachmentText(a) {
    if (!a || typeof a !== 'object') return null;
    const content = typeof a.extracted_content === 'string' ? a.extracted_content : null;
    if (content === null) return null;
    const name = typeof a.file_name === 'string' && a.file_name ? a.file_name : 'attachment';
    return `[Attached text: ${name}]\n${content}`;
  }

  // Fields of a completion body that carry no writing of the user's: ids,
  // settings, tool definitions. Text in any other field is judged too.
  const QUIET_FIELDS = new Set(['prompt', 'attachments', 'files', 'sync_sources', 'personalized_styles', 'parent_message_uuid',
    'turn_message_uuids', 'timezone', 'locale', 'model', 'rendering_mode', 'tools', 'tool_states', 'organization_uuid',
    'conversation_uuid', 'create_conversation_params']);
  const LONG_TEXT = 40; // longer than a uuid; shorter strings are ids and settings

  function longStrings(v, out, depth) {
    if (typeof v === 'string') {
      if (v.length > LONG_TEXT) out.push(v);
    } else if (v && typeof v === 'object' && depth < 6) {
      for (const x of Object.values(v)) longStrings(x, out, depth + 1);
    }
    return out;
  }

  /** Text that goes to the model with the message but isn't the message. */
  function sideText(body) {
    const out = [];
    for (const st of Array.isArray(body.personalized_styles) ? body.personalized_styles : []) {
      if (st && st.type !== 'default' && typeof st.prompt === 'string' && st.prompt) out.push(`[Writing style: ${st.name || 'custom'}]\n${st.prompt}`);
    }
    for (const [k, v] of Object.entries(body)) {
      if (QUIET_FIELDS.has(k)) continue;
      for (const t of longStrings(v, [], 0)) out.push(`[Also sent: ${k}]\n${t}`);
    }
    return out;
  }

  /** Split attachments into readable text and "there is something unreadable". */
  function readAttachments(o) {
    const texts = [];
    let hasFiles = false;
    for (const key of ['files', 'files_v2', 'sync_sources']) if (Array.isArray(o[key]) && o[key].length) hasFiles = true;
    for (const a of Array.isArray(o.attachments) ? o.attachments : []) {
      const t = attachmentText(a);
      if (t === null) hasFiles = true;
      else texts.push(t);
    }
    return { texts, hasFiles };
  }

  /**
   * Pull what the gate needs out of a model call's JSON body.
   *   text     everything to judge: the message, pasted text, style, unknown fields
   *   prompt   the message alone
   * text is null when the message can't be read; the caller denies then.
   */
  function extractModelPayload(name, body) {
    const out = { text: null, prompt: null, parent: null, hasFiles: false, needsLastUser: false, humanUuid: null, assistantUuid: null, error: null };
    if (!body || typeof body !== 'object') {
      out.error = 'unreadable body';
      return out;
    }
    if (typeof body.parent_message_uuid === 'string') out.parent = body.parent_message_uuid;
    const turn = body.turn_message_uuids;
    if (turn && typeof turn === 'object') {
      if (typeof turn.human_message_uuid === 'string') out.humanUuid = turn.human_message_uuid;
      if (typeof turn.assistant_message_uuid === 'string') out.assistantUuid = turn.assistant_message_uuid;
    }
    const att = readAttachments(body);
    out.hasFiles = att.hasFiles;
    const side = [...att.texts, ...sideText(body)];
    if (name === 'retry') {
      // The message itself isn't in the body; whatever else is gets judged with it.
      out.needsLastUser = true;
      out.side = side;
      return out;
    }
    if (typeof body.prompt !== 'string') {
      out.error = 'no prompt field';
      return out;
    }
    out.prompt = body.prompt;
    out.text = [body.prompt, ...side].join('\n\n');
    return out;
  }

  /** The message texts inside a title request: "Message 1:\n\n<text>\n\n", or the text alone. */
  function titleTexts(s) {
    if (typeof s !== 'string') return [];
    return s.split(/^Message \d+:\s*$/m).map((t) => t.trim()).filter(Boolean);
  }

  /** Organization id from any claude.ai API address. */
  function orgFromUrl(url, base) {
    const u = parseUrl(url, base);
    const m = u && isClaudeHost(u.hostname) && u.pathname.match(/^\/api\/organizations\/([^/]+)\//);
    return m ? m[1] : null;
  }

  /** Address of a conversation's full message tree. */
  function conversationUrl(org, id) {
    return `/api/organizations/${org}/chat_conversations/${id}?tree=True&rendering_mode=messages&render_all_tools=true`;
  }

  /** GET of one conversation's message tree. Returns the conversation id or null. */
  function conversationGetId(method, url, base) {
    if (String(method || 'GET').toUpperCase() !== 'GET') return null;
    const u = parseUrl(url, base);
    if (!u || !isClaudeHost(u.hostname)) return null;
    const m = u.pathname.replace(/\/+$/, '').match(re(CONV));
    return m ? m[1] : null;
  }

  /** What a message says: its text, what its tools were given (artifacts), and pasted text. */
  function messageText(m) {
    const parts = [];
    if (Array.isArray(m.content)) {
      for (const c of m.content) {
        if (c && c.type === 'text' && typeof c.text === 'string') parts.push(c.text);
        else if (c && c.type === 'tool_use' && c.input) parts.push(longStrings(c.input, [], 0).join('\n'));
      }
    }
    if (!parts.join('').trim() && typeof m.text === 'string') parts.push(m.text);
    return [...parts, ...readAttachments(m).texts].filter(Boolean).join('\n');
  }

  /** Read the message tree out of a conversation GET response. */
  function parseConversation(json) {
    if (!json || typeof json !== 'object' || !Array.isArray(json.chat_messages)) return null;
    const messages = [];
    for (const m of json.chat_messages) {
      if (!m || typeof m.uuid !== 'string') continue;
      messages.push({
        uuid: m.uuid,
        parent: typeof m.parent_message_uuid === 'string' ? m.parent_message_uuid : null,
        role: m.sender === 'assistant' ? 'assistant' : 'user',
        text: messageText(m),
        hasFiles: readAttachments(m).hasFiles,
      });
    }
    return {
      leaf: typeof json.current_leaf_message_uuid === 'string' ? json.current_leaf_message_uuid : null,
      messages,
    };
  }

  /** Replace hidden replies in a conversation GET response. hidden: { uuid: noticeText } */
  function redactConversation(json, hidden) {
    if (!json || !Array.isArray(json.chat_messages)) return false;
    let changed = false;
    for (const m of json.chat_messages) {
      if (m && typeof m.uuid === 'string' && Object.prototype.hasOwnProperty.call(hidden, m.uuid)) {
        const notice = hidden[m.uuid];
        if (typeof m.text === 'string') m.text = notice;
        if (Array.isArray(m.content)) m.content = [{ type: 'text', text: notice }];
        changed = true;
      }
    }
    return changed;
  }

  /** Conversation id from a claude.ai page path like /chat/<id>. */
  function conversationIdFromPagePath(pathname) {
    const m = String(pathname || '').match(/\/chat\/([0-9a-f-]{8,})/i);
    return m ? m[1] : null;
  }

  /**
   * Pull reply text out of one server-sent-event data payload of a completion
   * stream. Returns { text, assistantUuid } (either may be null).
   */
  function parseStreamEvent(data) {
    const out = { text: null, assistantUuid: null };
    if (!data || typeof data !== 'object') return out;
    if (data.type === 'content_block_delta' && data.delta && data.delta.type === 'text_delta' && typeof data.delta.text === 'string') {
      out.text = data.delta.text;
    } else if (data.type === 'content_block_delta' && data.delta && data.delta.type === 'input_json_delta' && typeof data.delta.partial_json === 'string') {
      out.text = data.delta.partial_json; // an artifact being written
    } else if (typeof data.completion === 'string') {
      out.text = data.completion;
    }
    if (data.type === 'message_start' && data.message && typeof data.message === 'object') {
      const id = data.message.uuid || data.message.id;
      if (typeof id === 'string') out.assistantUuid = id;
    }
    return out;
  }

  const api = {
    WRITE_METHODS, MODEL_CALLS, DERIVED_CALLS, HARMLESS, BLOCKED,
    isClaudeHost, isAnthropicApiHost, isWrite, classifyRequest, extractModelPayload,
    blockRules, harmlessRules, passRule, RULE_BASE, PASS_BASE, titleTexts, orgFromUrl, conversationUrl,
    conversationGetId, parseConversation, redactConversation, conversationIdFromPagePath,
    parseStreamEvent,
  };
  root.__CG_ENDPOINTS__ = api;
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
})(typeof globalThis !== 'undefined' ? globalThis : this);
