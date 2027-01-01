/*
 * Runs the real service worker (sw.js) under Node with a fake chrome API, a
 * fake clock and a fake network, so weeks pass in milliseconds and failures
 * can be placed exactly.
 *
 * World  what outlives a worker: storage, alarms, rules, the clock, the network
 * start()/stop()  a worker instance; an alarm or a message starts it again
 *
 * Set CG_EXT to test another copy of the extension.
 */
'use strict';
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const EXT = process.env.CG_EXT || path.join(__dirname, '..', '..', 'extension');
const EXT_ID = 'abcdefghijklmnopabcdefghijklmnop';
const ORIGIN = `chrome-extension://${EXT_ID}`;
const QUOTA_BYTES = 10485760; // chrome.storage.local without unlimitedStorage
const ORG = 'https://claude.ai/api/organizations/0f1e2d3c-aaaa-bbbb-cccc-111122223333';

const flush = async () => { for (let i = 0; i < 12; i++) await new Promise((r) => setImmediate(r)); };

/** Storage hands back copies, with keys in sorted order. */
function clone(v) {
  if (Array.isArray(v)) return v.map(clone);
  if (v && typeof v === 'object') return Object.fromEntries(Object.keys(v).sort().map((k) => [k, clone(v[k])]));
  return v;
}

class Emitter {
  constructor() { this.fns = new Set(); this.extra = new Map(); }
  addListener(fn, ...extra) { this.fns.add(fn); this.extra.set(fn, extra); }
  removeListener(fn) { this.fns.delete(fn); }
  hasListener(fn) { return this.fns.has(fn); }
  emit(...args) { return [...this.fns].map((fn) => fn(...args)); }
}

class World {
  constructor(opts = {}) {
    this.now = opts.now || Date.UTC(2026, 11, 26, 18, 0, 0);
    this.serverOffset = 0; // server time minus local time
    this.net = 'up'; // up | down
    this.apiStatus = 200;
    this.latency = 50;
    this.managed = opts.managed === undefined ? { ApiKey: 'sk-test' } : opts.managed;
    this.installType = opts.installType || 'admin';
    this.local = {};
    this.failWrites = false;
    this.alarms = new Map();
    this.dynamicRules = [];
    this.sessionRules = [];
    this.badge = '';
    this.calls = []; // classifier requests
    this.timeChecks = 0;
    this.classifier = () => ({ allowed: true, reason: 'ok' });
    this.timers = [];
    this.seq = 0;
    this.worker = null;
    this.tabMessages = 0;
    this.errors = [];
  }

  // ---- clock

  setTimer(fn, ms, owner) {
    const t = { id: ++this.seq, at: this.now + Math.max(0, ms || 0), fn, owner };
    this.timers.push(t);
    return t.id;
  }

  async advance(ms) {
    const target = this.now + ms;
    for (;;) {
      await flush();
      const timer = this.timers.reduce((a, b) => (!a || b.at < a.at || (b.at === a.at && b.id < a.id) ? b : a), null);
      const alarm = [...this.alarms.values()].reduce((a, b) => (!a || b.at < a.at ? b : a), null);
      const next = Math.min(timer ? timer.at : Infinity, alarm ? alarm.at : Infinity);
      if (next > target) break;
      this.now = Math.max(this.now, next);
      if (timer && timer.at === next) {
        this.timers = this.timers.filter((t) => t !== timer);
        timer.fn();
      } else {
        this.alarms.delete(alarm.name);
        await this.wake();
        this.worker.ev.alarm.emit({ name: alarm.name });
      }
    }
    this.now = target;
    await flush();
  }

  /** Run until a promise settles, moving the clock as needed. */
  async settle(p, maxMs = 300000) {
    let done = false;
    p.then(() => { done = true; }, () => { done = true; });
    const end = this.now + maxMs;
    await flush();
    while (!done && this.now < end) await this.advance(10);
    if (!done) throw new Error('did not settle');
    return p;
  }

  // ---- storage

  storageSize() {
    return Object.entries(this.local).reduce((n, [k, v]) => n + k.length + JSON.stringify(v).length, 0);
  }

  storageArea(worker) {
    const world = this;
    const pick = (src, keys) => {
      if (keys === null || keys === undefined) return clone(src);
      const list = typeof keys === 'string' ? [keys] : Array.isArray(keys) ? keys : Object.keys(keys);
      return Object.fromEntries(list.filter((k) => k in src).map((k) => [k, clone(src[k])]));
    };
    return {
      async get(keys) { await null; return pick(world.local, keys); },
      async set(items) {
        await null;
        const next = { ...world.local, ...clone(JSON.parse(JSON.stringify(items))) };
        const size = Object.entries(next).reduce((n, [k, v]) => n + k.length + JSON.stringify(v).length, 0);
        if (world.failWrites) throw new Error('IO error');
        if (size > QUOTA_BYTES) throw new Error('Resource::kQuotaBytes quota exceeded');
        const changes = {};
        for (const k of Object.keys(items)) changes[k] = { oldValue: clone(world.local[k]), newValue: clone(next[k]) };
        world.local = next;
        if (world.worker === worker) worker.ev.storage.emit(changes, 'local');
      },
      async remove(keys) {
        await null;
        const changes = {};
        for (const k of [].concat(keys)) { changes[k] = { oldValue: world.local[k] }; delete world.local[k]; }
        if (world.worker === worker) worker.ev.storage.emit(changes, 'local');
      },
      async setAccessLevel() {},
    };
  }

  /** Someone other than the worker changes storage. */
  async tamper(fn) {
    const before = clone(this.local);
    fn(this.local);
    const changes = {};
    for (const k of new Set([...Object.keys(before), ...Object.keys(this.local)])) {
      if (JSON.stringify(before[k]) !== JSON.stringify(this.local[k])) changes[k] = { oldValue: before[k], newValue: clone(this.local[k]) };
    }
    if (this.worker) this.worker.ev.storage.emit(changes, 'local');
    await flush();
  }

  // ---- network

  async fetch(url, init = {}) {
    const u = String(url);
    if (init.signal && init.signal.aborted) throw Object.assign(new Error('aborted'), { name: 'AbortError' });
    const body = init.body ? JSON.parse(init.body) : null;
    if (u.endsWith('/v1/messages')) this.calls.push({ body, headers: init.headers, at: this.now });
    else this.timeChecks++;
    const latency = this.latency;
    await new Promise((resolve, reject) => {
      const id = this.setTimer(resolve, latency);
      if (init.signal) {
        init.signal.addEventListener('abort', () => {
          this.timers = this.timers.filter((t) => t.id !== id);
          reject(Object.assign(new Error('aborted'), { name: 'AbortError' }));
        });
      }
    });
    if (this.net !== 'up') throw new TypeError('Failed to fetch');
    const headers = new Map([['date', new Date(this.now + this.serverOffset).toUTCString()]]);
    const reply = (status, json) => ({ status, ok: status === 200, headers: { get: (k) => headers.get(k.toLowerCase()) || null }, json: async () => json });
    if (!u.endsWith('/v1/messages')) return reply(401, {});
    if (this.apiStatus !== 200) return reply(this.apiStatus, { error: { message: 'mock failure' } });
    const restriction = (body.system.match(/<restriction>\n([\s\S]*?)\n<\/restriction>/) || [])[1];
    const verdict = this.classifier({ restriction, data: JSON.parse(body.messages[0].content), body });
    return reply(200, { stop_reason: 'end_turn', content: [{ type: 'text', text: JSON.stringify(verdict) }] });
  }

  // ---- worker

  async wake() {
    if (!this.worker) await this.start();
  }

  async start() {
    const world = this;
    const worker = { ev: { alarm: new Emitter(), storage: new Emitter(), message: new Emitter(), connect: new Emitter(), startup: new Emitter(), installed: new Emitter(), before: new Emitter(), sent: new Emitter() } };
    this.worker = worker;
    const updateRules = (key) => async ({ removeRuleIds = [], addRules = [] }) => {
      await null;
      const kept = world[key].filter((r) => !removeRuleIds.includes(r.id));
      for (const r of addRules) if (kept.some((k) => k.id === r.id)) throw new Error(`Rule with id ${r.id} does not have a unique ID.`);
      world[key] = [...kept, ...clone(addRules)];
    };
    const chrome = {
      runtime: {
        id: EXT_ID,
        getURL: (p) => `${ORIGIN}/${p}`,
        getManifest: () => JSON.parse(fs.readFileSync(path.join(EXT, 'manifest.json'), 'utf8')),
        onMessage: worker.ev.message, onConnect: worker.ev.connect, onStartup: worker.ev.startup, onInstalled: worker.ev.installed,
      },
      management: { getSelf: async () => ({ installType: world.installType }) },
      storage: { local: this.storageArea(worker), managed: { get: async () => clone(world.managed) }, onChanged: worker.ev.storage },
      alarms: {
        onAlarm: worker.ev.alarm,
        // Chrome never fires an alarm sooner than 30 s after it is set.
        create: (name, info) => { world.alarms.set(name, { name, at: Math.max(info.when || world.now + info.delayInMinutes * 60000, world.now + (world.exactAlarms ? 0 : 30000)) }); },
        clear: async (name) => world.alarms.delete(name),
      },
      action: { setBadgeText: async ({ text }) => { world.badge = text; }, setBadgeBackgroundColor: async () => {} },
      tabs: { TAB_ID_NONE: -1, query: async () => [], sendMessage: async () => { world.tabMessages++; } },
      declarativeNetRequest: {
        updateSessionRules: updateRules('sessionRules'), updateDynamicRules: updateRules('dynamicRules'),
        getSessionRules: async () => clone(world.sessionRules), getDynamicRules: async () => clone(world.dynamicRules),
      },
      webRequest: { onBeforeRequest: worker.ev.before, onSendHeaders: worker.ev.sent, onErrorOccurred: new Emitter() },
    };
    const RealDate = Date;
    class FakeDate extends RealDate {
      constructor(...a) { if (a.length) super(...a); else super(world.now); }
      static now() { return world.now; }
    }
    const sandbox = {
      chrome, console, URL, TextDecoder, TextEncoder, AbortController, crypto: globalThis.crypto, Date: FakeDate,
      setTimeout: (fn, ms) => world.setTimer(fn, ms, worker),
      clearTimeout: (id) => { world.timers = world.timers.filter((t) => t.id !== id); },
      fetch: (u, i) => world.fetch(u, i),
    };
    sandbox.setInterval = (fn, ms) => { const tick = () => { fn(); sandbox.setTimeout(tick, ms); }; return sandbox.setTimeout(tick, ms); };
    sandbox.clearInterval = sandbox.clearTimeout;
    sandbox.self = sandbox;
    sandbox.globalThis = sandbox;
    const ctx = vm.createContext(sandbox);
    const run = (file) => vm.runInContext(fs.readFileSync(path.join(EXT, file.replace(/^\//, '')), 'utf8'), ctx, { filename: file });
    sandbox.importScripts = (...files) => files.forEach(run);
    run('src/background/sw.js');
    worker.ctx = ctx;
    await flush();
    return worker;
  }

  /** The browser kills the worker: its memory and timers go, the world stays. */
  stop() {
    this.timers = this.timers.filter((t) => t.owner !== this.worker);
    this.worker = null;
  }

  /** The browser closes and opens again. Session rules don't survive that. */
  async restartBrowser(awayMs = 0) {
    this.stop();
    this.sessionRules = [];
    const alarms = this.alarms;
    this.alarms = new Map();
    await this.advance(awayMs);
    this.alarms = alarms;
    await this.start();
    this.worker.ev.startup.emit();
    await flush();
  }

  // ---- senders

  /** A message from the popup or the log page. */
  async page(msg, sender) {
    await this.wake();
    const p = new Promise((resolve, reject) => {
      const kept = this.worker.ev.message.emit(msg, sender || { id: EXT_ID, url: `${ORIGIN}/src/ui/popup.html` }, (r) => resolve(r === undefined ? r : JSON.parse(JSON.stringify(r))));
      if (!kept.includes(true)) reject(new Error('no handler'));
    });
    return this.settle(p);
  }

  commit(label, text, durationMs, delayMs = 0) {
    return this.page({ t: 'addRestriction', input: { label, text, durationMs, delayMs } });
  }

  state() { return this.page({ t: 'refresh' }); }

  async log() { return (await this.page({ t: 'getLog' })).log; }

  /** A claude.ai frame's connection. */
  async connect(tabId = 1, url = 'https://claude.ai/chat/x') {
    await this.wake();
    const world = this;
    const onMessage = new Emitter();
    const onDisconnect = new Emitter();
    const client = { received: [], states: [], waiting: new Map(), nextId: 1 };
    const port = {
      name: 'cg-bridge', sender: { id: EXT_ID, url, origin: new URL(url).origin, tab: { id: tabId }, frameId: 0 }, onMessage, onDisconnect,
      postMessage(m) {
        m = JSON.parse(JSON.stringify(m));
        client.received.push(m);
        if (m.t === 'state') client.states.push(m.state);
        if (m.t === 'reply' && client.waiting.has(m.id)) client.waiting.get(m.id)(m);
      },
      disconnect() { client.closed = true; },
    };
    this.worker.ev.connect.emit(port);
    client.port = port;
    client.post = (m) => onMessage.emit(m, port);
    client.start = (m) => {
      const id = client.nextId++;
      const p = new Promise((r) => client.waiting.set(id, r));
      onMessage.emit({ ...m, id }, port);
      return p;
    };
    client.ask = (m) => world.settle(client.start(m));
    client.post({ t: 'hello' });
    await flush();
    return client;
  }
}

/** The request the page is about to send for `text`. */
function completion(text, conv = '9a8b7c6d-1111-2222-3333-444455556666', extra = {}) {
  const url = `${ORG}/chat_conversations/${conv}/completion`;
  const body = JSON.stringify({ prompt: text, parent_message_uuid: null, attachments: [], files: [], ...extra });
  return { t: 'decide', method: 'POST', url, body, text, conversationId: conv, context: [] };
}

module.exports = { World, completion, flush, clone, ORG, EXT, EXT_ID, ORIGIN, QUOTA_BYTES };
