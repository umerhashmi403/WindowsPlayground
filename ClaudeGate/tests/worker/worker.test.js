/*
 * The service worker under a fake clock, network and browser (harness.js).
 *
 *   node --test tests/worker/worker.test.js
 */
'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { World, completion, ORG, EXT_ID, QUOTA_BYTES } = require('./harness.js');

const SEC = 1000;
const MIN = 60 * SEC;
const HOUR = 60 * MIN;
const DAY = 24 * HOUR;
const A = '9a8b7c6d-1111-2222-3333-444455556666';
const B = '1234abcd-1111-2222-3333-444455556666';

/** Mock rule: a restriction "no X" denies anything holding X. */
const denyWord = ({ restriction, data }) => {
  const word = restriction.replace(/^no /, '').replace(/ +\.+$/, '');
  const item = data.new_message !== undefined ? data.new_message : data.assistant_reply;
  return { allowed: !item.includes(word), reason: `about ${word}` };
};

async function world(opts) {
  const w = new World(opts);
  w.classifier = denyWord;
  await w.start();
  return w;
}

const live = (st) => [...st.active, ...st.pending];

// ------------------------------------------------------------- lifecycle ---

test('nothing committed: no classifier calls, no time checks, no rules, for a month', async () => {
  const w = await world();
  const c = await w.connect();
  for (let i = 0; i < 30; i++) await w.advance(DAY);
  assert.equal((await c.ask(completion('cats'))).allowed, true);
  assert.equal(w.calls.length, 0);
  assert.equal(w.timeChecks, 0);
  assert.equal(w.dynamicRules.length + w.sessionRules.length, 0);
  assert.equal(w.badge, '');
});

test('a 30-day restriction holds through worker kills and browser restarts, then ends', async () => {
  const w = await world();
  const r = await w.commit('No cats', 'no cats', 30 * DAY, 7 * DAY);
  assert.ok(r.ok, r.error);
  for (let day = 0; day < 37; day++) {
    const st = await w.state();
    const kind = w.now < r.record.startsAt ? 'pending' : 'active';
    assert.deepEqual(st[kind].map((x) => [x.id, x.startsAt, x.endsAt]), [[r.record.id, r.record.startsAt, r.record.endsAt]], `day ${day}`);
    if (day % 3 === 0) w.stop();
    if (day % 5 === 0) await w.restartBrowser(HOUR);
    await w.advance(DAY - (day % 5 === 0 ? HOUR : 0));
  }
  await w.advance(2 * MIN);
  const st = await w.state();
  assert.equal(live(st).length, 0);
  assert.equal(st.expired[0].id, r.record.id);
  assert.equal(w.badge, '');
  assert.equal(w.dynamicRules.length + w.sessionRules.length, 0);
});

test('a delayed restriction starts and ends by alarm alone, with no page open', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', HOUR, HOUR);
  w.stop();
  await w.advance(HOUR + MIN);
  assert.equal(w.badge, '1');
  assert.ok(w.dynamicRules.length + w.sessionRules.length > 0);
  w.stop();
  await w.advance(HOUR + MIN);
  assert.equal(w.badge, '');
  assert.equal(w.dynamicRules.length + w.sessionRules.length, 0);
});

// ----------------------------------------------------------------- clock ---

test('moving the local clock forward ends nothing until the server agrees', async () => {
  const w = await world();
  const r = await w.commit('No cats', 'no cats', DAY);
  w.stop();
  w.now += 2 * DAY; // the clock is set two days ahead
  w.serverOffset = -2 * DAY;
  const c = await w.connect();
  assert.equal((await c.ask(completion('cats'))).allowed, false);
  assert.equal((await w.state()).active[0].id, r.record.id);
  await w.advance(DAY - MIN);
  assert.equal((await w.state()).active.length, 1);
  await w.advance(2 * HOUR);
  assert.equal((await w.state()).active.length, 0);
});

test('an unreachable server keeps the restriction in force; it ends soon after the server is back', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', HOUR);
  w.net = 'down';
  await w.advance(9 * HOUR);
  assert.equal((await w.state()).active.length, 1);
  assert.ok(w.timeChecks < 9 * 60 * 2 + 20, `${w.timeChecks} time checks in 8 h`);
  w.net = 'up';
  await w.advance(5 * MIN);
  assert.equal((await w.state()).active.length, 0);
});

test('the network rules are gone as soon as the worker says nothing is active', async () => {
  const w = await world();
  w.serverOffset = HOUR; // the server is ahead, so only the local clock matters
  const r = await w.commit('No cats', 'no cats', 2 * MIN);
  const c = await w.connect();
  await c.ask(completion('birds', A)); // the server's time is known now
  await w.advance(r.record.endsAt - w.now + 5);
  assert.equal((await c.ask(completion('cats', A))).allowed, true);
  assert.equal(w.dynamicRules.length, 0);
});

test('the network rules survive a stopped worker and a closed browser', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', DAY);
  assert.ok(w.dynamicRules.length > 0);
  w.stop();
  assert.ok(w.dynamicRules.length > 0);
  await w.restartBrowser(HOUR);
  assert.ok(w.dynamicRules.length > 0);
});

test('a pass opens for an approved message only, closes when used, and closes unused after 10 seconds', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', DAY);
  const c = await w.connect(7);
  await c.ask(completion('cats', A));
  assert.equal(w.sessionRules.length, 0);
  const msg = completion('birds', A);
  await c.ask(msg);
  assert.equal(w.sessionRules.length, 1);
  assert.equal(JSON.stringify(w.sessionRules[0].condition.tabIds), '[7]');
  w.worker.ev.sent.emit({ method: 'POST', url: msg.url });
  await w.advance(1);
  assert.equal(w.sessionRules.length, 0, 'used');
  await c.ask(msg);
  await w.advance(11 * SEC);
  assert.equal(w.sessionRules.length, 0, 'unused');
  await c.ask({ ...msg, relayed: true });
  assert.equal(JSON.stringify(w.sessionRules[0].condition.tabIds), '[7,-1]', "relayed by claude.ai's service worker");
  w.stop();
  await w.start();
  assert.equal(w.sessionRules.length, 0, 'left by a stopped worker');
});

// --------------------------------------------------------------- storage ---

/** Fill the log with long messages, then shorter ones, until no gap is left. */
async function fillLog(w, c, bytes) {
  for (const size of [19000, 1000, 50]) {
    const long = 'x'.repeat(size);
    const n = size === 19000 ? Math.ceil(bytes / size) : 40;
    for (let i = 0; i < n; i++) {
      c.start(completion(`${i} ${long}`));
      if (i % 40 === 0) await w.advance(2 * SEC);
    }
    await w.advance(30 * SEC);
  }
}

test('a log full of long messages never stops a commitment from being saved', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', 10 * DAY);
  const c = await w.connect();
  await fillLog(w, c, 1.3 * QUOTA_BYTES);
  assert.ok(w.storageSize() < 6.5 * 1024 * 1024, `${w.storageSize()} bytes stored; the log's own limit is 6 MB`);
  const r = await w.commit('No dogs', 'no dogs' + ' '.repeat(3) + '.'.repeat(3900), 10 * DAY);
  assert.ok(r.ok, r.error);
  await w.advance(MIN);
  w.stop();
  const st = await w.state();
  assert.deepEqual(st.active.map((x) => x.label).sort(), ['No cats', 'No dogs']);
  // The log still works, and kept its newest entries.
  await (await w.connect()).ask(completion('last one'));
  await w.advance(SEC);
  const log = await w.log();
  assert.ok(log.some((e) => e.text === 'last one'));
});

test('if something else fills the storage, the log makes room for a commitment', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', 10 * DAY);
  await fillLog(w, await w.connect(), 3 * 1024 * 1024);
  w.local.other = 'x'.repeat(QUOTA_BYTES - w.storageSize() - 500);
  const r = await w.commit('No dogs', 'no dogs' + ' '.repeat(3) + '.'.repeat(3900), 10 * DAY);
  assert.ok(r.ok, r.error);
  assert.equal(live(await w.state()).length, 2);
  assert.ok((await w.log()).length > 10, 'only the oldest part of the log went');
});

test('a commit that cannot be saved says so, and the next one still works', async () => {
  const w = await world();
  w.failWrites = true;
  const bad = await w.commit('No cats', 'no cats', DAY);
  assert.equal(bad.ok, false);
  assert.equal(live(await w.state()).length, 0, 'a failed commit must not look committed');
  w.failWrites = false;
  const good = await w.commit('No dogs', 'no dogs', DAY);
  assert.ok(good.ok, good.error);
  w.stop();
  assert.deepEqual((await w.state()).active.map((x) => x.label), ['No dogs']);
});

test('entries older than the retention period are dropped, newer ones kept', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', 30 * DAY);
  await (await w.connect()).ask(completion('early message'));
  await w.advance(29 * DAY);
  await (await w.connect()).ask(completion('late message'));
  await w.advance(2 * DAY);
  const texts = (await w.log()).map((e) => e.text);
  assert.ok(texts.includes('late message'));
  assert.ok(!texts.includes('early message'));
});

test('stored commitments that are emptied, shortened or edited are restored', async () => {
  const w = await world();
  const r = await w.commit('No cats', 'no cats', 5 * DAY);
  const same = async (why) => {
    const st = await w.state();
    assert.deepEqual(live(st).map((x) => [x.id, x.text, x.startsAt, x.endsAt]), [[r.record.id, 'no cats', r.record.startsAt, r.record.endsAt]], why);
    assert.deepEqual(w.local.restrictions[0].endsAt, r.record.endsAt, why);
  };
  await w.tamper((s) => { s.restrictions = []; s.restrictionsMirror = []; });
  await same('emptied');
  await w.tamper((s) => { delete s.restrictions; });
  await same('deleted');
  await w.tamper((s) => { s.restrictions[0].endsAt = w.now + 1; });
  await same('shortened');
  await w.tamper((s) => { s.restrictions[0].text = 'anything goes'; s.restrictionsMirror[0].text = 'anything goes'; });
  await same('edited');
});

test('if one stored copy is damaged while the browser is closed, the stricter one wins', async () => {
  const w = await world();
  const r = await w.commit('No cats', 'no cats', 5 * DAY);
  w.stop();
  w.local.restrictions[0].endsAt = r.record.startsAt + MIN;
  await w.start();
  assert.equal((await w.state()).active[0].endsAt, r.record.endsAt);
  w.stop();
  w.local.restrictionsMirror = 'garbage';
  await w.start();
  assert.equal((await w.state()).active[0].endsAt, r.record.endsAt);
});

// ------------------------------------------------------------- approvals ---

test('an approval is used once', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', DAY);
  const c = await w.connect();
  assert.equal((await c.ask({ t: 'precheck', text: 'hello', conversationId: A, context: [] })).allowed, true);
  const n = w.calls.length;
  await c.ask(completion('hello', A));
  assert.equal(w.calls.length, n, 'approval used');
  await c.ask(completion('hello', A));
  assert.equal(w.calls.length, n + 1, 'second send judged again');
});

test('an approval expires after 30 seconds', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', DAY);
  const c = await w.connect();
  await c.ask({ t: 'precheck', text: 'hello', conversationId: A, context: [] });
  await w.advance(31 * SEC);
  const n = w.calls.length;
  await c.ask(completion('hello', A));
  assert.equal(w.calls.length, n + 1);
});

test('an approval given in one conversation is not used in another', async () => {
  const w = await world();
  // "why?" is fine after maths and not after football.
  w.classifier = ({ data }) => ({ allowed: !JSON.stringify(data.recent_turns).includes('football'), reason: 'context' });
  await w.commit('Maths', 'maths only', DAY);
  const c = await w.connect();
  assert.equal((await c.ask({ t: 'precheck', text: 'why?', conversationId: A, context: [{ role: 'user', text: 'eigenvalues' }] })).allowed, true);
  const v = await c.ask({ ...completion('why?', B), context: [{ role: 'user', text: 'football' }] });
  assert.equal(v.allowed, false);
});

test('a restriction that starts between the approval and the send is still asked', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', DAY);
  await w.commit('No dogs', 'no dogs', DAY, 70 * SEC);
  const c = await w.connect();
  await w.advance(60 * SEC);
  assert.equal((await c.ask({ t: 'precheck', text: 'dogs', conversationId: A, context: [] })).allowed, true);
  await w.advance(12 * SEC);
  assert.equal((await c.ask(completion('dogs', A))).allowed, false);
});

test('a restriction that starts while the classifier is thinking is still asked', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', DAY);
  const r = await w.commit('No dogs', 'no dogs', DAY, 60 * SEC);
  const c = await w.connect();
  await w.advance(r.record.startsAt - w.now - SEC);
  w.latency = 5 * SEC;
  const v = await c.ask(completion('dogs', A));
  assert.equal(v.allowed, false);
});

test('the worker reads the message from the request body, not from what the page says it is', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', DAY);
  const c = await w.connect();
  assert.equal((await c.ask({ ...completion('cats', A), text: 'algebra' })).allowed, false);
  assert.equal((await c.ask({ ...completion('hi', A, { files: ['f1'] }), hasFiles: false })).allowed, false);
});

test('every active restriction is asked, and one deny is enough', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', DAY);
  await w.commit('No dogs', 'no dogs', DAY);
  const c = await w.connect();
  for (const [text, ok] of [['birds', true], ['cats', false], ['dogs', false], ['cats and dogs', false]]) {
    const n = w.calls.length;
    assert.equal((await c.ask(completion(text, A))).allowed, ok, text);
    assert.equal(w.calls.length - n, 2, text);
  }
});

// ------------------------------------------------------------ fail closed ---

test('classifier trouble always denies, after one retry', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', DAY);
  const c = await w.connect();
  const cases = {
    'network down': () => { w.net = 'down'; },
    'HTTP 500': () => { w.apiStatus = 500; },
    'HTTP 429': () => { w.apiStatus = 429; },
    'no answer': () => { w.latency = 10 * MIN; },
    'wrong shape': () => { w.classifier = () => ({ allowed: 'yes', reason: 'x' }); },
    'extra field': () => { w.classifier = () => ({ allowed: true, reason: 'x', note: 1 }); },
  };
  for (const [name, set] of Object.entries(cases)) {
    Object.assign(w, { net: 'up', apiStatus: 200, latency: 50, classifier: denyWord });
    set();
    const n = w.calls.length;
    const v = await c.ask(completion('birds ' + name, A));
    assert.equal(v.allowed, false, name);
    assert.equal(v.unavailable, true, name);
    assert.equal(w.calls.length - n, 2, name);
  }
});

test('no key: denied, and no calls are made', async () => {
  const w = await world({ managed: {} });
  await w.commit('No cats', 'no cats', DAY);
  const v = await (await w.connect()).ask(completion('birds', A));
  assert.equal(v.allowed, false);
  assert.equal(v.unavailable, true);
  assert.equal(w.calls.length, 0);
});

// ----------------------------------------------------------- who may ask ---

test('only the extension\'s own pages can commit, read the log or set the key', async () => {
  const w = await world({ managed: {} });
  const senders = {
    'claude.ai content script': { id: EXT_ID, url: 'https://claude.ai/chat/x', origin: 'https://claude.ai' },
    'another extension': { id: 'ponmlkjihgfedcbaponmlkjihgfedcba', url: 'chrome-extension://ponmlkjihgfedcbaponmlkjihgfedcba/x.html' },
    'look-alike host': { id: EXT_ID, url: 'https://claude.ai.example.com/' },
  };
  for (const [name, sender] of Object.entries(senders)) {
    for (const msg of [{ t: 'addRestriction', input: { label: 'x', text: 'x', durationMs: MIN } }, { t: 'getLog' }, { t: 'setLocalKey', key: 'k' }]) {
      assert.equal((await w.page(msg, sender)).ok, false, `${name}: ${msg.t}`);
    }
  }
  const outsider = await w.connect(1, 'https://claude.ai.example.com/');
  assert.equal(outsider.closed, true);
  assert.equal(live(await w.state()).length, 0);
});

test('no message other than addRestriction changes a commitment', async () => {
  const w = await world();
  const r = await w.commit('No cats', 'no cats', DAY);
  const before = JSON.stringify(w.local.restrictions);
  const names = ['remove', 'removeRestriction', 'deleteRestriction', 'updateRestriction', 'editRestriction', 'expire', 'clear', 'reset', 'set', 'setRestrictions', 'setPolicy', 'import', 'getState', 'refresh', 'getLog', 'setLocalKey', '__proto__', 'constructor'];
  for (const t of names) await w.page({ t, id: r.record.id, restrictions: [], input: {}, key: 'x', endsAt: 0 });
  const c = await w.connect();
  for (const t of [...names, 'hello', 'ping', 'blockedUi']) c.post({ t, id: 1, restrictions: [], reason: 'x' });
  await w.advance(SEC);
  assert.equal(JSON.stringify(w.local.restrictions), before);
});

test('commits made at the same moment cannot pass the cap', async () => {
  const w = await world();
  const all = await w.settle(Promise.all([1, 2, 3, 4, 5].map((i) => new Promise((resolve) => {
    w.worker.ev.message.emit({ t: 'addRestriction', input: { label: `r${i}`, text: 't', durationMs: DAY } },
      { id: EXT_ID, url: `chrome-extension://${EXT_ID}/src/ui/popup.html` }, resolve);
  }))));
  assert.equal(all.filter((r) => r.ok).length, 3);
  assert.equal(live(await w.state()).length, 3);
});

// ---------------------------------------------------------- random walks ---

function rng(seed) {
  let s = seed >>> 0;
  return () => { s = (Math.imul(s, 1664525) + 1013904223) >>> 0; return s / 2 ** 32; };
}

test('random walks: commitments only ever add up, and nothing gets past an active one', async () => {
  const seeds = Number(process.env.CG_SEEDS || 25);
  for (let seed = 1; seed <= seeds; seed++) {
    const rand = rng(seed * 7919);
    const pick = (xs) => xs[Math.floor(rand() * xs.length)];
    const w = await world();
    const words = ['cats', 'dogs', 'birds'];
    const committed = []; // the reference model
    for (let step = 0; step < 60; step++) {
      const what = pick(['commit', 'commit', 'send', 'send', 'send', 'wait', 'wait', 'kill', 'restart', 'tamper', 'clock', 'net', 'junk']);
      const note = `seed ${seed} step ${step} ${what}`;
      if (what === 'commit') {
        const word = pick(words);
        const r = await w.commit(word, `no ${word}`, pick([MIN, HOUR, DAY, 30 * DAY, 31 * DAY]), pick([0, 0, MIN, HOUR, 8 * DAY]));
        if (r.ok) committed.push({ ...r.record, word });
      } else if (what === 'wait') {
        await w.advance(pick([SEC, MIN, HOUR, 6 * HOUR, 3 * DAY]));
      } else if (what === 'kill') {
        w.stop();
      } else if (what === 'restart') {
        await w.restartBrowser(pick([SEC, HOUR]));
      } else if (what === 'tamper') {
        await w.wake();
        await w.tamper(pick([(s) => { s.restrictions = []; }, (s) => { delete s.restrictionsMirror; }, (s) => { for (const r of s.restrictions || []) r.endsAt = 1; }]));
      } else if (what === 'clock') {
        const jump = pick([HOUR, 2 * DAY]);
        w.now += jump;
        w.serverOffset -= jump;
      } else if (what === 'net') {
        w.net = w.net === 'up' ? 'down' : 'up';
      } else if (what === 'junk') {
        await w.page({ t: pick(['remove', 'clear', 'expire', 'update']), id: committed.length ? pick(committed).id : 'x' });
      } else {
        const text = pick([...words, 'algebra']);
        const c = await w.connect();
        const startedAt = w.now;
        const v = await c.ask(completion(text, pick([A, B])));
        // Truly in force: by the server's clock, which nobody here can move.
        const serverNow = startedAt + w.serverOffset;
        const inForce = committed.filter((r) => startedAt >= r.startsAt && serverNow < r.endsAt);
        if (inForce.some((r) => text === r.word)) assert.equal(v.allowed, false, `${note}: ${text} got through`);
        if (w.net === 'down' && inForce.length) assert.equal(v.allowed, false, `${note}: allowed with the network down`);
        if (!committed.length) assert.equal(v.allowed, true, `${note}: blocked with nothing committed`);
      }
      const st = await w.state();
      const seen = new Map([...live(st), ...st.expired].map((r) => [r.id, r]));
      for (const r of committed) {
        const s = seen.get(r.id);
        assert.ok(s, `${note}: ${r.label} vanished`);
        assert.deepEqual([s.text, s.startsAt, s.endsAt], [r.text, r.startsAt, r.endsAt], `${note}: ${r.label} changed`);
        if (w.now + w.serverOffset < r.endsAt) assert.ok(!st.expired.some((x) => x.id === r.id), `${note}: ${r.label} ended early`);
      }
      assert.ok(live(st).length <= 3, `${note}: over the cap`);
    }
  }
});

// ------------------------------------------------------------ reply check ---

const reply = (text, extra) => ({ t: 'reply', conversationId: A, assistantUuid: 'r1', text, userText: 'q', context: [], whole: true, ...extra });

test('a reply stays on the list until all of it has been judged', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', DAY);
  const c = await w.connect();
  const { token } = await c.ask(completion('birds', A, { turn_message_uuids: { human_message_uuid: 'h1', assistant_message_uuid: 'r1' } }));
  assert.ok(token);
  const open = async () => (await c.ask({ t: 'replyStatus', conversationId: A })).awaiting.map((x) => [x.token, x.assistantUuid]);
  assert.deepEqual(await open(), [[token, 'r1']]);
  await c.ask(reply('birds and', { token, whole: false }));
  assert.deepEqual(await open(), [[token, 'r1']], 'only part was judged');
  w.apiStatus = 500;
  assert.equal((await c.ask(reply('birds and more', { token }))).unavailable, true);
  assert.deepEqual(await open(), [[token, 'r1']], 'no verdict');
  assert.equal(Object.keys((await c.ask({ t: 'replyStatus', conversationId: A })).hidden).length, 1, 'hidden meanwhile');
  w.apiStatus = 200;
  w.stop();
  const c2 = await w.connect();
  assert.equal((await c2.ask(reply('birds and more', { token }))).allowed, true);
  const st = await c2.ask({ t: 'replyStatus', conversationId: A });
  assert.deepEqual([st.awaiting, st.hidden], [[], {}]);
});

test('a failed reply stays hidden until its restriction ends', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', DAY);
  const c = await w.connect();
  assert.equal((await c.ask(reply('cats'))).allowed, false);
  await w.restartBrowser(HOUR);
  const st = await (await w.connect()).ask({ t: 'replyStatus', conversationId: A });
  assert.ok(st.hidden.r1.includes('No cats'));
  const other = await (await w.connect()).ask({ t: 'replyStatus', conversationId: B });
  assert.deepEqual(other.hidden, {});
  await w.advance(DAY);
  assert.deepEqual((await (await w.connect()).ask({ t: 'replyStatus', conversationId: A })).hidden, {});
});

test('a retry is judged by the message being retried, and refused if that had files or was not found', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', DAY);
  const c = await w.connect();
  const retry = (extra) => c.ask({ t: 'decide', method: 'POST', url: `${ORG}/chat_conversations/${A}/retry_completion`,
    body: JSON.stringify({ parent_message_uuid: 'h1' }), conversationId: A, context: [], ...extra });
  assert.equal((await retry({ text: 'birds' })).allowed, true);
  assert.equal((await retry({ text: 'cats' })).allowed, false);
  assert.match((await retry({ text: 'birds', hasFiles: true })).reason, /Files/);
  assert.match((await retry({ text: null })).reason, /find the message/);
});

test('notes about replies are deleted when the last restriction ends, with nothing else happening', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', HOUR);
  const c = await w.connect();
  await c.ask(completion('birds', A));
  await c.ask(reply('cats'));
  assert.equal(Object.keys(w.local.hiddenReplies).length, 1);
  assert.equal(Object.keys(w.local.awaitingReplies).length, 1);
  await w.advance(HOUR + 2 * MIN);
  assert.deepEqual([Object.keys(w.local.hiddenReplies), Object.keys(w.local.awaitingReplies)], [[], []]);
});

test('with the reply check off by policy, replies cost no calls', async () => {
  const w = await world({ managed: { ApiKey: 'k', ReplyCheck: false } });
  await w.commit('No cats', 'no cats', DAY);
  const c = await w.connect();
  const v = await c.ask(completion('birds', A));
  assert.equal(v.token, null);
  const n = w.calls.length;
  assert.equal((await c.ask(reply('cats'))).allowed, true);
  assert.equal(w.calls.length, n);
});

// -------------------------------------------------------------------- log ---

test('repeated background blocks make one log line in ten minutes', async () => {
  const w = await world();
  await w.commit('No cats', 'no cats', DAY);
  const c = await w.connect();
  const ping = (i) => ({ t: 'decide', method: 'POST', url: `${ORG}/pings/1234567${i}-aaaa-bbbb`, body: '{}' });
  for (let i = 0; i < 50; i++) assert.equal((await c.ask(ping(i % 10))).allowed, false);
  assert.equal((await w.log()).filter((e) => e.reason.includes('pings')).length, 1);
  await w.advance(11 * MIN);
  await c.ask(ping(1));
  assert.equal((await w.log()).filter((e) => e.reason.includes('pings')).length, 2);
});

test('the log of version 1.0.0 is carried over', async () => {
  const w = await world();
  w.stop();
  w.local.log = [{ t: w.now - DAY, kind: 'request', text: 'old one', reason: 'x' }];
  await w.start();
  await w.advance(SEC);
  assert.deepEqual((await w.log()).map((e) => e.text), ['old one']);
  assert.equal('log' in w.local, false);
});

test('message text is left out of the log when policy says so', async () => {
  const w = await world({ managed: { ApiKey: 'k', LogMessageText: false } });
  await w.commit('No cats', 'no cats', DAY);
  await (await w.connect()).ask(completion('a secret', A));
  assert.ok(!JSON.stringify(await w.log()).includes('a secret'));
  assert.ok(!JSON.stringify(w.local).includes('a secret'));
});
