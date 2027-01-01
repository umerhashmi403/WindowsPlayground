/*
 * Classifier Gate: request gate, in the page's MAIN world.
 *
 * Injected at document_start, before claude.ai's own scripts. Wraps fetch,
 * XMLHttpRequest, WebSocket, navigator.sendBeacon, getUserMedia, speech
 * recognition and the file pickers. While a restriction is active, every write
 * to claude.ai waits for a verdict from the service worker.
 *
 * Verdicts arrive only over the MessagePort this script creates and hands to
 * the isolated-world script at document_start. Nothing arriving through
 * window.postMessage is ever treated as a verdict.
 */
(() => {
  'use strict';

  const EP = globalThis.__CG_ENDPOINTS__;
  try { delete globalThis.__CG_ENDPOINTS__; } catch (e) { /* ignore */ }
  if (!EP) return;

  const W = window;
  const PORT_MARK = '__cg_port_v1';
  const STATE_WAIT_MS = 5000;
  const VERDICT_WAIT_MS = 90000;

  // Originals, captured before any page script runs.
  const origFetch = W.fetch;
  const XHRp = W.XMLHttpRequest ? W.XMLHttpRequest.prototype : null;
  const xhrOpen = XHRp && XHRp.open;
  const xhrSend = XHRp && XHRp.send;
  const WS = W.WebSocket;
  const wsSend = WS && WS.prototype.send;
  const NavP = W.Navigator && W.Navigator.prototype;
  const origBeacon = NavP && NavP.sendBeacon;
  const MDp = W.MediaDevices && W.MediaDevices.prototype;
  const origGum = MDp && MDp.getUserMedia;
  const SR = W.SpeechRecognition || W.webkitSpeechRecognition;
  const srStart = SR && SR.prototype.start;
  const ResponseC = W.Response;
  const RequestC = W.Request;
  const jsonParse = JSON.parse;
  const jsonStringify = JSON.stringify;
  const later = W.setTimeout.bind(W);
  const clock = Date.now.bind(Date);

  // ------------------------------------------------------------ the port ---

  let state = null; // null until the first state message; 'dead' if the extension went away
  const stateWaiters = [];
  const pending = new Map();
  let nextId = 1;

  const channel = new MessageChannel();
  const port = channel.port1;
  port.onmessage = (e) => onPortMessage(e.data);
  // Hand the other end to the isolated world. It accepts only the first such
  // message whose source is this window, and stops it from reaching page code.
  W.postMessage({ [PORT_MARK]: true }, '*', [channel.port2]);

  function onPortMessage(msg) {
    if (!msg || typeof msg !== 'object') return;
    if (msg.t === 'state') {
      state = msg.state && typeof msg.state === 'object' ? msg.state : null;
      if (!state || !Array.isArray(state.restrictions)) {
        // Malformed state: treat as unreachable, which fails closed.
        state = 'dead';
      } else if (!hasAnyRestriction()) {
        convs.clear();
      }
      while (stateWaiters.length) stateWaiters.shift()();
      return;
    }
    if (msg.t === 'dead') {
      state = 'dead';
      while (stateWaiters.length) stateWaiters.shift()();
      for (const [, p] of pending) p.resolve(deadVerdict());
      pending.clear();
      return;
    }
    if (msg.t === 'getContext' && typeof msg.id === 'number') {
      // The composer gate asks for the turns before the message being typed.
      const id = msg.conversationId || pageConversationId();
      ensureCached(id, null).then(() => tell({ t: 'context', id: msg.id, turns: id ? plainTurns(chain(id, null, contextTurns())) : [] }));
      return;
    }
    if (msg.t === 'answer' && typeof msg.id === 'number' && pending.has(msg.id)) {
      const p = pending.get(msg.id);
      pending.delete(msg.id);
      p.resolve(msg);
    }
  }

  function ask(msg, timeoutMs) {
    return new Promise((resolve) => {
      if (state === 'dead') return resolve(deadVerdict());
      const id = nextId++;
      pending.set(id, { resolve });
      later(() => {
        if (pending.has(id)) {
          pending.delete(id);
          resolve({ allowed: false, unavailable: true, label: 'Classifier Gate', reason: 'No verdict in time.' });
        }
      }, timeoutMs || VERDICT_WAIT_MS);
      port.postMessage({ ...msg, id });
    });
  }

  function tell(msg) {
    try { port.postMessage(msg); } catch (e) { /* ignore */ }
  }

  function deadVerdict() {
    return { allowed: false, unavailable: true, label: 'Classifier Gate',
      reason: 'The extension was updated or restarted. Reload this page.' };
  }

  function noGateVerdict() {
    return state === 'dead' ? deadVerdict()
      : { allowed: false, unavailable: true, label: 'Classifier Gate', reason: "The gate isn't ready. Reload this page." };
  }

  // ---------------------------------------------------------- state view ---

  function hasAnyRestriction() {
    return state && state !== 'dead' && state.restrictions.length > 0;
  }

  /** true, false, or null when the state isn't known (yet, or any more). */
  function restricted() {
    if (state === null || state === 'dead') return null;
    const now = clock();
    const server = state.serverHigh || 0;
    return state.restrictions.some((r) => {
      const ended = now >= r.endsAt && server >= r.endsAt;
      const started = now >= r.startsAt || server >= r.startsAt;
      return started && !ended;
    });
  }

  function waitForState(ms) {
    if (state !== null) return Promise.resolve(restricted());
    return new Promise((resolve) => {
      const done = () => resolve(restricted());
      stateWaiters.push(done);
      later(() => {
        const i = stateWaiters.indexOf(done);
        if (i >= 0) {
          stateWaiters.splice(i, 1);
          resolve(null);
        }
      }, ms);
    });
  }

  function pageConversationId() {
    return EP.conversationIdFromPagePath(location.pathname);
  }

  // -------------------------------------------------- conversation cache ---
  // Kept only while some restriction is pending or active, for context turns
  // and for finding the message a retry re-sends.

  const convs = new Map(); // id -> { messages: Map(uuid -> {parent, role, text}), leaf }

  function conv(id) {
    if (!convs.has(id)) convs.set(id, { messages: new Map(), leaf: null });
    return convs.get(id);
  }

  function cacheConversation(id, parsed) {
    if (!parsed) return;
    const c = conv(id);
    for (const m of parsed.messages) c.messages.set(m.uuid, { parent: m.parent, role: m.role, text: m.text, hasFiles: m.hasFiles });
    if (parsed.leaf) c.leaf = parsed.leaf;
  }

  let org = null; // organization id, as seen in the page's own requests

  /**
   * Make sure a conversation is in the cache, and `uuid` in it. A page that
   * loaded it before anything was committed didn't keep it.
   */
  async function ensureCached(id, uuid) {
    if (!id || !org) return;
    const c = convs.get(id);
    if (c && uuid && c.messages.has(uuid)) return;
    if (c && !uuid && c.leaf) return;
    try {
      const resp = await origFetch.call(W, EP.conversationUrl(org, id), { credentials: 'same-origin', cache: 'no-store' });
      if (resp.ok) cacheConversation(id, EP.parseConversation(await resp.json()));
    } catch (e) { /* the caller copes with a missing message */ }
  }

  /** Messages from `fromUuid` back toward the root, newest last. */
  function chain(id, fromUuid, max) {
    const c = convs.get(id);
    const out = [];
    if (!c) return out;
    let cur = fromUuid || c.leaf;
    const seen = new Set();
    while (cur && c.messages.has(cur) && !seen.has(cur) && out.length < max) {
      seen.add(cur);
      const m = c.messages.get(cur);
      out.unshift({ uuid: cur, role: m.role, text: m.text, hasFiles: !!m.hasFiles });
      cur = m.parent;
    }
    return out;
  }

  function contextTurns() {
    return state && state !== 'dead' && Number.isFinite(state.contextTurns) ? state.contextTurns : 4;
  }

  const plainTurns = (turns) => turns.map(({ role, text }) => ({ role, text }));

  /** The turns before a message whose parent is `parent`. */
  async function contextFor(id, parent) {
    const k = contextTurns();
    if (!k) return [];
    const c = id && convs.get(id);
    if (parent && !(c && c.messages.has(parent)) && !/^0{8}-/.test(parent)) await ensureCached(id, parent);
    const turns = id ? chain(id, parent, k) : [];
    if (turns.length || (parent && /^0{8}-/.test(parent))) return plainTurns(turns);
    const r = await ask({ t: 'domContext', k }, 3000);
    return Array.isArray(r.turns) ? r.turns : [];
  }

  /**
   * For a retry: the message being sent again, and the turns before it. Never
   * guessed from the page, which shows the latest message, not the retried one.
   */
  async function retryTarget(id, parent) {
    const k = contextTurns();
    if (!parent) convs.delete(id); // the latest message is meant: look it up afresh
    await ensureCached(id, parent);
    const turns = parent && !(convs.get(id) && convs.get(id).messages.has(parent)) ? [] : chain(id, parent, k + 2);
    for (let i = turns.length - 1; i >= 0; i--) {
      if (turns[i].role === 'user') {
        return { text: turns[i].text, hasFiles: turns[i].hasFiles, context: plainTurns(turns.slice(Math.max(0, i - k), i)) };
      }
    }
    return { text: null, hasFiles: false, context: [] };
  }

  // ------------------------------------------------------------- bodies ---

  async function bodyText(input, init) {
    try {
      if (init && 'body' in init && init.body !== undefined && init.body !== null) return toText(init.body);
      if (RequestC && input instanceof RequestC) return await input.clone().text();
      return '';
    } catch (e) {
      return null;
    }
  }

  async function toText(b) {
    if (typeof b === 'string') return b;
    if (b instanceof URLSearchParams) return b.toString();
    if (b instanceof Blob) return await b.text();
    if (b instanceof ArrayBuffer) return new TextDecoder().decode(b);
    if (ArrayBuffer.isView(b)) return new TextDecoder().decode(b);
    return null; // FormData, ReadableStream: can't be read without consuming it
  }

  function denyResponse(v) {
    const message = v.unavailable ? `Classifier unavailable (${v.label}): ${v.reason}` : `Blocked by ${v.label}: ${v.reason}`;
    return new ResponseC(jsonStringify({ type: 'error', error: { type: 'permission_error', message } }), {
      status: 403, statusText: 'Forbidden', headers: { 'content-type': 'application/json' },
    });
  }

  // ------------------------------------------------------------ decision ---

  /**
   * Decide on one write. Returns { allowed, verdict, model } where model holds
   * what the reply check and the cache need after an allowed model call.
   */
  async function decide(info, text) {
    let r = restricted();
    if (r === null) r = await waitForState(STATE_WAIT_MS);
    if (r === false) return { allowed: true };
    if (r === null) return { allowed: false, verdict: noGateVerdict() };
    if (info.kind === 'harmless') return { allowed: true };

    const conversationId = info.conversationId || pageConversationId();
    const relayed = !!(navigator.serviceWorker && navigator.serviceWorker.controller);
    const msg = { t: 'decide', method: info.method, url: info.url, body: text, conversationId, relayed };
    let model = null;
    if (info.kind === 'model') {
      const p = readPayload(info, text);
      const found = p.needsLastUser ? await retryTarget(conversationId, p.parent)
        : { text: p.text, hasFiles: p.hasFiles, context: await contextFor(conversationId, p.parent) };
      Object.assign(msg, found, { hasFiles: !!(found.hasFiles || p.hasFiles) });
      model = { conversationId, payload: p, text: msg.text, context: msg.context };
    }
    const v = await ask(msg);
    if (v.allowed) return { allowed: true, model: model && { ...model, token: v.token } };
    // The worker has logged this. Titles are made in the background, and so is
    // most of what the map doesn't know, so those don't interrupt the user.
    if (info.kind !== 'derived') tell({ t: 'showVerdict', verdict: v, background: info.kind === 'unknown', path: info.path });
    return { allowed: false, verdict: v };
  }

  function readPayload(info, text) {
    let body = null;
    try { body = text ? jsonParse(text) : null; } catch (e) { body = null; }
    return EP.extractModelPayload(info.name, body);
  }

  // -------------------------------------------------------------- fetch ---

  function requestMeta(input, init) {
    let method = 'GET';
    let url = '';
    if (RequestC && input instanceof RequestC) {
      method = input.method;
      url = input.url;
    } else {
      url = String(input);
    }
    if (init && init.method) method = String(init.method);
    return { method: method.toUpperCase(), url };
  }

  function gatedFetch(input, init) {
    const args = arguments;
    let meta;
    try { meta = requestMeta(input, init); } catch (e) { return origFetch.apply(W, args); }
    const info = EP.classifyRequest(meta.method, meta.url, location.href);
    org = EP.orgFromUrl(meta.url, location.href) || org;

    if (info.kind === 'passthrough') {
      const convId = EP.conversationGetId(meta.method, meta.url, location.href);
      // A conversation often loads before the state arrives; decide after the response.
      if (convId && (state === null || state === 'dead' || hasAnyRestriction())) return observeConversationGet(convId, origFetch.apply(W, args));
      return origFetch.apply(W, args);
    }
    if (restricted() === false && !hasAnyRestriction()) return origFetch.apply(W, args);

    return (async () => {
      if (restricted() === false) {
        // Restrictions exist but none is active yet: send, and keep the cache warm.
        if (info.kind !== 'model') return origFetch.apply(W, args);
        const p = readPayload(info, await bodyText(input, init));
        const resp = await origFetch.apply(W, args);
        return observeCompletion(resp, { conversationId: info.conversationId, payload: p, text: p.text, context: [] }, false);
      }
      const text = info.kind === 'harmless' ? '' : await bodyText(input, init);
      const d = await decide(info, text);
      if (!d.allowed) return denyResponse(d.verdict);
      const resp = await origFetch.apply(W, args);
      if (info.kind === 'model' && d.model) return observeCompletion(resp, d.model, true);
      return resp;
    })();
  }

  /**
   * Keep a loaded conversation for context, and while restricted take out the
   * replies that failed the reply check. Replies that were never checked in
   * full (the page was reloaded or stopped part way) are checked now, before
   * the page gets to show them.
   */
  function observeConversationGet(convId, respPromise) {
    return respPromise.then(async (resp) => {
      if (!resp || !resp.ok) return resp;
      if (state === null) await waitForState(STATE_WAIT_MS);
      // Without the worker there's no telling which replies are hidden.
      if (state === null || state === 'dead') return denyResponse(noGateVerdict());
      if (!hasAnyRestriction()) return resp;
      let json;
      try { json = await resp.clone().json(); } catch (e) { return resp; }
      const parsed = EP.parseConversation(json);
      cacheConversation(convId, parsed);
      if (!parsed || restricted() !== true) return resp;
      const st = await ask({ t: 'replyStatus', conversationId: convId }, 3 * STATE_WAIT_MS);
      if (!Array.isArray(st.awaiting)) return denyResponse(st);
      const hide = { ...st.hidden };
      const due = uncheckedReplies(parsed, st.awaiting);
      await Promise.all(due.map(async ({ uuid, token }) => {
        const before = chain(convId, uuid, contextTurns() + 2).slice(0, -1);
        const user = before[before.length - 1];
        const v = await ask({ t: 'reply', token, conversationId: convId, assistantUuid: uuid, whole: true,
          text: convs.get(convId).messages.get(uuid).text, userText: user && user.role === 'user' ? user.text : '', context: plainTurns(before.slice(0, -1)) });
        if (v.allowed) delete hide[uuid];
        else hide[uuid] = v.notice || 'Reply hidden: it could not be checked. Reload to try again.';
      }));
      if (!EP.redactConversation(json, hide)) return resp;
      return new ResponseC(jsonStringify(json), { status: resp.status, statusText: resp.statusText, headers: resp.headers });
    });
  }

  /** Which loaded replies still need a check: [{ uuid, token }]. */
  function uncheckedReplies(parsed, awaiting) {
    const replies = parsed.messages.filter((m) => m.role === 'assistant' && m.text.trim());
    const due = new Map();
    for (const a of awaiting) {
      let hits = replies.filter((m) => m.uuid === a.assistantUuid);
      if (!hits.length && a.humanUuid) hits = replies.filter((m) => m.parent === a.humanUuid);
      if (!hits.length && !a.humanUuid) hits = replies.filter((m) => m.uuid === parsed.leaf);
      for (const m of hits) due.set(m.uuid, { uuid: m.uuid, token: a.token });
    }
    return [...due.values()];
  }

  /**
   * Watch an allowed completion's stream: record the exchange in the cache
   * and, when restricted, send the reply for the reply check. If the page
   * stops listening part way, what came so far is checked.
   */
  function observeCompletion(resp, model, check) {
    if (!resp || !resp.ok || !resp.body || typeof resp.body.tee !== 'function') return resp;
    const conversationId = model.conversationId || pageConversationId();
    const p = model.payload;
    let humanUuid = p.humanUuid;
    if (model.text && conversationId && !p.needsLastUser) {
      humanUuid = humanUuid || `local-h-${nextId++}`;
      const c = conv(conversationId);
      c.messages.set(humanUuid, { parent: p.parent, role: 'user', text: model.text });
      c.leaf = humanUuid;
    }
    const [mine, theirs] = resp.body.tee();
    readStream(mine).then(({ text, assistantUuid, whole }) => {
      const aid = p.assistantUuid || assistantUuid || null;
      if (conversationId && text) {
        const c = conv(conversationId);
        const id = aid || `local-a-${nextId++}`;
        c.messages.set(id, { parent: humanUuid || p.parent || null, role: 'assistant', text });
        c.leaf = id;
      }
      if (check && state && state !== 'dead' && state.replyCheck && restricted() === true && text) {
        tell({ t: 'reply', token: model.token, whole, conversationId, assistantUuid: aid, text, userText: model.text, context: model.context });
      }
    }).catch(() => {});
    return new ResponseC(theirs, { status: resp.status, statusText: resp.statusText, headers: resp.headers });
  }

  /** Read a reply's text to the end, or to wherever the page stopped it. */
  async function readStream(stream) {
    const reader = stream.getReader();
    const dec = new TextDecoder();
    const out = { text: '', assistantUuid: null, whole: false };
    let buf = '';
    const handleLine = (line) => {
      if (!line.startsWith('data:')) return;
      const payload = line.slice(5).trim();
      if (!payload || payload === '[DONE]') return;
      let data;
      try { data = jsonParse(payload); } catch (e) { return; }
      const ev = EP.parseStreamEvent(data);
      if (ev.text) out.text += ev.text;
      if (ev.assistantUuid && !out.assistantUuid) out.assistantUuid = ev.assistantUuid;
    };
    try {
      for (;;) {
        const { value, done } = await reader.read();
        if (done) break;
        buf += dec.decode(value, { stream: true });
        let i;
        while ((i = buf.indexOf('\n')) >= 0) {
          handleLine(buf.slice(0, i).replace(/\r$/, ''));
          buf = buf.slice(i + 1);
        }
      }
      if (buf) handleLine(buf);
      out.whole = true;
    } catch (e) { /* stopped: keep what came */ }
    return out;
  }

  // ---------------------------------------------------------------- XHR ---

  const xhrMeta = new WeakMap();

  function failXhr(xhr) {
    try { Object.defineProperty(xhr, 'readyState', { configurable: true, get: () => 4 }); } catch (e) { /* ignore */ }
    for (const type of ['readystatechange', 'error', 'loadend']) {
      const ev = type === 'readystatechange' ? new Event(type) : new ProgressEvent(type);
      try { xhr.dispatchEvent(ev); } catch (e) { /* ignore */ }
    }
  }

  if (XHRp) {
    XHRp.open = function (method, url, async) {
      xhrMeta.set(this, { method: String(method || 'GET').toUpperCase(), url: String(url), async: async === undefined ? true : !!async });
      return xhrOpen.apply(this, arguments);
    };
    XHRp.send = function (body) {
      const meta = xhrMeta.get(this);
      if (!meta) return xhrSend.apply(this, arguments);
      const info = EP.classifyRequest(meta.method, meta.url, location.href);
      if (info.kind === 'passthrough' || restricted() === false) return xhrSend.apply(this, arguments);
      const xhr = this;
      const args = arguments;
      if (!meta.async) {
        // A synchronous write can't wait for a verdict.
        tell({ t: 'showVerdict', log: true, verdict: { allowed: false, label: 'Classifier Gate', reason: 'Synchronous request blocked.' } });
        throw new DOMException('Blocked by Classifier Gate', 'NetworkError');
      }
      (async () => {
        const text = info.kind === 'harmless' ? '' : await toText(body === undefined || body === null ? '' : body);
        const d = await decide(info, text);
        if (d.allowed) xhrSend.apply(xhr, args);
        else failXhr(xhr);
      })();
    };
  }

  // ------------------------------------------------------------- beacons ---

  if (NavP && origBeacon) {
    NavP.sendBeacon = function (url) {
      const info = EP.classifyRequest('POST', url, location.href);
      if (info.kind === 'passthrough' || info.kind === 'harmless') return origBeacon.apply(this, arguments);
      // A beacon can't wait. Unknown state counts as restricted.
      if (restricted() === false) return origBeacon.apply(this, arguments);
      tell({ t: 'blockedUi', reason: `Beacon blocked: ${info.method} ${info.path}` });
      return false;
    };
  }

  // ---------------------------------------------------------- WebSockets ---

  function guardedSocketHost(url) {
    try {
      const h = new URL(url, location.href).hostname;
      return EP.isClaudeHost(h) || /(^|\.)anthropic\.com$/i.test(h);
    } catch (e) {
      return true;
    }
  }

  if (WS) {
    class GatedWebSocket extends WS {
      constructor(url, protocols) {
        if ((restricted() === true || state === 'dead') && guardedSocketHost(url)) {
          tell({ t: 'showVerdict', log: true, verdict: { allowed: false, label: 'Classifier Gate', reason: 'Live connections (including voice) are blocked while a restriction is active.' } });
          throw new DOMException('Blocked by Classifier Gate while a restriction is active.', 'SecurityError');
        }
        if (protocols === undefined) super(url);
        else super(url, protocols);
      }
    }
    W.WebSocket = GatedWebSocket;
    WS.prototype.send = function () {
      if ((restricted() === true || state === 'dead') && guardedSocketHost(this.url)) {
        tell({ t: 'blockedUi', reason: 'WebSocket message blocked.' });
        try { this.close(4000, 'Blocked by Classifier Gate'); } catch (e) { /* ignore */ }
        return undefined;
      }
      return wsSend.apply(this, arguments);
    };
  }

  // ------------------------------------------------ microphone and files ---

  function blockedMedia(reason) {
    tell({ t: 'showVerdict', log: true, verdict: { allowed: false, label: 'Classifier Gate', reason } });
    return new DOMException(reason, 'NotAllowedError');
  }

  if (MDp && origGum) {
    MDp.getUserMedia = function () {
      const self = this;
      const args = arguments;
      return (async () => {
        let r = restricted();
        if (r === null) r = await waitForState(STATE_WAIT_MS);
        if (r !== false) throw blockedMedia('Voice and camera are blocked while a restriction is active.');
        return origGum.apply(self, args);
      })();
    };
  }

  if (SR && srStart) {
    SR.prototype.start = function () {
      if (restricted() !== false) {
        const self = this;
        blockedMedia('Dictation is blocked while a restriction is active.');
        later(() => { try { self.dispatchEvent(new Event('error')); } catch (e) { /* ignore */ } }, 0);
        return undefined;
      }
      return srStart.apply(this, arguments);
    };
  }

  for (const name of ['showOpenFilePicker', 'showDirectoryPicker']) {
    const orig = W[name];
    if (typeof orig !== 'function') continue;
    W[name] = function () {
      if (restricted() !== false) return Promise.reject(blockedMedia('Files are blocked while a restriction is active.'));
      return orig.apply(this, arguments);
    };
  }

  // --------------------------------------------------------------- install ---

  W.fetch = gatedFetch;
})();
