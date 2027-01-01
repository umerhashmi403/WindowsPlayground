/*
 * Classifier Gate: service worker.
 *
 * Owns the commitments, the classifier calls, the clock cross-check, the
 * decision log and the network backstops. It accepts exactly one write to the
 * commitments ("addRestriction"); nothing here removes, shortens, edits or
 * re-times a restriction.
 */
'use strict';

importScripts('/src/shared/core.js', '/src/shared/endpoints.js', '/src/background/logstore.js');
const C = self.CGCore;
const EP = self.__CG_ENDPOINTS__;

const KEYS = {
  restrictions: 'restrictions',
  mirror: 'restrictionsMirror',
  clock: 'clock',
  hidden: 'hiddenReplies',
  awaiting: 'awaitingReplies',
  localKey: 'localApiKey',
};
const RECENT_APPROVAL_TTL_MS = 10 * 60 * 1000;
const PASS_TTL_MS = 10 * 1000; // how long a network pass stays open if it isn't used
const AWAITING_MAX = 200;
const EXTENSION_ORIGIN = chrome.runtime.getURL('').replace(/\/$/, '');
const CLAUDE_URL_PATTERNS = ['https://claude.ai/*', 'https://*.claude.ai/*'];

// ------------------------------------------------------------------ state --

let policy = C.resolvePolicy({});
let policyRaw = {};
let localKey = '';
let restrictions = [];
let serverHigh = 0;
let hidden = {}; // assistant message uuid -> { restrictionId, label, reason, unavailable, conversationId, at }
let awaiting = {}; // token -> { conversationId, assistantUuid, humanUuid, at }: replies not checked in full yet
let loaded = false;

// Composer approvals, single use: normalized text -> { until, conversationId, asked: Set of restriction ids }
const approvals = new Map();
const bodyPasses = new Map(); // method + url + body -> expiry (for the webRequest check, single use)
const recentApproved = new Map(); // normalized text -> expiry (chat titles)
const ports = new Set();
const log = self.CGLogStore(chrome.storage.local);

const backstop = { dnr: 'off', dnrLeftOut: 0, webRequest: 'off', webRequestError: '' };
let webRequestOn = false;
let installType = '';
let lastRestricted = null;
let timeCheckInFlight = null;

function clockNow() {
  return { now: Date.now(), serverHigh };
}

function apiKey() {
  return policy.ApiKey || localKey || '';
}

function currentPartition() {
  return C.partition(restrictions, clockNow());
}

function isRestrictedNow() {
  return currentPartition().active.length > 0;
}

// ------------------------------------------------------------------ setup --

try {
  // Keep commitments out of reach of content scripts. Not every browser
  // version supports this for the local area; the worker doesn't depend on it.
  chrome.storage.local.setAccessLevel({ accessLevel: 'TRUSTED_CONTEXTS' }).catch(() => {});
} catch (e) { /* ignore */ }

const ready = init();

async function loadPolicy() {
  try {
    policyRaw = (await chrome.storage.managed.get(null)) || {};
  } catch (e) {
    policyRaw = {};
  }
  policy = C.resolvePolicy(policyRaw);
}

async function init() {
  try {
    installType = (await chrome.management.getSelf()).installType || '';
  } catch (e) {
    installType = '';
  }
  await loadPolicy();
  const got = await chrome.storage.local.get([KEYS.restrictions, KEYS.mirror, KEYS.clock, KEYS.hidden, KEYS.awaiting, KEYS.localKey]);
  restrictions = C.unionRestrictions(got[KEYS.restrictions], got[KEYS.mirror]);
  if (!sameList(got[KEYS.restrictions], restrictions) || !sameList(got[KEYS.mirror], restrictions)) {
    if (restrictions.length) await save(restrictions).catch(() => {});
  }
  serverHigh = (got[KEYS.clock] && Number.isFinite(got[KEYS.clock].serverHigh)) ? got[KEYS.clock].serverHigh : 0;
  const map = (v) => (v && typeof v === 'object' && !Array.isArray(v) ? v : {});
  hidden = map(got[KEYS.hidden]);
  awaiting = map(got[KEYS.awaiting]);
  localKey = typeof got[KEYS.localKey] === 'string' ? got[KEYS.localKey] : '';
  loaded = true;
  await clearPasses();
  await sync('init');
  purgeLog();
}

// --------------------------------------------------------- the commitments --
// One operation at a time, so two commits can't pass the cap together and the
// tamper check never sees a commit half done.

let commitQueue = Promise.resolve();

function inTurn(fn) {
  const p = commitQueue.then(fn);
  commitQueue = p.catch(() => {});
  return p;
}

/** Same commitments, field by field: storage hands objects back with their keys re-sorted. */
function sameList(list, want) {
  return Array.isArray(list) && list.length === want.length && list.every((r, i) => C.sameRestriction(r, want[i]));
}

/** Store the list, both copies at once. If there is no room, the log makes some. */
async function save(list) {
  const items = { [KEYS.restrictions]: list, [KEYS.mirror]: list };
  try {
    await chrome.storage.local.set(items);
  } catch (e) {
    await log.shrink().catch(() => {});
    await chrome.storage.local.set(items);
  }
}

/**
 * Tamper repair: the stored list may only grow. Runs after every change to
 * the stored keys and compares with what is in storage by then.
 */
function checkStoredRestrictions() {
  return inTurn(async () => {
    const got = await chrome.storage.local.get([KEYS.restrictions, KEYS.mirror]);
    if (sameList(got[KEYS.restrictions], restrictions) && sameList(got[KEYS.mirror], restrictions)) return;
    restrictions = C.unionRestrictions(restrictions, C.unionRestrictions(got[KEYS.restrictions], got[KEYS.mirror]));
    await save(restrictions);
    appendLog({ kind: 'tamper', allowed: false, reason: 'Stored restrictions changed outside the commit flow; restored.' });
    sync('commit');
  });
}

// ---------------------------------------------------------- state changes --

let syncQueue = Promise.resolve();

/**
 * Bring everything in line with the current state: network rules, the
 * webRequest check, the badge, alarms and connected tabs.
 */
function sync(reason) {
  if (!loaded) return Promise.resolve();
  const p = syncQueue.then(() => syncNow(reason));
  syncQueue = p.catch(() => {});
  return p;
}

async function syncNow(reason) {
  const clock = clockNow();
  const part = C.partition(restrictions, clock);
  const restricted = part.active.length > 0;

  if (part.active.some((r) => C.awaitingExpiryCheck(r, clock))) maybeCheckServerTime();

  await applyNetworkRules(restricted);
  if (restricted) enableWebRequest();
  else disableWebRequest();

  try {
    await chrome.action.setBadgeText({ text: restricted ? String(part.active.length) : '' });
    await chrome.action.setBadgeBackgroundColor({ color: '#8a2c0d' });
  } catch (e) { /* ignore */ }

  const next = C.nextBoundary(restrictions, clock);
  if (next) chrome.alarms.create('cg-boundary', { when: next + 500 });
  else chrome.alarms.clear('cg-boundary');

  if (restricted !== lastRestricted || reason === 'commit' || reason === 'clock') {
    lastRestricted = restricted;
    broadcast();
  }
  if (dropOldReplies()) await saveReplies();
}

chrome.alarms.onAlarm.addListener((alarm) => {
  ready.then(() => {
    if (alarm.name === 'cg-time-check') checkServerTime();
    if (alarm.name === 'cg-log-purge') purgeLog();
    sync('alarm');
  });
});

chrome.runtime.onStartup.addListener(() => { ready.then(() => sync('startup')); });
chrome.runtime.onInstalled.addListener(() => { ready.then(() => sync('installed')); });

chrome.storage.onChanged.addListener((changes, area) => {
  if (area === 'managed') {
    loadPolicy().then(() => {
      appendLog({ kind: 'policy', allowed: true, reason: 'Admin policy changed.' });
      sync('policy');
    });
    return;
  }
  if (area !== 'local' || !loaded) return;
  if (changes[KEYS.restrictions] || changes[KEYS.mirror]) checkStoredRestrictions();
});

// ------------------------------------------------------------------ clock --

function noteServerDate(dateHeader) {
  const t = C.parseHttpDate(dateHeader);
  if (!t || t <= serverHigh) return;
  const before = isRestrictedNow();
  serverHigh = t;
  chrome.storage.local.set({ [KEYS.clock]: { serverHigh, localAt: Date.now() } }).catch(() => {});
  if (isRestrictedNow() !== before) sync('clock');
}

let lastTimeCheckAt = 0;

/** Throttled entry point: at most one check every 20 s, and always another one to come. */
function maybeCheckServerTime() {
  if (timeCheckInFlight) return timeCheckInFlight;
  const age = Date.now() - lastTimeCheckAt;
  if (age >= 0 && age < 20000) {
    chrome.alarms.create('cg-time-check', { when: Date.now() + 30000 });
    return Promise.resolve();
  }
  return checkServerTime();
}

/**
 * Ask the API host for the time. Used only when the local clock says a
 * restriction is over: it stays in force until the server agrees.
 */
function checkServerTime() {
  if (timeCheckInFlight) return timeCheckInFlight;
  lastTimeCheckAt = Date.now();
  timeCheckInFlight = (async () => {
    const ctl = new AbortController();
    const timer = setTimeout(() => ctl.abort(), 10000);
    try {
      const resp = await fetch(C.TIME_CHECK_URL, { method: 'GET', cache: 'no-store', credentials: 'omit', signal: ctl.signal });
      const header = resp.headers.get('date');
      if (!header) {
        // No readable Date header: fall back to the local clock rather than
        // never letting a restriction end. Logged so it can be noticed.
        const latestDue = Math.max(0, ...restrictions.filter((r) => Date.now() >= r.endsAt).map((r) => r.endsAt));
        if (latestDue > serverHigh) {
          serverHigh = latestDue;
          await chrome.storage.local.set({ [KEYS.clock]: { serverHigh, localAt: Date.now(), fallback: true } }).catch(() => {});
          appendLog({ kind: 'clock', allowed: true, reason: 'Server response had no Date header; used the local clock.' });
        }
      } else {
        noteServerDate(header);
      }
    } catch (e) {
      // Unreachable: the restriction stays in force. Try again in a minute.
    } finally {
      clearTimeout(timer);
    }
    const clock = clockNow();
    const waiting = restrictions.filter((r) => C.awaitingExpiryCheck(r, clock));
    if (waiting.length) {
      // Server is behind the local clock (or unreachable): recheck once the
      // server should have caught up, at least 30 s from now.
      const gap = Math.max(...waiting.map((r) => r.endsAt - serverHigh));
      chrome.alarms.create('cg-time-check', { when: Date.now() + Math.max(30000, Math.min(gap + 1000, 3600000)) });
    }
    timeCheckInFlight = null;
    await sync('clock');
  })();
  return timeCheckInFlight;
}

// ----------------------------------------------------------- network rules --
// The browser stores these rules, so they hold while this worker is stopped
// and across a browser restart. They are defined in endpoints.js.

const RULE_IDS = Array.from({ length: 100 }, (_, i) => EP.RULE_BASE + i);
let rulesApplied = null; // what the rules currently reflect, as far as this worker knows

async function applyNetworkRules(restricted) {
  if (rulesApplied === restricted) return;
  try {
    await chrome.declarativeNetRequest.updateDynamicRules({ removeRuleIds: RULE_IDS, addRules: restricted ? EP.blockRules() : [] });
    backstop.dnr = restricted ? 'active' : 'off';
    rulesApplied = restricted;
    backstop.dnrLeftOut = 0;
    // The exceptions one by one: one the browser can't take must not cost the rest.
    for (const rule of restricted ? EP.harmlessRules() : []) {
      await chrome.declarativeNetRequest.updateDynamicRules({ addRules: [rule] }).catch(() => { backstop.dnrLeftOut++; });
    }
  } catch (e) {
    rulesApplied = null;
    backstop.dnr = 'error: ' + e.message;
  }
}

/** Open passes: rule id -> { method, url, timer }. They last seconds, and not past a restart. */
const passes = new Map();
let nextPass = 1;

async function grantPass(method, url, from) {
  const rule = EP.passRule(nextPass, method, url, from.tabId, from.relayed);
  if (!rule) return;
  nextPass = nextPass % 5000 + 1;
  await chrome.declarativeNetRequest.updateSessionRules({ removeRuleIds: [rule.id], addRules: [rule] });
  passes.set(rule.id, { method, url, timer: setTimeout(() => closePass(rule.id), PASS_TTL_MS) });
}

function closePass(id) {
  const p = passes.get(id);
  if (!p) return;
  clearTimeout(p.timer);
  passes.delete(id);
  chrome.declarativeNetRequest.updateSessionRules({ removeRuleIds: [id] }).catch(() => {});
}

/** A pass is for one request: close it once a request has used it. */
function onSendHeaders(details) {
  for (const [id, p] of passes) {
    if (p.method === details.method && p.url === details.url) return closePass(id);
  }
}

/** Passes left by a worker that was stopped part way. */
async function clearPasses() {
  try {
    const old = await chrome.declarativeNetRequest.getSessionRules();
    if (old.length) await chrome.declarativeNetRequest.updateSessionRules({ removeRuleIds: old.map((r) => r.id) });
  } catch (e) { /* they are only allow rules for addresses already approved */ }
}

function decodeBody(requestBody) {
  if (!requestBody) return '';
  if (requestBody.error) return null;
  if (requestBody.formData) return null;
  if (!Array.isArray(requestBody.raw)) return '';
  const chunks = [];
  let total = 0;
  for (const part of requestBody.raw) {
    if (!part.bytes) return null; // file-backed body
    const u8 = new Uint8Array(part.bytes);
    chunks.push(u8);
    total += u8.length;
  }
  const all = new Uint8Array(total);
  let off = 0;
  for (const c of chunks) { all.set(c, off); off += c.length; }
  return new TextDecoder().decode(all);
}

function bodyKey(method, url, body) {
  return `${String(method).toUpperCase()} ${url}\n${body || ''}`;
}

function takeFromMap(map, key) {
  const exp = map.get(key);
  if (exp === undefined) return false;
  map.delete(key);
  return exp >= Date.now();
}

function pruneMaps() {
  const now = Date.now();
  for (const m of [bodyPasses, recentApproved]) for (const [k, exp] of m) if (exp < now) m.delete(k);
  for (const [k, a] of approvals) if (a.until < now) approvals.delete(k);
}

/**
 * Blocking webRequest listener, available only when the extension is
 * installed by policy. It compares the body of each model call with the one
 * that was approved. The network rules already refuse everything without a
 * pass, so nothing is lost while the worker starts and this can't answer yet.
 */
function onBeforeRequest(details) {
  if (!loaded || !isRestrictedNow()) return {};
  const c = EP.classifyRequest(details.method, details.url);
  if (c.kind === 'passthrough' || c.kind === 'harmless') return {};
  if (c.kind === 'model' || c.kind === 'derived') {
    const body = decodeBody(details.requestBody);
    if (body !== null && takeFromMap(bodyPasses, bodyKey(details.method, details.url, body))) return {};
  }
  appendLog({ kind: 'network', allowed: false, conversationId: c.conversationId || null, once: true,
    reason: `Blocked at the network: ${c.method} ${shapeOf(c.path)} (${c.kind}${c.name ? ': ' + c.name : ''}) with no approval.` });
  return { cancel: true };
}

function enableWebRequest() {
  if (!chrome.webRequest) {
    backstop.webRequest = 'unavailable';
    backstop.webRequestError = 'webRequest API missing';
    return;
  }
  if (!chrome.webRequest.onSendHeaders.hasListener(onSendHeaders)) {
    chrome.webRequest.onSendHeaders.addListener(onSendHeaders, { urls: CLAUDE_URL_PATTERNS });
  }
  if (webRequestOn) return;
  // Blocking listeners only take effect for an extension installed by policy.
  // Elsewhere the browser may accept the listener but never let it block, so
  // go by the install type rather than by whether addListener throws.
  if (installType !== 'admin') {
    backstop.webRequest = 'unavailable';
    backstop.webRequestError = `not installed by policy; install type: ${installType || 'unknown'}`;
    return;
  }
  try {
    chrome.webRequest.onBeforeRequest.addListener(onBeforeRequest, { urls: CLAUDE_URL_PATTERNS }, ['blocking', 'requestBody']);
    webRequestOn = true;
    backstop.webRequest = 'active';
    backstop.webRequestError = '';
  } catch (e) {
    backstop.webRequest = 'unavailable';
    backstop.webRequestError = String(e && e.message || e);
  }
}

function disableWebRequest() {
  if (chrome.webRequest) {
    chrome.webRequest.onSendHeaders.removeListener(onSendHeaders);
    chrome.webRequest.onBeforeRequest.removeListener(onBeforeRequest);
  }
  webRequestOn = false;
  backstop.webRequest = 'off';
  backstop.webRequestError = '';
}

// ------------------------------------------------------------- classifier --

async function classifyOne(restriction, item, key) {
  const req = C.buildClassifierRequest(restriction, item, policy, key);
  const ctl = new AbortController();
  const timer = setTimeout(() => ctl.abort(), policy.ClassifierTimeoutSeconds * 1000);
  try {
    const resp = await fetch(req.url, {
      method: 'POST', headers: req.headers, body: JSON.stringify(req.body),
      signal: ctl.signal, cache: 'no-store', credentials: 'omit',
    });
    noteServerDate(resp.headers.get('date'));
    let json = null;
    try { json = await resp.json(); } catch (e) { json = null; }
    return C.parseClassifierResponse(resp.status, json);
  } catch (e) {
    return { ok: false, error: e && e.name === 'AbortError' ? 'Timed out' : 'Network error' };
  } finally {
    clearTimeout(timer);
  }
}

async function classifyWithRetry(restriction, item, key) {
  let res = await classifyOne(restriction, item, key);
  if (!res.ok) res = await classifyOne(restriction, item, key);
  return { restriction, ...res };
}

/** Run every active restriction in parallel; allowed only if all allow. */
async function classifyAll(item, actives) {
  const key = apiKey();
  if (!actives.length) return { allowed: true };
  if (!key) {
    return C.combineVerdicts(actives.map((r) => ({ restriction: r, ok: false, error: 'No API key in admin policy' })));
  }
  const results = await Promise.all(actives.map((r) => classifyWithRetry(r, item, key)));
  return C.combineVerdicts(results);
}

// --------------------------------------------------------------- decisions --

const NOT_FILES = 'Files and images are blocked while a restriction is active.';
const TOO_LONG = 'The message is too long to check.';

function verdictOut(v, extra) {
  return { allowed: !!v.allowed, unavailable: !!v.unavailable, label: v.label || '', reason: v.reason || '', ...extra };
}

function denyLocal(reason, label) {
  return { allowed: false, unavailable: false, label: label || 'Classifier Gate', reason };
}

/**
 * Ask every active restriction that hasn't been asked yet, until none is
 * left: one can start while the classifier is still thinking.
 */
async function judge(item, asked = new Set()) {
  let calls = 0;
  for (;;) {
    const due = currentPartition().active.filter((r) => !asked.has(r.id));
    if (!due.length) return { allowed: true, asked, calls };
    const v = await classifyAll(item, due);
    calls += due.length;
    for (const r of due) asked.add(r.id);
    if (!v.allowed) return { ...v, asked, calls };
  }
}

/** Is anything in force right now? Makes sure the network rules say the same. */
async function restrictedNow() {
  await ready;
  const restricted = isRestrictedNow();
  if (rulesApplied !== restricted) await sync('decide');
  return restricted;
}

/** Composer check: classify before the page sends, and remember the approval. */
async function handlePrecheck(msg) {
  if (!await restrictedNow()) return { allowed: true };
  const conversationId = msg.conversationId || null;
  const text = typeof msg.text === 'string' ? msg.text : '';
  const norm = C.normalizeText(text);
  if (!norm) return denyLocal('Nothing to send.');
  if (text.length > policy.MaxClassifiedChars) return denyLocal(TOO_LONG);
  const v = await judge({ kind: 'message', text, context: sanitizeContext(msg.context) });
  if (v.allowed) approvals.set(norm, { until: Date.now() + C.APPROVAL_TTL_MS, conversationId, asked: v.asked });
  appendLog({ kind: 'composer', conversationId, allowed: v.allowed, unavailable: v.unavailable,
    label: v.label, restrictionIds: [...v.asked], reason: v.allowed ? 'Allowed by every active restriction.' : v.reason, text });
  return verdictOut(v);
}

/**
 * Use up the composer's approval for this text, if it was given for this
 * conversation. Returns the restrictions it already asked. An approval from a
 * new chat has no conversation yet, so it only fits a message with nothing
 * before it.
 */
function takeApproval(norm, conversationId, context) {
  const a = approvals.get(norm);
  if (!a) return null;
  const fits = a.conversationId ? a.conversationId === conversationId : !context.length;
  if (!fits) return null;
  approvals.delete(norm);
  return a.until >= Date.now() ? a.asked : null;
}

/** Let one approved request through the network layer. */
async function openWay(c, body, from) {
  bodyPasses.set(bodyKey(c.method, c.url, body), Date.now() + C.APPROVAL_TTL_MS);
  await grantPass(c.method, c.url, from);
}

function readJson(text) {
  try { return JSON.parse(text); } catch (e) { return null; }
}

/** Request gate: decide on one request the page is about to send. */
async function handleDecide(msg, tabId) {
  if (!await restrictedNow()) return { allowed: true };
  const from = { tabId, relayed: msg.relayed === true };
  pruneMaps();
  const conversationId = msg.conversationId || null;
  const c = EP.classifyRequest(msg.method, msg.url);
  const deny = (v, extra) => {
    appendLog({ kind: 'request', conversationId, allowed: false, unavailable: !!v.unavailable, label: v.label, reason: v.reason,
      restrictionIds: currentPartition().active.map((r) => r.id), ...extra });
    return verdictOut(v);
  };

  switch (c.kind) {
    case 'passthrough':
    case 'harmless':
      return { allowed: true };
    case 'blocked':
      return deny(denyLocal(c.name === 'voice' ? 'Voice is blocked while a restriction is active.' : NOT_FILES), { text: `${c.method} ${c.path}` });
    case 'external':
      return deny(denyLocal('Direct calls to the Anthropic API from the page are blocked while a restriction is active.'));
    case 'unknown':
      return deny(denyLocal(`Unrecognized request blocked while a restriction is active (${c.method} ${shapeOf(c.path)}).`), { once: true });
    case 'derived': {
      const body = readJson(msg.body);
      const texts = EP.titleTexts(body && body[c.field]).map(C.normalizeText);
      if (texts.length && texts.every((t) => (recentApproved.get(t) || 0) >= Date.now())) {
        await openWay(c, msg.body, from);
        return { allowed: true };
      }
      return deny(denyLocal('Chat title not made: its text was not approved in the last 10 minutes.'), { once: true });
    }
    case 'model':
      return decideModelCall(msg, c, conversationId, from, deny);
    default:
      return deny(denyLocal('Unrecognized request blocked.'), { once: true });
  }
}

async function decideModelCall(msg, c, conversationId, from, deny) {
  // Read the message from the body that will be sent, not from what the page
  // says it is. A retry's body has no message; the page looked it up.
  const p = EP.extractModelPayload(c.name, readJson(msg.body));
  const found = p.needsLastUser && typeof msg.text === 'string' && msg.text.trim() ? msg.text : null;
  const text = p.needsLastUser ? (found && [found, ...p.side].join('\n\n')) : p.text;
  if (p.hasFiles || msg.hasFiles) return deny(denyLocal(NOT_FILES), { text: text || '' });
  const norm = C.normalizeText(text);
  if (!norm) {
    return deny(denyLocal(p.needsLastUser ? "Couldn't find the message being retried, so the retry was blocked."
      : "Couldn't read the message, so it was blocked."), { text: `${c.method} ${c.path}` });
  }
  if (text.length > policy.MaxClassifiedChars) return deny(denyLocal(TOO_LONG), { text });

  const context = sanitizeContext(msg.context, norm);
  const asked = takeApproval(norm, conversationId, context) || undefined;
  const v = await judge({ kind: 'message', text, context }, asked);
  let token = null;
  if (v.allowed) {
    await openWay(c, msg.body, from);
    recentApproved.set(C.normalizeText(p.prompt || found), Date.now() + RECENT_APPROVAL_TTL_MS);
    if (policy.ReplyCheck) token = await expectReply(conversationId, p);
  }
  appendLog({ kind: c.name === 'retry' ? 'retry' : 'request', conversationId, allowed: v.allowed, unavailable: v.unavailable,
    label: v.label, restrictionIds: [...v.asked], text,
    reason: v.allowed ? (v.calls ? 'Allowed by every active restriction.' : 'Approved by the composer check.') : v.reason });
  return verdictOut(v, { token });
}

// ------------------------------------------------------------- reply check --
// Every approved message leaves a note that its reply is still to be checked.
// The note goes away only when the whole reply has been judged, so stopping
// or reloading part way doesn't skip the check: the page asks for open notes
// each time it loads the conversation.

async function expectReply(conversationId, p) {
  const token = crypto.randomUUID();
  awaiting[token] = { conversationId, assistantUuid: p.assistantUuid, humanUuid: p.humanUuid || p.parent, at: Date.now() };
  const tokens = Object.keys(awaiting);
  if (tokens.length > AWAITING_MAX) {
    tokens.sort((a, b) => awaiting[a].at - awaiting[b].at);
    for (const t of tokens.slice(0, tokens.length - AWAITING_MAX)) delete awaiting[t];
  }
  await saveReplies();
  return token;
}

/** Forget notes whose restriction has ended. Returns whether there were any. */
function dropOldReplies() {
  const live = new Set(restrictions.filter((r) => C.stateOf(r, clockNow()) !== 'expired').map((r) => r.id));
  const old = Object.keys(hidden).filter((k) => !live.has(hidden[k].restrictionId));
  for (const k of old) delete hidden[k];
  const done = !live.size && Object.keys(awaiting).length > 0;
  if (done) awaiting = {};
  return old.length > 0 || done;
}

async function saveReplies() {
  dropOldReplies();
  await chrome.storage.local.set({ [KEYS.hidden]: hidden, [KEYS.awaiting]: awaiting }).catch(() => {});
}

/** What the page has to do with a conversation it just loaded. */
async function handleReplyStatus(msg) {
  await ready;
  if (!isRestrictedNow()) return { hidden: {}, awaiting: [] };
  const out = { hidden: {}, awaiting: [] };
  for (const [uuid, h] of Object.entries(hidden)) if (h.conversationId === msg.conversationId) out.hidden[uuid] = hiddenNotice(h);
  for (const [token, a] of Object.entries(awaiting)) {
    if (a.conversationId === msg.conversationId) out.awaiting.push({ token, assistantUuid: a.assistantUuid, humanUuid: a.humanUuid });
  }
  return out;
}

/**
 * Reply check: classify a reply and hide it if it fails.
 *   whole  false when the page stopped listening before the reply ended
 */
async function handleReply(msg) {
  await ready;
  if (!isRestrictedNow() || !policy.ReplyCheck) return { allowed: true };
  const uuid = typeof msg.assistantUuid === 'string' && msg.assistantUuid ? msg.assistantUuid : null;
  const conversationId = msg.conversationId || null;
  const text = typeof msg.text === 'string' ? msg.text : '';
  if (!text.trim()) return { allowed: true };
  const context = sanitizeContext(msg.context);
  if (typeof msg.userText === 'string' && msg.userText) context.push({ role: 'user', text: msg.userText });
  const v = await judge({ kind: 'reply', text: text.slice(0, policy.MaxClassifiedChars), context });
  appendLog({ kind: 'reply', conversationId, allowed: v.allowed, unavailable: v.unavailable, label: v.label, restrictionIds: [...v.asked],
    reason: v.allowed ? (msg.whole === false ? 'The part received is allowed.' : 'Reply allowed.') : v.reason, text });
  if (uuid) {
    if (v.allowed) delete hidden[uuid];
    else {
      hidden[uuid] = { restrictionId: v.restrictionId, label: v.label, reason: v.reason, unavailable: !!v.unavailable, conversationId, at: Date.now() };
    }
  }
  // Judged for good only if all of it was seen and the classifier answered.
  if (msg.token && awaiting[msg.token] && msg.whole !== false && !v.unavailable) delete awaiting[msg.token];
  await saveReplies();
  return verdictOut(v, { notice: v.allowed ? '' : hiddenNotice(v) });
}

/** The last turns, without the message itself if the page already shows it. */
function sanitizeContext(ctx, norm) {
  const turns = (Array.isArray(ctx) ? ctx : []).filter((t) => t && typeof t.text === 'string' && t.text.trim())
    .map((t) => ({ role: t.role === 'assistant' ? 'assistant' : 'user', text: t.text }));
  const last = turns[turns.length - 1];
  if (norm && last && last.role === 'user' && C.normalizeText(last.text) === norm) turns.pop();
  return policy.ContextTurns ? turns.slice(-policy.ContextTurns) : [];
}

function hiddenNotice(h) {
  return h.unavailable ? `Reply hidden: classifier unavailable (${h.label}).` : `Reply hidden by ${h.label}: ${h.reason}`;
}

// ---------------------------------------------------------------- commits --

async function handleAddRestriction(input) {
  await ready;
  await loadPolicy();
  return inTurn(async () => {
    const v = C.validateNewRestriction(input, policy, restrictions, clockNow(), crypto.randomUUID());
    if (!v.ok) return { ok: false, error: v.error };
    // Saved first, in force second: a commitment that isn't on disk isn't one.
    const next = C.unionRestrictions(restrictions, [v.record]);
    try {
      await save(next);
    } catch (e) {
      return { ok: false, error: `The commitment could not be saved, so it was not made (${e && e.message || e}).` };
    }
    restrictions = next;
    appendLog({ kind: 'commit', allowed: true, label: v.record.label, restrictionIds: [v.record.id],
      reason: `Committed: ${new Date(v.record.startsAt).toLocaleString()} to ${new Date(v.record.endsAt).toLocaleString()}.`, text: v.record.text });
    await sync('commit');
    return { ok: true, record: v.record };
  });
}

// --------------------------------------------------------------------- log --

const ONCE_MS = 10 * 60 * 1000;
const loggedOnce = new Map(); // reason -> until when repeats are left out

/** A path with its ids taken out, so repeats look the same. */
function shapeOf(path) {
  return path.split('/').map((s) => (/\d/.test(s) && s.length > 8 ? '{id}' : s)).join('/');
}

function logCutoff() {
  return Date.now() - policy.LogRetentionDays * C.DAY;
}

/** once: background noise; the same line is logged at most every 10 minutes. */
function appendLog(entry) {
  const now = Date.now();
  if (entry.once) {
    for (const [k, until] of loggedOnce) if (until < now) loggedOnce.delete(k);
    if (loggedOnce.has(entry.reason)) return;
    loggedOnce.set(entry.reason, now + ONCE_MS);
  }
  log.append({
    t: now,
    kind: entry.kind,
    conversationId: entry.conversationId || null,
    allowed: !!entry.allowed,
    unavailable: !!entry.unavailable,
    label: entry.label || '',
    restrictionIds: entry.restrictionIds || [],
    reason: entry.reason || '',
    text: policy.LogMessageText && typeof entry.text === 'string' ? entry.text.slice(0, 20000) : '',
  }).then(() => { if (!purgePlanned) planPurge(); }).catch(() => {});
}

let purgePlanned = false;

function planPurge() {
  purgePlanned = true;
  chrome.alarms.create('cg-log-purge', { delayInMinutes: 24 * 60 });
}

/** Delete entries past their retention, daily for as long as there are any. */
function purgeLog() {
  log.purge(logCutoff()).then((left) => {
    purgePlanned = false;
    if (left) planPurge();
  }).catch(() => {});
}

// ------------------------------------------------------------ state views --

function contentState() {
  const clock = clockNow();
  return {
    restrictions: restrictions.filter((r) => C.stateOf(r, clock) !== 'expired')
      .map((r) => ({ id: r.id, label: r.label, startsAt: r.startsAt, endsAt: r.endsAt })),
    serverHigh,
    replyCheck: policy.ReplyCheck,
    contextTurns: policy.ContextTurns,
  };
}

function fullState() {
  const clock = clockNow();
  const part = C.partition(restrictions, clock);
  return {
    now: clock.now,
    serverHigh,
    pending: part.pending,
    active: part.active,
    expired: part.expired,
    awaitingExpiry: part.active.filter((r) => C.awaitingExpiryCheck(r, clock)).map((r) => r.id),
    nextSlot: C.nextSlotFree(restrictions, clock),
    policy: { ...policy, ApiKey: undefined },
    policySet: Object.keys(policyRaw),
    hasPolicyKey: !!policy.ApiKey,
    hasLocalKey: !!localKey,
    backstop: { ...backstop },
    confirmPhrase: C.CONFIRM_PHRASE,
    version: chrome.runtime.getManifest().version,
  };
}

function broadcast() {
  const state = contentState();
  const reached = new Set();
  for (const p of ports) {
    try {
      p.postMessage({ t: 'state', state });
      if (p.sender.tab) reached.add(p.sender.tab.id);
    } catch (e) { /* ignore */ }
  }
  // Pages let their connection lapse while nothing is active; wake those.
  chrome.tabs.query({ url: CLAUDE_URL_PATTERNS }).then((tabs) => {
    for (const tab of tabs) if (!reached.has(tab.id)) chrome.tabs.sendMessage(tab.id, { t: 'cg-state-changed' }).catch(() => {});
  }).catch(() => {});
}

// --------------------------------------------------------------- messaging --

function isExtensionPage(sender) {
  return sender && sender.id === chrome.runtime.id && typeof sender.url === 'string' &&
    sender.url.startsWith(EXTENSION_ORIGIN + '/');
}

function isClaudeContent(sender) {
  if (!sender || sender.id !== chrome.runtime.id) return false;
  // about:blank frames inherit the page's origin; sender.origin carries it.
  if (typeof sender.origin === 'string' && /^https:\/\/([a-z0-9-]+\.)*claude\.ai$/i.test(sender.origin)) return true;
  try {
    const u = new URL(sender.url);
    return u.protocol === 'https:' && EP.isClaudeHost(u.hostname);
  } catch (e) {
    return false;
  }
}

// One-shot messages from the popup and the log page. There is no handler that
// removes, shortens, edits or re-times a restriction.
chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (!msg || typeof msg !== 'object') return false;
  const page = isExtensionPage(sender);
  const run = async () => {
    switch (msg.t) {
      case 'getState':
        await ready;
        return page ? fullState() : contentState();
      case 'refresh':
        await ready;
        await loadPolicy();
        await sync('refresh');
        if (currentPartition().active.some((r) => C.awaitingExpiryCheck(r, clockNow()))) await maybeCheckServerTime();
        return page ? fullState() : contentState();
      case 'addRestriction':
        if (!page) return { ok: false, error: 'Not allowed from here.' };
        return handleAddRestriction(msg.input);
      case 'getLog': {
        if (!page) return { ok: false, error: 'Not allowed from here.' };
        await ready;
        return { ok: true, log: await log.read(logCutoff()) };
      }
      case 'setLocalKey': {
        if (!page) return { ok: false, error: 'Not allowed from here.' };
        await ready;
        if (policy.ApiKey) return { ok: false, error: 'Admin policy sets the key; the local key is not used.' };
        localKey = typeof msg.key === 'string' ? msg.key.trim() : '';
        await chrome.storage.local.set({ [KEYS.localKey]: localKey });
        appendLog({ kind: 'policy', allowed: true, reason: localKey ? 'Local API key set.' : 'Local API key cleared.' });
        return { ok: true };
      }
      default:
        return { ok: false, error: 'Unknown request.' };
    }
  };
  run().then(sendResponse, (e) => sendResponse({ ok: false, error: String(e && e.message || e) }));
  return true;
});

// Long-lived connection from each claude.ai frame's isolated-world script.
chrome.runtime.onConnect.addListener((port) => {
  if (port.name !== 'cg-bridge' || !isClaudeContent(port.sender)) {
    port.disconnect();
    return;
  }
  ports.add(port);
  port.onDisconnect.addListener(() => ports.delete(port));
  port.onMessage.addListener((msg) => {
    if (!msg || typeof msg !== 'object') return;
    const reply = (payload) => { try { port.postMessage({ ...(payload || {}), t: 'reply', id: msg.id }); } catch (e) { /* gone */ } };
    const fail = (e) => reply({ allowed: false, unavailable: true, label: 'Classifier Gate', reason: 'Internal error: ' + (e && e.message || e) });
    switch (msg.t) {
      case 'hello':
        ready.then(() => port.postMessage({ t: 'state', state: contentState() }));
        break;
      case 'ping':
        break; // keeps the worker alive while a restriction is active
      case 'refresh':
        ready.then(async () => {
          if (currentPartition().active.some((r) => C.awaitingExpiryCheck(r, clockNow()))) await maybeCheckServerTime();
          await sync('refresh');
          port.postMessage({ t: 'state', state: contentState() });
        });
        break;
      case 'precheck':
        handlePrecheck(msg).then(reply, fail);
        break;
      case 'decide':
        handleDecide(msg, port.sender.tab && port.sender.tab.id).then(reply, fail);
        break;
      case 'reply':
        handleReply(msg).then(reply, fail);
        break;
      case 'replyStatus':
        handleReplyStatus(msg).then(reply, fail);
        break;
      case 'blockedUi':
        ready.then(() => {
          if (!isRestrictedNow()) return;
          appendLog({ kind: 'blocked', conversationId: msg.conversationId || null, allowed: false, once: true,
            reason: typeof msg.reason === 'string' ? msg.reason.slice(0, 300) : 'Blocked in the page.' });
        });
        break;
      default:
        reply({ allowed: false, reason: 'Unknown request.' });
    }
  });
});
