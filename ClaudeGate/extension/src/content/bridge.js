/*
 * Classifier Gate: isolated-world content script.
 *
 * - Relays between the MAIN-world request gate (over a MessagePort) and the
 *   service worker (over a runtime port).
 * - Composer gate: catches Enter and the send button while a restriction is
 *   active, asks the classifier first, and re-sends only on an allow.
 * - Blocks file and image uploads, drag and drop, and voice controls while
 *   restricted.
 * - Shows the block banner and hides replies that fail the reply check.
 */
(() => {
  'use strict';

  const C = globalThis.CGCore;
  if (!C) return;
  const PORT_MARK = '__cg_port_v1';
  const KEEPALIVE_MS = 20000;

  // Every claude.ai DOM assumption, in one place. See docs/endpoint-mapping.md.
  const SEL = {
    composer: '[data-testid="chat-input"], fieldset [contenteditable="true"], fieldset textarea',
    sendButton: [
      'button[aria-label="Send message"]', 'button[aria-label="Send Message"]', 'button[aria-label="Send"]',
      'button[data-testid="send-button"]', 'fieldset button[type="submit"]',
    ].join(', '),
    userMessage: '[data-testid="user-message"]',
    assistantMessage: '[data-testid="assistant-message"], .font-claude-response, .font-claude-message',
    voiceLabel: /\b(voice|dictat\w*|microphone|speak|talk)\b/i,
    uploadLabel: /\b(upload|attach\w*|add (files?|photos?|images?|content)|screenshot)\b/i,
  };

  // ----------------------------------------------------------------- state --

  let state = null;
  let dead = false;
  let mainPort = null;
  let swPort = null;
  let nextId = 1;
  const swPending = new Map();
  const mainPending = new Map();
  let keepalive = null;
  let boundaryTimer = null;
  let overdueTimer = null;
  let overdueAsks = 0;

  function isRestricted() {
    if (!state) return null;
    const clock = { now: Date.now(), serverHigh: state.serverHigh || 0 };
    return state.restrictions.some((r) => C.stateOf(r, clock) === 'active');
  }

  function conversationId() {
    const m = location.pathname.match(/\/chat\/([0-9a-f-]{8,})/i);
    return m ? m[1] : null;
  }

  // ----------------------------------------------------- port from MAIN ---

  window.addEventListener('message', (e) => {
    const d = e.data;
    if (!d || typeof d !== 'object' || d[PORT_MARK] !== true) return;
    // Never let page code see the handshake, accepted or not.
    e.stopImmediatePropagation();
    if (e.source !== window || mainPort || !e.ports || e.ports.length !== 1) return;
    mainPort = e.ports[0];
    mainPort.onmessage = (ev) => onMainMessage(ev.data);
    if (dead) mainPort.postMessage({ t: 'dead' });
    else if (state) mainPort.postMessage({ t: 'state', state });
  }, true);

  function toMain(msg) {
    if (mainPort) {
      try { mainPort.postMessage(msg); } catch (e) { /* ignore */ }
    }
  }

  function askMain(msg, timeoutMs) {
    return new Promise((resolve) => {
      if (!mainPort) return resolve(null);
      const id = nextId++;
      mainPending.set(id, resolve);
      setTimeout(() => { if (mainPending.has(id)) { mainPending.delete(id); resolve(null); } }, timeoutMs || 1500);
      toMain({ ...msg, id });
    });
  }

  function onMainMessage(msg) {
    if (!msg || typeof msg !== 'object') return;
    const answer = (payload) => toMain({ ...(payload || {}), t: 'answer', id: msg.id });
    switch (msg.t) {
      case 'decide':
        askSw({ t: 'decide', method: msg.method, url: msg.url, body: msg.body, conversationId: msg.conversationId,
          text: msg.text, context: msg.context, hasFiles: !!msg.hasFiles, relayed: msg.relayed === true }).then(answer);
        break;
      case 'replyStatus':
        askSw({ t: 'replyStatus', conversationId: msg.conversationId }).then(answer);
        break;
      case 'domContext':
        answer({ turns: domTurns(Number.isFinite(msg.k) ? msg.k : 4) });
        break;
      case 'reply':
        if (isRestricted() !== true) break;
        askSw({ t: 'reply', token: msg.token, whole: msg.whole, conversationId: msg.conversationId, assistantUuid: msg.assistantUuid,
          text: msg.text, userText: msg.userText, context: msg.context }).then((v) => {
          if (typeof msg.id === 'number') answer(v); // asked while loading: not on the page yet
          else if (!v.allowed) hideReply(msg.text, v);
        });
        break;
      case 'showVerdict':
        if (!msg.verdict) break;
        if (!msg.background || worthShowing(msg.path)) showVerdict(msg.verdict);
        if (msg.log) postSw({ t: 'blockedUi', conversationId: conversationId(), reason: msg.verdict.reason });
        break;
      case 'blockedUi':
        postSw({ t: 'blockedUi', conversationId: conversationId(), reason: msg.reason });
        break;
      case 'context':
        if (mainPending.has(msg.id)) {
          const r = mainPending.get(msg.id);
          mainPending.delete(msg.id);
          r(msg.turns);
        }
        break;
      default:
        break;
    }
  }

  let lastSendAt = 0;
  const shownPaths = new Set();

  /**
   * Is a blocked unknown request worth a banner? Right after a send, yes: it
   * may be how claude.ai now sends messages. After some other click, once.
   * Otherwise it is background traffic, and the log has it.
   */
  function worthShowing(path) {
    if (Date.now() - lastSendAt < 4000) return true;
    const shape = String(path).replace(/[^/]*\d[^/]*/g, '{id}');
    if (!navigator.userActivation || !navigator.userActivation.isActive || shownPaths.has(shape)) return false;
    shownPaths.add(shape);
    return true;
  }

  // ------------------------------------------------- port to the worker ---

  function markDead() {
    if (dead) return;
    dead = true;
    for (const [, r] of swPending) r(deadVerdict());
    swPending.clear();
    toMain({ t: 'dead' });
    showBanner('Classifier Gate was updated or restarted. Reload this page to keep using claude.ai.', 'warn');
  }

  function deadVerdict() {
    return { allowed: false, unavailable: true, label: 'Classifier Gate', reason: 'The extension was updated or restarted. Reload this page.' };
  }

  function connect() {
    if (dead) return null;
    if (swPort) return swPort;
    try {
      swPort = chrome.runtime.connect({ name: 'cg-bridge' });
    } catch (e) {
      markDead();
      return null;
    }
    swPort.onMessage.addListener(onSwMessage);
    swPort.onDisconnect.addListener(() => {
      void chrome.runtime.lastError;
      swPort = null;
      for (const [, r] of swPending) r({ allowed: false, unavailable: true, label: 'Classifier Gate', reason: 'Lost the connection to the extension. Try again.' });
      swPending.clear();
      if (!chrome.runtime || !chrome.runtime.id) { markDead(); return; }
      if (isRestricted() !== false) setTimeout(connect, 250);
    });
    swPort.postMessage({ t: 'hello' });
    return swPort;
  }

  function postSw(msg) {
    const p = connect();
    if (p) { try { p.postMessage(msg); } catch (e) { /* ignore */ } }
  }

  function askSw(msg, timeoutMs) {
    return new Promise((resolve) => {
      const p = connect();
      if (!p) return resolve(deadVerdict());
      const id = nextId++;
      swPending.set(id, resolve);
      setTimeout(() => {
        if (swPending.has(id)) {
          swPending.delete(id);
          resolve({ allowed: false, unavailable: true, label: 'Classifier Gate', reason: 'No verdict in time.' });
        }
      }, timeoutMs || 90000);
      try { p.postMessage({ ...msg, id }); } catch (e) {
        swPending.delete(id);
        resolve({ allowed: false, unavailable: true, label: 'Classifier Gate', reason: 'Lost the connection to the extension. Try again.' });
      }
    });
  }

  function onSwMessage(msg) {
    if (!msg || typeof msg !== 'object') return;
    if (msg.t === 'state') {
      setState(msg.state);
      return;
    }
    if (msg.t === 'reply' && swPending.has(msg.id)) {
      const r = swPending.get(msg.id);
      swPending.delete(msg.id);
      r(msg);
    }
  }

  function setState(s) {
    if (!s || !Array.isArray(s.restrictions)) return;
    state = s;
    toMain({ t: 'state', state });
    scheduleBoundary();
    const r = isRestricted();
    if (r && !keepalive) keepalive = setInterval(() => postSw({ t: 'ping' }), KEEPALIVE_MS);
    if (!r && keepalive) { clearInterval(keepalive); keepalive = null; }
    if (!r) hideBanner(true);
  }

  // Pending -> active happens here, on the local clock, without a reload.
  // At an end time, ask the worker to confirm the expiry against server time.
  function scheduleBoundary() {
    if (boundaryTimer) clearTimeout(boundaryTimer);
    boundaryTimer = null;
    if (!state) return;
    const now = Date.now();
    let next = Infinity;
    for (const r of state.restrictions) for (const t of [r.startsAt, r.endsAt]) if (t > now && t < next) next = t;
    // Past its end but not confirmed: keep asking, one timer at a time.
    if (state.restrictions.some((r) => now >= r.endsAt)) {
      if (!overdueTimer) {
        overdueTimer = setTimeout(() => { overdueTimer = null; overdueAsks++; postSw({ t: 'refresh' }); }, overdueAsks < 5 ? 1000 : 10000);
      }
    } else overdueAsks = 0;
    if (next === Infinity) return;
    boundaryTimer = setTimeout(() => {
      boundaryTimer = null;
      setState(state);
      postSw({ t: 'refresh' });
    }, Math.min(next - now + 50, 2 ** 31 - 1));
  }

  // The worker pings tabs when commitments change.
  chrome.runtime.onMessage.addListener((msg) => {
    if (msg && msg.t === 'cg-state-changed') {
      if (swPort) swPort.postMessage({ t: 'hello' });
      else connect();
    }
  });

  connect();

  // ------------------------------------------------------------------ DOM --

  function textOf(el) {
    if (!el) return '';
    if (el.tagName === 'TEXTAREA' || el.tagName === 'INPUT') return el.value || '';
    return el.innerText || el.textContent || '';
  }

  function inDocumentOrder(nodes) {
    return [...nodes].sort((a, b) => (a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING ? -1 : 1));
  }

  function domTurns(k) {
    if (!k) return [];
    const users = [...document.querySelectorAll(SEL.userMessage)].map((el) => ({ el, role: 'user' }));
    const bots = [...document.querySelectorAll(SEL.assistantMessage)]
      .filter((el) => !el.parentElement || !el.parentElement.closest(SEL.assistantMessage))
      .map((el) => ({ el, role: 'assistant' }));
    const all = [...users, ...bots];
    const ordered = inDocumentOrder(all.map((x) => x.el));
    const roleOf = new Map(all.map((x) => [x.el, x.role]));
    return ordered.slice(-k).map((el) => ({ role: roleOf.get(el), text: textOf(el).trim() })).filter((t) => t.text);
  }

  function composerFrom(target) {
    return target && target.closest ? target.closest(SEL.composer) : null;
  }

  function findComposer() {
    return document.querySelector(SEL.composer);
  }

  function sendButtonNear(composer) {
    return (composer.closest('fieldset, form') || document).querySelector(SEL.sendButton);
  }

  function isSendButton(btn) {
    return !!btn && btn.matches && btn.matches(SEL.sendButton);
  }

  function labelOf(el) {
    return [el.getAttribute('aria-label'), el.getAttribute('title'), el.getAttribute('data-testid')].filter(Boolean).join(' ');
  }

  // -------------------------------------------------------- composer gate --

  let checking = false;
  let resending = false;

  async function checkThenSend(composer) {
    if (checking) return;
    const text = textOf(composer);
    if (!C.normalizeText(text)) return;
    checking = true;
    showBanner('Checking…', 'info');
    try {
      let turns = await askMain({ t: 'getContext', conversationId: conversationId() }, 1500);
      if (!Array.isArray(turns) || !turns.length) turns = domTurns(state && Number.isFinite(state.contextTurns) ? state.contextTurns : 4);
      const v = await askSw({ t: 'precheck', text, context: turns, conversationId: conversationId() });
      if (!v || !v.allowed) {
        showVerdict(v || { allowed: false, unavailable: true, label: 'Classifier Gate', reason: 'No verdict.' });
        return;
      }
      hideBanner();
      resend(composer);
    } finally {
      checking = false;
    }
  }

  function resend(composer) {
    const btn = sendButtonNear(composer);
    resending = true;
    lastSendAt = Date.now();
    try {
      if (btn && !btn.disabled) {
        btn.click();
      } else {
        const opts = { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true, cancelable: true };
        composer.dispatchEvent(new KeyboardEvent('keydown', opts));
        composer.dispatchEvent(new KeyboardEvent('keypress', opts));
        composer.dispatchEvent(new KeyboardEvent('keyup', opts));
      }
    } finally {
      resending = false;
    }
  }

  window.addEventListener('keydown', (e) => {
    if (resending || isRestricted() === false) return;
    if (e.key !== 'Enter' || e.shiftKey || e.isComposing || e.altKey) return;
    const composer = composerFrom(e.target);
    if (!composer) return;
    e.preventDefault();
    e.stopImmediatePropagation();
    if (isRestricted() === null) {
      showVerdict({ allowed: false, unavailable: true, label: 'Classifier Gate', reason: "The gate isn't ready yet. Try again in a moment." });
      return;
    }
    checkThenSend(composer);
  }, true);

  window.addEventListener('click', (e) => {
    if (resending || isRestricted() === false) return;
    const target = e.target;
    if (!target || !target.closest) return;

    if (target.closest('input[type="file"]')) {
      e.preventDefault();
      e.stopImmediatePropagation();
      return blockedInPage('Files and images are blocked while a restriction is active.');
    }
    const btn = target.closest('button, [role="button"]');
    if (!btn) return;
    if (isSendButton(btn)) {
      e.preventDefault();
      e.stopImmediatePropagation();
      if (isRestricted() === null) return;
      const composer = composerFrom(btn) || (btn.closest('fieldset, form') || document).querySelector(SEL.composer) || findComposer();
      if (composer) checkThenSend(composer);
      return;
    }
    const label = labelOf(btn);
    if (SEL.voiceLabel.test(label)) {
      e.preventDefault();
      e.stopImmediatePropagation();
      return blockedInPage('Voice mode and dictation are blocked while a restriction is active.');
    }
    if (SEL.uploadLabel.test(label)) {
      e.preventDefault();
      e.stopImmediatePropagation();
      return blockedInPage('Files and images are blocked while a restriction is active.');
    }
  }, true);

  window.addEventListener('submit', (e) => {
    if (resending || isRestricted() === false) return;
    const form = e.target;
    if (form && form.querySelector && form.querySelector(SEL.composer)) {
      e.preventDefault();
      e.stopImmediatePropagation();
      const composer = form.querySelector(SEL.composer);
      if (composer && isRestricted() === true) checkThenSend(composer);
    }
  }, true);

  // ------------------------------------------------------- uploads, voice --

  function hasFiles(dt) {
    if (!dt) return false;
    if (dt.files && dt.files.length) return true;
    if (dt.items) for (const it of dt.items) if (it.kind === 'file') return true;
    return [...(dt.types || [])].includes('Files');
  }

  function blockedInPage(reason) {
    showVerdict({ allowed: false, unavailable: false, label: 'Classifier Gate', reason });
    postSw({ t: 'blockedUi', conversationId: conversationId(), reason });
  }

  window.addEventListener('paste', (e) => {
    if (isRestricted() === false || !hasFiles(e.clipboardData)) return;
    e.preventDefault();
    e.stopImmediatePropagation();
    blockedInPage('Pasting files and images is blocked while a restriction is active.');
  }, true);

  for (const type of ['dragenter', 'dragover', 'drop']) {
    window.addEventListener(type, (e) => {
      if (isRestricted() === false || !hasFiles(e.dataTransfer)) return;
      e.preventDefault();
      e.stopImmediatePropagation();
      if (type === 'drop') blockedInPage('Dropping files is blocked while a restriction is active.');
    }, true);
  }

  window.addEventListener('change', (e) => {
    const t = e.target;
    if (isRestricted() === false || !t || t.tagName !== 'INPUT' || t.type !== 'file') return;
    if (!t.files || !t.files.length) return;
    e.stopImmediatePropagation();
    try { t.value = ''; } catch (err) { /* ignore */ }
    blockedInPage('Files and images are blocked while a restriction is active.');
  }, true);

  // ---------------------------------------------------------- reply hiding --

  const LIKE = 0.7; // how much of a reply's opening must be in an element for it to be that reply
  const hiddenReplies = []; // { text, notice }

  function replyElements() {
    return inDocumentOrder(document.querySelectorAll(SEL.assistantMessage))
      .filter((el) => !el.parentElement || !el.parentElement.closest(SEL.assistantMessage));
  }

  function hideElement(el, notice) {
    el.dataset.cgHidden = '1';
    el.style.setProperty('display', 'none', 'important');
    const n = document.createElement('div');
    n.className = 'cg-hidden-notice';
    n.textContent = notice;
    n.style.cssText = 'margin:8px 0;padding:10px 12px;border:1px solid #c9a227;border-radius:8px;background:#fff8e1;color:#5c4300;font:14px/1.4 system-ui,sans-serif;';
    if (el.parentNode) el.parentNode.insertBefore(n, el);
  }

  /** Hide every element that shows a failed reply. Returns the ones found. */
  function hideKnown() {
    const found = new Set();
    for (const el of replyElements()) {
      if (el.dataset.cgHidden === '1') continue;
      const shown = (el.textContent || '').slice(0, 3000);
      const hit = hiddenReplies.find((h) => C.replyLikeness(h.text, shown) >= LIKE);
      if (hit) {
        hideElement(el, hit.notice);
        found.add(hit);
      }
    }
    return found;
  }

  function hideReply(text, v) {
    const notice = v.notice || `Reply hidden by ${v.label}: ${v.reason}`;
    const entry = { text: text.slice(0, 3000), notice };
    hiddenReplies.push(entry);
    if (!hideKnown().has(entry)) {
      // Not recognized on the page: hide the newest reply rather than none.
      const all = replyElements().filter((el) => el.dataset.cgHidden !== '1');
      if (all.length) hideElement(all[all.length - 1], notice);
      else showBanner(notice, 'block');
    }
    if (!replyObserver) {
      let queued = false;
      replyObserver = new MutationObserver(() => {
        if (queued || isRestricted() === false) return;
        queued = true;
        requestAnimationFrame(() => { queued = false; hideKnown(); });
      });
      replyObserver.observe(document.documentElement, { childList: true, subtree: true, characterData: true });
    }
  }

  let replyObserver = null;

  // ---------------------------------------------------------------- banner --

  let bannerHost = null;
  let bannerBox = null;
  let bannerTimer = null;

  function ensureBanner() {
    if (bannerHost && bannerHost.isConnected) return;
    bannerHost = document.createElement('div');
    bannerHost.setAttribute('data-cg-banner', '');
    bannerHost.style.cssText = 'position:fixed;left:50%;bottom:120px;transform:translateX(-50%);z-index:2147483647;max-width:min(640px,92vw);';
    const root = bannerHost.attachShadow({ mode: 'open' });
    root.innerHTML = `<style>
      .b{font:14px/1.45 system-ui,-apple-system,"Segoe UI",sans-serif;padding:10px 14px 10px 14px;border-radius:10px;
         box-shadow:0 6px 24px rgba(0,0,0,.18);display:flex;gap:10px;align-items:flex-start;border:1px solid}
      .b.block{background:#fdecea;border-color:#e0a49b;color:#5f1b10}
      .b.warn{background:#fff4e5;border-color:#e8c07a;color:#5c3b00}
      .b.info{background:#eef3fb;border-color:#b5c7e6;color:#1d3557}
      .m{flex:1;white-space:pre-wrap;word-break:break-word}
      .x{all:unset;cursor:pointer;font-size:16px;line-height:1;padding:2px 4px;opacity:.7}
      .x:hover{opacity:1}
    </style><div class="b info" role="status" aria-live="polite"><div class="m"></div><button class="x" aria-label="Dismiss">×</button></div>`;
    bannerBox = root.querySelector('.b');
    root.querySelector('.x').addEventListener('click', () => hideBanner(true));
    (document.body || document.documentElement).appendChild(bannerHost);
  }

  function showBanner(text, kind) {
    ensureBanner();
    bannerBox.className = `b ${kind || 'info'}`;
    bannerBox.querySelector('.m').textContent = text;
    bannerHost.style.display = '';
    if (bannerTimer) clearTimeout(bannerTimer);
    bannerTimer = kind === 'info' ? null : setTimeout(() => hideBanner(true), 30000);
  }

  function hideBanner(force) {
    if (!bannerHost) return;
    if (!force && bannerBox && !bannerBox.classList.contains('info')) return;
    bannerHost.style.display = 'none';
  }

  function showVerdict(v) {
    if (!v || v.allowed) return;
    if (v.unavailable) showBanner(`Classifier unavailable (${v.label || 'Classifier Gate'}). The message was not sent.\n${v.reason || ''}`.trim(), 'warn');
    else showBanner(`Blocked by ${v.label || 'Classifier Gate'}: ${v.reason || ''}`, 'block');
  }

  // A new keystroke in the composer clears an old verdict.
  window.addEventListener('input', (e) => {
    if (composerFrom(e.target) && bannerBox && !bannerBox.classList.contains('info')) hideBanner(true);
  }, true);
})();
