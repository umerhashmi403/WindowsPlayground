'use strict';
// The offline page that turns DevTools recordings into a summary to share.
// What matters most: nothing private may get into the summary.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const html = fs.readFileSync(path.join(__dirname, '../../tools/traffic-summary.html'), 'utf8');
const TS = vm.runInNewContext(html.match(/<script>([\s\S]*)<\/script>/)[1] + '\nTS', { URL, TextDecoder, atob });

const UUID = '9a8b7c6d-aaaa-4bbb-8ccc-111122223333';
const entry = (method, url, o = {}) => ({
  _resourceType: o.kind || 'fetch', _webSocketMessages: o.socket,
  request: { method, url, headers: [{ name: 'x-token', value: 'SECRETHEADER' }], ...(o.sent ? { postData: { mimeType: 'application/json', text: JSON.stringify(o.sent) } } : {}) },
  response: { status: o.status || 200, content: { mimeType: o.mime || 'application/json', text: o.got, encoding: o.encoding } },
});
const har = (...entries) => ({ log: { entries } });
const sse = (...events) => events.map((e) => `event: ${e.type}\ndata: ${JSON.stringify(e)}\n\n`).join('');

const send = (extra = {}, events = []) => entry('POST', `https://claude.ai/api/organizations/${UUID}/chat_conversations/${UUID}/completion`, {
  sent: { prompt: 'my private words', timezone: 'America/Chicago', tools: [{ type: 'web_search_v0', name: 'web_search' }], ...extra },
  mime: 'text/event-stream', got: sse({ type: 'content_block_delta', delta: { type: 'text_delta', text: 'a private answer' } }, ...events) });

test('what the browser adds stands out', () => {
  const ordinary = har(send(), entry('GET', 'https://claude.ai/app.js', { kind: 'script' }));
  const browser = har(
    send({ tools: [{ type: 'web_search_v0', name: 'web_search' }, { type: 'page_viewer_20260801', name: 'page_viewer' }], viewer_enabled: true },
      [{ type: 'content_block_start', content_block: { type: 'tool_use', id: 'toolu_01AbCdEfGh23', name: 'page_viewer.open' } }]),
    entry('GET', 'wss://s-0a1b2c3d4e5f.view.example.com/live/abc?token=SECRETQUERY', { kind: 'websocket', status: 101, socket: [
      { type: 'send', opcode: 1, data: '{"method":"take_control","params":{"text":"typed secret"}}' },
      ...Array.from({ length: 30 }, () => ({ type: 'receive', opcode: 2, data: 'A'.repeat(4096) }))] }),
    entry('GET', 'https://view.example.com/frame', { kind: 'document', mime: 'text/html', got: '<p>SECRETPAGE</p>' }));
  const out = TS.report(ordinary, browser);
  assert.match(out, /GET s-0a1b2c3d4e5f|GET \{id\}\.view\.example\.com\/live\/abc \[websocket\] x1 {2}NEW/);
  assert.match(out, /socket send take_control: method = "take_control"/);
  assert.match(out, /socket receive: binary, many messages, about 3 KB each/);
  assert.match(out, /GET view\.example\.com\/frame \[document\] x1 {2}NEW/);
  const changed = out.split('== In both, with something new ==')[1].split('\n==')[0];
  assert.match(changed, /sent tools\[\]\.name = "page_viewer"/);
  assert.match(changed, /sent viewer_enabled = true/);
  assert.match(changed, /got stream content_block_start: content_block\.name = "page_viewer\.open"/);
  assert.doesNotMatch(changed, /web_search/);
  assert.match(out, /claude\.ai script/);
  for (const s of ['private', 'SECRET', 'typed', UUID, 'toolu_', 'Chicago', '0a1b2c3d4e5f']) assert.ok(!out.includes(s), s);
});

test('it copes with recordings that lack parts', () => {
  assert.throws(() => TS.report(null, { nope: 1 }), /not a \.har recording/);
  const out = TS.report(null, har(
    { request: { method: 'GET', url: 'not a url' } }, entry('GET', 'data:text/plain,SECRET'), { request: { method: 'GET', url: 'https://claude.ai/x' } },
    entry('POST', 'https://claude.ai/y', { mime: 'text/event-stream' }), entry('GET', 'https://claude.ai/z', { got: Buffer.from('{"kind":"ünit","type":"ok"}').toString('base64'), encoding: 'base64' })));
  assert.match(out, /got: stream not in the recording/);
  assert.match(out, /got type = "ok"/);
  assert.match(out, /got kind = text/);
  assert.ok(!out.includes('SECRET'));
  assert.match(TS.report(null, har(entry('GET', 'https://claude.ai/me', { got: '{"name":"Zebra"}' }))), /got name = text/);
});

test('no value gets through, wherever it is', () => {
  // Every string in these recordings is a marked secret, in the shapes private things come in.
  const secrets = ['Zebra party on Friday', 'zebra@example.com', 'sk-ant-zebra-AbC123xyz789', 'zebra|pipe', '5551234567', 'eyJhbGciOiJIUzI1NiJ9.zebra', 'Zébra', '4111 1111 1111 1111'];
  const keys = ['text', 'title', 'prompt', 'name', 'type', 'type2', 'email', 'token', 'p', 'url', 'content', 'status'];
  for (const s of secrets) {
    const body = Object.fromEntries(keys.map((k) => [k, k === 'url' ? `https://x.example/${encodeURIComponent(s)}` : s]));
    body.nested = [{ [s]: s, list: [s, { deep: s }] }];
    const all = har(
      entry('POST', `https://claude.ai/api/${encodeURIComponent(s)}?q=${encodeURIComponent(s)}`, { sent: body, got: JSON.stringify(body) }),
      entry('POST', 'https://claude.ai/s', { mime: 'text/event-stream', got: `event: ${s}\ndata: ${JSON.stringify(body)}\n\n` }),
      entry('GET', 'https://claude.ai/rows', { mime: 'application/x-ndjson', got: `${JSON.stringify(body)}\n${JSON.stringify(body)}` }),
      entry('GET', 'https://claude.ai/plain', { mime: 'text/plain', got: s }),
      entry('GET', 'wss://claude.ai/ws', { kind: 'websocket', socket: [{ type: 'send', opcode: 1, data: s }, { type: 'receive', opcode: 1, data: JSON.stringify(body) }] }));
    for (const out of [TS.report(null, all), TS.report(all, har()), TS.report(all, all)]) assert.ok(!/zebra|zébra|555123|4111/i.test(out), `${s} in\n${out}`);
  }
});

test('blocked words are broken up and can be put back', () => {
  const words = TS.WORDS;
  const text = words.map((w) => `${w} ${w.toUpperCase()} x_${w}_y`).join(' ');
  const out = TS.breakUp(text, [...words, 'a+b']);
  for (const w of words) assert.ok(!out.toLowerCase().includes(w), w);
  assert.equal(out.replaceAll('~', ''), text);
  assert.equal(TS.breakUp('1 a+b 2', ['a+b']), '1 a~+b 2');
  for (const w of words) assert.ok(!html.toLowerCase().includes(w) || w === 'stream', `${w} is whole in the file`);
});

test('ids are told from names', () => {
  for (const id of [UUID, 'msg_01AbCdEfGh23', '68a1b2c3d4e5f6', 'x'.repeat(65), '1234567890', 'aB3dE5fG']) assert.ok(TS.idLike(id), id);
  for (const name of ['chat_conversations', 'web_search_v0', 'page_viewer_20260801', 'claude-haiku-5-5', 'gpt-6', 'backend-api', 'v1']) assert.ok(!TS.idLike(name), name);
});
