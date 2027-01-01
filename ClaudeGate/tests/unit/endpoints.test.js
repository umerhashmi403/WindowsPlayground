'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const EP = require('../../extension/src/shared/endpoints.js');

const ORG = 'https://claude.ai/api/organizations/0f1e2d3c-aaaa-bbbb-cccc-111122223333';
const CONV = `${ORG}/chat_conversations/9a8b7c6d-1111-2222-3333-444455556666`;

test('model calls are recognized with their conversation id', () => {
  const c = EP.classifyRequest('POST', `${CONV}/completion`);
  assert.equal(c.kind, 'model');
  assert.equal(c.name, 'completion');
  assert.equal(c.conversationId, '9a8b7c6d-1111-2222-3333-444455556666');
  assert.equal(EP.classifyRequest('post', `${CONV}/retry_completion`).name, 'retry');
  assert.equal(EP.classifyRequest('POST', `${CONV}/completion?x=1`).kind, 'model');
});

test('reads are never gated', () => {
  assert.equal(EP.classifyRequest('GET', `${CONV}?tree=True`).kind, 'passthrough');
  assert.equal(EP.classifyRequest('DELETE', CONV).kind, 'passthrough');
  assert.equal(EP.classifyRequest('GET', 'https://example.com/').kind, 'passthrough');
  assert.equal(EP.classifyRequest('POST', 'https://example.com/api').kind, 'passthrough');
});

test('unknown writes to any claude.ai host are unknown (blocked while restricted)', () => {
  assert.equal(EP.classifyRequest('POST', `${CONV}/some_new_feature`).kind, 'unknown');
  assert.equal(EP.classifyRequest('POST', 'https://claude.ai/v1/sessions').kind, 'unknown');
  assert.equal(EP.classifyRequest('PUT', `${ORG}/projects/p1`).kind, 'unknown');
  assert.equal(EP.classifyRequest('POST', 'https://a.claude.ai/anything').kind, 'unknown');
  // A relative URL resolves against the page.
  assert.equal(EP.classifyRequest('POST', '/api/whatever', 'https://claude.ai/chat/x').kind, 'unknown');
});

test('harmless writes are exact method + path matches', () => {
  assert.equal(EP.classifyRequest('POST', `${ORG}/chat_conversations`).kind, 'harmless');
  assert.equal(EP.classifyRequest('PUT', CONV).kind, 'harmless');
  assert.equal(EP.classifyRequest('POST', CONV).kind, 'unknown');
  assert.equal(EP.classifyRequest('POST', `${CONV}/chat_messages/m1/chat_feedback`).kind, 'harmless');
  assert.equal(EP.classifyRequest('POST', `${ORG}/chat_conversations/extra/x`).kind, 'unknown');
});

test('uploads and voice are blocked, title generation is derived', () => {
  assert.equal(EP.classifyRequest('POST', `${ORG}/upload`).kind, 'blocked');
  assert.equal(EP.classifyRequest('POST', `${ORG}/convert_document`).kind, 'blocked');
  assert.equal(EP.classifyRequest('POST', `${ORG}/projects/p/docs`).kind, 'blocked');
  assert.equal(EP.classifyRequest('POST', `${ORG}/voice/session`).kind, 'blocked');
  assert.equal(EP.classifyRequest('POST', `${CONV}/title`).kind, 'derived');
});

test('the Anthropic API host is external when written from the page', () => {
  assert.equal(EP.classifyRequest('POST', 'https://api.anthropic.com/v1/messages').kind, 'external');
  assert.equal(EP.classifyRequest('GET', 'https://api.anthropic.com/v1/models').kind, 'passthrough');
});

test('model payloads: prompt, text attachments, files', () => {
  const p = EP.extractModelPayload('completion', {
    prompt: 'Explain eigenvalues', parent_message_uuid: 'p1',
    attachments: [{ file_name: 'notes.txt', extracted_content: 'matrix notes' }],
    files: [], turn_message_uuids: { human_message_uuid: 'h1', assistant_message_uuid: 'a1' },
  });
  assert.equal(p.text, 'Explain eigenvalues\n\n[Attached text: notes.txt]\nmatrix notes');
  assert.equal(p.parent, 'p1');
  assert.equal(p.hasFiles, false);
  assert.equal(p.humanUuid, 'h1');
  assert.equal(p.assistantUuid, 'a1');
  assert.equal(EP.extractModelPayload('completion', { prompt: 'x', files: ['f1'] }).hasFiles, true);
  assert.equal(EP.extractModelPayload('completion', { prompt: 'x', attachments: [{ file_name: 'a.png' }] }).hasFiles, true);
  assert.equal(EP.extractModelPayload('completion', { prompt: 'x', sync_sources: [{}] }).hasFiles, true);
  const bad = EP.extractModelPayload('completion', { messages: [] });
  assert.equal(bad.text, null);
  assert.ok(bad.error);
  const retry = EP.extractModelPayload('retry', { parent_message_uuid: 'u9' });
  assert.equal(retry.needsLastUser, true);
  assert.equal(retry.text, null);
});

test('conversation trees parse and redact', () => {
  assert.equal(EP.conversationGetId('GET', `${CONV}?tree=True&rendering_mode=messages`), '9a8b7c6d-1111-2222-3333-444455556666');
  assert.equal(EP.conversationGetId('POST', CONV), null);
  const json = {
    current_leaf_message_uuid: 'a2',
    chat_messages: [
      { uuid: 'h1', parent_message_uuid: '00000000-0000-4000-8000-000000000000', sender: 'human', text: 'q1' },
      { uuid: 'a1', parent_message_uuid: 'h1', sender: 'assistant', content: [{ type: 'text', text: 'r1' }] },
      { uuid: 'a2', parent_message_uuid: 'a1', sender: 'assistant', text: 'r2', content: [{ type: 'text', text: 'r2' }] },
    ],
  };
  const parsed = EP.parseConversation(json);
  assert.equal(parsed.leaf, 'a2');
  assert.deepEqual(parsed.messages[1], { uuid: 'a1', parent: 'h1', role: 'assistant', text: 'r1', hasFiles: false });
  assert.ok(EP.redactConversation(json, { a2: 'Reply hidden by X: y' }));
  assert.equal(json.chat_messages[2].text, 'Reply hidden by X: y');
  assert.deepEqual(json.chat_messages[2].content, [{ type: 'text', text: 'Reply hidden by X: y' }]);
  assert.equal(EP.redactConversation(json, { zzz: 'n' }), false);
});

test('stream events', () => {
  assert.deepEqual(EP.parseStreamEvent({ type: 'content_block_delta', delta: { type: 'text_delta', text: 'hi' } }), { text: 'hi', assistantUuid: null });
  assert.deepEqual(EP.parseStreamEvent({ type: 'message_start', message: { uuid: 'm1' } }), { text: null, assistantUuid: 'm1' });
  assert.deepEqual(EP.parseStreamEvent({ completion: 'old' }), { text: 'old', assistantUuid: null });
});

test('page paths give the conversation id', () => {
  assert.equal(EP.conversationIdFromPagePath('/chat/9a8b7c6d-1111-2222-3333-444455556666'), '9a8b7c6d-1111-2222-3333-444455556666');
  assert.equal(EP.conversationIdFromPagePath('/new'), null);
});

// ------------------------------------------------------- added 2026-12-26 ---

test('signing in, stopping a reply and switching branch are harmless; look-alikes are not', () => {
  assert.equal(EP.classifyRequest('POST', 'https://claude.ai/api/auth/verify_google').kind, 'harmless');
  assert.equal(EP.classifyRequest('POST', `${CONV}/stop_response`).kind, 'harmless');
  assert.equal(EP.classifyRequest('PUT', `${CONV}/current_leaf_message_uuid`).kind, 'harmless');
  assert.equal(EP.classifyRequest('POST', 'https://claude.ai/api/auth/x/y').kind, 'unknown');
  assert.equal(EP.classifyRequest('POST', 'https://claude.ai/api/authx/y').kind, 'unknown');
  assert.equal(EP.classifyRequest('POST', `${CONV}/stop_response/completion`).kind, 'unknown');
});

test('everything written that goes to the model is judged: styles, pasted text, unknown fields', () => {
  const long = 'Please write a long pancake recipe with every single step.';
  const text = (extra) => EP.extractModelPayload('completion', { prompt: 'Hi', ...extra }).text;
  assert.equal(text({ personalized_styles: [{ type: 'default', prompt: long }] }), 'Hi');
  assert.ok(text({ personalized_styles: [{ type: 'custom', name: 'x', prompt: long }] }).includes(long));
  assert.ok(text({ surprise: { deep: [{ er: long }] } }).includes(long));
  assert.equal(text({ timezone: 'America/Chicago', tools: [{ description: long }], some_id: '9a8b7c6d-1111-2222-3333-444455556666' }), 'Hi');
  assert.equal(EP.extractModelPayload('completion', { prompt: 'Hi', surprise: long }).prompt, 'Hi');
  assert.deepEqual(EP.extractModelPayload('retry', { surprise: long }).side, [`[Also sent: surprise]\n${long}`]);
});

test('a loaded message carries its pasted text, its artifacts, and whether it had files', () => {
  const { messages } = EP.parseConversation({ chat_messages: [
    { uuid: 'a', sender: 'human', text: 'Do this', attachments: [{ file_name: 'p.txt', extracted_content: 'pasted' }] },
    { uuid: 'b', sender: 'human', text: 'Look', files_v2: [{}] },
    { uuid: 'c', sender: 'human', text: 'Look', attachments: [{ file_name: 'x.pdf' }] },
    { uuid: 'd', sender: 'assistant', text: '', content: [{ type: 'text', text: 'Here' }, { type: 'tool_use', input: { content: 'An artifact with more than forty characters of text.' } }] },
  ] });
  assert.ok(messages[0].text.includes('Do this') && messages[0].text.includes('pasted') && !messages[0].hasFiles);
  assert.ok(messages[1].hasFiles && messages[2].hasFiles);
  assert.ok(messages[3].text.startsWith('Here') && messages[3].text.includes('An artifact'));
});

test('title requests give back the messages they were made from', () => {
  assert.deepEqual(EP.titleTexts('Message 1:\n\nWhat is a matrix?\n\n'), ['What is a matrix?']);
  assert.deepEqual(EP.titleTexts('Message 1:\n\nA\n\nMessage 2:\n\nB\n'), ['A', 'B']);
  assert.deepEqual(EP.titleTexts('plain'), ['plain']);
  assert.deepEqual(EP.titleTexts(undefined), []);
});

test('a conversation address the gate builds is one it recognizes', () => {
  assert.equal(EP.orgFromUrl(`${CONV}/completion`), '0f1e2d3c-aaaa-bbbb-cccc-111122223333');
  assert.equal(EP.orgFromUrl('https://example.com/api/organizations/x/y'), null);
  assert.equal(EP.conversationGetId('GET', EP.conversationUrl('org', 'conv')), 'conv');
});

// The browser's rules, evaluated the way the browser does: the highest
// priority wins. (run_regressions.py asks the browser itself.)
function network(method, url, { type = 'xmlhttprequest', initiator = 'claude.ai', tab = 1, passes = [] } = {}) {
  const under = (host, d) => host === d || host.endsWith('.' + d);
  const { hostname } = new URL(url);
  const hits = [...EP.blockRules(), ...EP.harmlessRules(), ...passes].filter(({ condition: c }) => {
    if (c.requestDomains && !c.requestDomains.some((d) => under(hostname, d))) return false;
    if (c.initiatorDomains && !c.initiatorDomains.some((d) => under(initiator, d))) return false;
    if (c.requestMethods && !c.requestMethods.includes(method.toLowerCase())) return false;
    if (c.resourceTypes ? !c.resourceTypes.includes(type) : (c.excludedResourceTypes || ['main_frame']).includes(type)) return false;
    if (c.tabIds && !c.tabIds.includes(tab)) return false;
    if (c.regexFilter && !new RegExp(c.regexFilter, c.isUrlFilterCaseSensitive ? '' : 'i').test(url)) return false;
    return !c.urlFilter || url === c.urlFilter.slice(1, -1);
  });
  if (!hits.length) return 'allow';
  const top = Math.max(...hits.map((r) => r.priority));
  return hits.some((r) => r.priority === top && r.action.type === 'allow') ? 'allow' : 'block';
}

test('the page map and the browser rules agree on every write', () => {
  const parts = ['api', 'organizations', 'auth', 'org-1', 'chat_conversations', '9a8b7c6d', 'completion', 'retry_completion', 'title', 'stop_response',
    'chat_messages', 'chat_feedback', 'event_logging', 'batch', 'upload', 'files', 'current_leaf_message_uuid', 'x', 'projects', 'docs', 'v1', 'sessions',
    'file', 'upload_file', 'upload-file', 'convert_document', 'wiggle', 'sync', 'sync_sources', 'voice', 'voice_session', 'audio', 'transcribe', 'dictation', 'speech'];
  let seed = 7;
  const rand = (n) => { seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0; return Math.floor((seed / 2 ** 32) * n); };
  const urls = [`${ORG}/chat_conversations`, CONV, `${CONV}/`, `${CONV}?a=b`, `${CONV}/completion?x=/stop_response`, `${CONV}/stop_response?y=1`,
    `${CONV}/chat_messages/m1/chat_feedback`, `${CONV}/title`, 'https://a.claude.ai/api/auth/x', 'https://claude.ai/api/event_logging/batch'];
  // Real addresses with a part added, dropped or swapped, and wholly random ones.
  const real = urls.map((u) => new URL(u).pathname.split('/').slice(1));
  for (let i = 0; i < 20000; i++) {
    const path = [...real[rand(real.length)]];
    const at = rand(path.length + 1);
    if (rand(3)) path.splice(at, rand(2), ...(rand(2) ? [parts[rand(parts.length)]] : []));
    urls.push('https://claude.ai/' + path.join('/') + ['', '/', '?q=1', '?x=/stop_response'][rand(4)]);
  }
  for (let i = 0; i < 10000; i++) urls.push('https://claude.ai/' + Array.from({ length: 1 + rand(7) }, () => parts[rand(parts.length)]).join('/') + ['', '/', '?q=1', '?x=/stop_response'][rand(4)]);
  let harmless = 0;
  for (const url of urls) {
    for (const method of ['POST', 'PUT', 'PATCH']) {
      const kind = EP.classifyRequest(method, url).kind;
      if (kind === 'harmless') harmless++;
      assert.notEqual(kind, 'passthrough', `${method} ${url}`);
      assert.equal(network(method, url), kind === 'harmless' ? 'allow' : 'block', `${method} ${url} is ${kind}`);
    }
    assert.equal(EP.classifyRequest('GET', url).kind, 'passthrough');
  }
  assert.ok(harmless > 3000 && harmless < urls.length, `${harmless} harmless of ${urls.length * 3}`);
});

test('other ways out are blocked at the network, and nothing else is', () => {
  assert.equal(network('POST', `${CONV}/completion`, { type: 'main_frame' }), 'block');
  assert.equal(network('POST', `${CONV}/completion`, { tab: -1 }), 'block');
  assert.equal(network('GET', 'wss://claude.ai/ws', { type: 'websocket' }), 'block');
  assert.equal(network('GET', 'https://api.anthropic.com/v1/messages'), 'block');
  assert.equal(network('POST', 'https://x.claudeusercontent.com/run', { initiator: 'x.claudeusercontent.com' }), 'block');
  assert.equal(network('GET', `${CONV}?tree=True`), 'allow');
  assert.equal(network('GET', 'https://claude.ai/chat/9a8b7c6d', { type: 'main_frame' }), 'allow');
  assert.equal(network('GET', 'https://claude.ai/_next/static/upload/voice.js', { type: 'script' }), 'allow');
  assert.equal(network('POST', 'https://example.com/api/completion', { initiator: 'example.com' }), 'allow');
  assert.equal(network('POST', 'https://api.anthropic.com/v1/messages', { initiator: 'extension' }), 'allow'); // the classifier's own calls
});

test('a pass opens one address, for one method, in one tab, and never an upload', () => {
  const url = `${CONV}/completion`;
  const passes = [EP.passRule(1, 'POST', url, 5)];
  assert.equal(network('POST', url, { passes, tab: 5 }), 'allow');
  assert.equal(network('POST', url, { passes, tab: 6 }), 'block');
  assert.equal(network('PUT', url, { passes, tab: 5 }), 'block');
  assert.equal(network('POST', url + '?x', { passes, tab: 5 }), 'block');
  assert.equal(network('POST', `${ORG}/chat_conversations/other/completion`, { passes, tab: 5 }), 'block');
  const upload = `${ORG}/upload`;
  assert.equal(network('POST', upload, { passes: [EP.passRule(2, 'POST', upload, 5)], tab: 5 }), 'block');
  assert.equal(network('POST', url, { passes, tab: -1 }), 'block');
  assert.equal(network('POST', url, { passes: [EP.passRule(1, 'POST', url, 5, true)], tab: -1 }), 'allow'); // relayed by a service worker
  assert.equal(EP.passRule(3, 'POST', 'https://claude.ai/api/*', 5), null);
  assert.equal('tabIds' in EP.passRule(4, 'POST', url, undefined).condition, false);
});
