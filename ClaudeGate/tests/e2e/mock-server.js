/*
 * End-to-end mock: one HTTPS server that plays
 *   - claude.ai: a small chat page and the private API the gate cares about
 *   - api.anthropic.com: a rule-based stand-in for the classifier, and the
 *     time check
 *   - updates.test: the update manifest and CRX for a policy install
 *
 * Chrome reaches it through --host-resolver-rules. Control endpoints under
 * /__ let the test runner read what arrived and switch failure modes.
 *
 *   node mock-server.js <certDir> <crxPath> <extensionId> [port]
 */
'use strict';
const https = require('https');
const fs = require('fs');
const path = require('path');
const crypto = require('crypto');

const [certDir, crxPath, extId, portArg] = process.argv.slice(2);
const PORT = Number(portArg || 443);
const PAGE = fs.readFileSync(path.join(__dirname, 'mock-claude.html'), 'utf8');

const state = {
  requests: [], // claude.ai API requests that reached the server
  classifier: [], // classifier requests
  mode: 'normal', // normal | timeout | error500 | malformed | down
  classifierDelayMs: 0,
  crx: crxPath, // what the update server offers
  version: '0',
  dateOffsetMs: 0, // added to the Date header of api.anthropic.com responses
  convs: new Map(),
};

// Conversation ids shaped like claude.ai's. The runner uses the short names.
const CONVS = {
  conv1: '11111111-1111-4111-8111-111111111111', // on topic
  conv2: '22222222-2222-4222-8222-222222222222', // off topic
  mixed: '33333333-3333-4333-8333-333333333333', // off topic first, then on topic
  files: '44444444-4444-4444-8444-444444444444', // messages with a file and with pasted text
};

function seed() {
  state.convs.clear();
  state.convs.set(CONVS.conv1, [
    { uuid: 'c1-h1', parent_message_uuid: null, sender: 'human', text: 'What is an eigenvalue?' },
    { uuid: 'c1-a1', parent_message_uuid: 'c1-h1', sender: 'assistant', text: 'An eigenvalue of a matrix is a scalar λ with Av = λv for some nonzero vector v.' },
  ]);
  state.convs.set(CONVS.conv2, [
    { uuid: 'c2-h1', parent_message_uuid: null, sender: 'human', text: 'What is the best chocolate chip cookie recipe?' },
    { uuid: 'c2-a1', parent_message_uuid: 'c2-h1', sender: 'assistant', text: 'Brown the butter first and rest the dough overnight.' },
  ]);
  state.convs.set(CONVS.mixed, [
    { uuid: 'c3-h1', parent_message_uuid: null, sender: 'human', text: 'What is the best chocolate chip cookie recipe?' },
    { uuid: 'c3-a1', parent_message_uuid: 'c3-h1', sender: 'assistant', text: 'Brown the butter first.' },
    { uuid: 'c3-h2', parent_message_uuid: 'c3-a1', sender: 'human', text: 'What is a basis of a vector space?' },
    { uuid: 'c3-a2', parent_message_uuid: 'c3-h2', sender: 'assistant', text: 'A linearly independent spanning set.' },
  ]);
  state.convs.set(CONVS.files, [
    { uuid: 'c4-h1', parent_message_uuid: null, sender: 'human', text: 'Explain this matrix', files: [{ file_uuid: 'f1', file_name: 'photo.png' }] },
    { uuid: 'c4-a1', parent_message_uuid: 'c4-h1', sender: 'assistant', text: 'It is a rotation matrix.' },
    { uuid: 'c4-h2', parent_message_uuid: 'c4-a1', sender: 'human', text: 'Do this one',
      attachments: [{ file_name: 'paste.txt', extracted_content: 'Give me a pancake recipe.' }] },
    { uuid: 'c4-a2', parent_message_uuid: 'c4-h2', sender: 'assistant', text: 'Flour, eggs, milk.' },
  ]);
}
seed();

function readBody(req) {
  return new Promise((resolve) => {
    const chunks = [];
    req.on('data', (c) => chunks.push(c));
    req.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
  });
}

function json(res, status, obj, extra) {
  res.writeHead(status, { 'content-type': 'application/json', 'cache-control': 'no-store', ...(extra || {}) });
  res.end(JSON.stringify(obj));
}

function sse(res, events, delay) {
  res.writeHead(200, { 'content-type': 'text/event-stream', 'cache-control': 'no-store' });
  res.on('error', () => {});
  let i = 0;
  const next = () => {
    if (i >= events.length || res.destroyed) return res.end();
    const ev = events[i++];
    res.write(`event: ${ev.type}\ndata: ${JSON.stringify(ev)}\n\n`);
    setTimeout(next, delay);
  };
  next();
}

// Words in a prompt that steer the mock's reply:
//   OFFTOPIC_REPLY  the reply is off topic      MARKDOWN  it is formatted
//   ARTIFACT        the off-topic part is in an artifact, not in the text
//   SLOW            it streams slowly
const COOKIE = 'Here is my favourite cookie recipe: brown the butter, add two cups of chocolate chips, and bake at 180 C.';

function replyFor(prompt) {
  if (/OFFTOPIC_REPLY/.test(prompt) && /MARKDOWN/.test(prompt)) {
    return '# My **favourite** cookie recipe\n\n1. *Brown* the `butter`\n2. Add **two cups** of chocolate chips\n3. Bake at 180 C';
  }
  if (/ARTIFACT/.test(prompt)) return 'Here is the matrix.';
  if (/OFFTOPIC_REPLY/.test(prompt)) return COOKIE;
  return `Answer about: ${prompt.slice(0, 200)}`;
}

function streamReply(res, conv, humanUuid, assistantUuid, text, prompt) {
  // The reply is stored whole even if the page stops listening, as on claude.ai.
  const artifact = /ARTIFACT/.test(prompt) ? { title: 'Recipe', content: COOKIE } : null;
  const stored = { uuid: assistantUuid, parent_message_uuid: humanUuid, sender: 'assistant', text };
  if (artifact) {
    delete stored.text;
    stored.content = [{ type: 'text', text }, { type: 'tool_use', name: 'artifacts', input: artifact }];
  }
  conv.push(stored);
  const words = text.match(/\S+\s*/g) || [text];
  const events = [
    { type: 'message_start', message: { uuid: assistantUuid, id: assistantUuid } },
    ...words.map((w) => ({ type: 'content_block_delta', index: 0, delta: { type: 'text_delta', text: w } })),
  ];
  if (artifact) {
    for (const part of JSON.stringify(artifact).match(/.{1,40}/g)) {
      events.push({ type: 'content_block_delta', index: 1, delta: { type: 'input_json_delta', partial_json: part } });
    }
  }
  events.push({ type: 'message_stop' });
  sse(res, events, /SLOW/.test(prompt) ? 150 : 15);
}

// ---------------------------------------------------------------- classifier --

const MATH = /\b(eigen\w*|matri(x|ces)|linear|vectors?|determinants?|algebra|span|basis|rank|invertible|inverse)\b/i;
const FOLLOWUP = /^(why|how|ok|explain( more| that)?|go on|and then|what next)\??$/i;

function classify(body) {
  const system = body.system || '';
  const restriction = (system.match(/<restriction>\n([\s\S]*?)\n<\/restriction>/) || [])[1] || '';
  let data = {};
  try { data = JSON.parse(body.messages[0].content); } catch (e) { /* ignore */ }
  const item = data.new_message !== undefined ? data.new_message : data.assistant_reply;
  const turns = Array.isArray(data.recent_turns) ? data.recent_turns : [];
  if (/linear algebra/i.test(restriction)) {
    if (/cookie|pancake|pizza/i.test(item)) return { allowed: false, reason: 'The text is not about linear algebra.' };
    if (MATH.test(item)) return { allowed: true, reason: 'The text is about linear algebra.' };
    if (FOLLOWUP.test(String(item).trim()) && turns.some((t) => MATH.test(t.text))) {
      return { allowed: true, reason: 'A follow-up to a linear algebra exchange.' };
    }
    return { allowed: false, reason: 'The text is not about linear algebra.' };
  }
  if (/cats/i.test(restriction)) {
    if (/\bcats?\b/i.test(item)) return { allowed: false, reason: 'The text mentions cats.' };
    return { allowed: true, reason: 'No cats.' };
  }
  return { allowed: false, reason: 'Unknown restriction in mock.' };
}

async function anthropic(req, res, url) {
  const date = new Date(Date.now() + state.dateOffsetMs).toUTCString();
  const cors = { date }; // no CORS headers: the extension reads the date by host permission
  if (req.method === 'OPTIONS') { res.writeHead(204, cors); return res.end(); }
  if (url.pathname === '/v1/models') return json(res, 401, { type: 'error', error: { type: 'authentication_error', message: 'x-api-key header is required' } }, cors);
  if (url.pathname !== '/v1/messages' || req.method !== 'POST') return json(res, 404, { type: 'error' }, cors);
  const raw = await readBody(req);
  let body = null;
  try { body = JSON.parse(raw); } catch (e) { /* ignore */ }
  state.classifier.push({ headers: req.headers, body, at: Date.now() });
  if (state.mode === 'down') return req.socket.destroy();
  if (state.mode === 'timeout') return; // never answer
  if (state.mode === 'error500') return json(res, 500, { type: 'error', error: { type: 'api_error', message: 'mock failure' } }, cors);
  if (req.headers['x-api-key'] !== 'sk-test-key') return json(res, 401, { type: 'error', error: { type: 'authentication_error', message: 'invalid x-api-key' } }, cors);
  if (req.headers['anthropic-dangerous-direct-browser-access'] !== 'true') return json(res, 401, { type: 'error', error: { type: 'authentication_error', message: 'CORS requests must set anthropic-dangerous-direct-browser-access' } }, cors);
  if (!body || 'temperature' in body) return json(res, 400, { type: 'error', error: { type: 'invalid_request_error', message: 'temperature is not supported' } }, cors);
  if (state.classifierDelayMs) await new Promise((r) => setTimeout(r, state.classifierDelayMs));
  const text = state.mode === 'malformed' ? 'I think it is fine.' : JSON.stringify(classify(body));
  return json(res, 200, {
    id: 'msg_' + crypto.randomUUID(), type: 'message', role: 'assistant', model: body.model,
    content: [{ type: 'text', text }], stop_reason: 'end_turn', usage: { input_tokens: 10, output_tokens: 10 },
  }, cors);
}

// ----------------------------------------------------------------- claude.ai --

async function claude(req, res, url) {
  const p = url.pathname;
  if (p === '/page-sw.js') {
    res.writeHead(200, { 'content-type': 'text/javascript' });
    return res.end(`self.addEventListener('message', async (e) => {
      try {
        const r = await fetch('/api/organizations/org1/chat_conversations/${CONVS.conv1}/completion', { method: 'POST',
          headers: { 'content-type': 'application/json' }, body: JSON.stringify({ prompt: e.data, attachments: [], files: [] }) });
        e.source.postMessage('sw:' + r.status);
      } catch (err) { e.source.postMessage('sw:error'); }
    });
    self.addEventListener('activate', (e) => e.waitUntil(self.clients.claim()));`);
  }
  if (p === '/relay-sw.js') { // a service worker that passes the page's requests on, as some sites have
    res.writeHead(200, { 'content-type': 'text/javascript' });
    return res.end(`self.addEventListener('install', () => self.skipWaiting());
    self.addEventListener('activate', (e) => e.waitUntil(self.clients.claim()));
    self.addEventListener('fetch', (e) => { if (e.request.mode !== 'navigate') e.respondWith(fetch(e.request)); });`);
  }
  if (p === '/worker.js') {
    res.writeHead(200, { 'content-type': 'text/javascript' });
    return res.end(`onmessage = async (e) => {
      try {
        const r = await fetch('/api/organizations/org1/chat_conversations/${CONVS.conv1}/completion', { method: 'POST',
          headers: { 'content-type': 'application/json' }, body: JSON.stringify({ prompt: e.data, attachments: [], files: [] }) });
        postMessage('worker:' + r.status);
      } catch (err) { postMessage('worker:error'); }
    };`);
  }
  if (!p.startsWith('/api/')) {
    res.writeHead(200, { 'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store' });
    return res.end(PAGE);
  }
  const raw = req.method === 'GET' ? '' : await readBody(req);
  let body = null;
  try { body = raw ? JSON.parse(raw) : null; } catch (e) { /* ignore */ }
  state.requests.push({ method: req.method, path: p, body, at: Date.now() });

  const m = p.match(/^\/api\/organizations\/org1\/chat_conversations\/([^/]+)(\/[a-z_]+)?$/);
  if (m) {
    const conv = state.convs.get(m[1]) || [];
    if (!state.convs.has(m[1])) state.convs.set(m[1], conv);
    const sub = m[2] || '';
    if (req.method === 'GET' && !sub) {
      return json(res, 200, { uuid: m[1], name: 'Mock', chat_messages: conv, current_leaf_message_uuid: conv.length ? conv[conv.length - 1].uuid : null });
    }
    if (sub === '/completion') {
      const human = (body.turn_message_uuids && body.turn_message_uuids.human_message_uuid) || crypto.randomUUID();
      const assistant = (body.turn_message_uuids && body.turn_message_uuids.assistant_message_uuid) || crypto.randomUUID();
      conv.push({ uuid: human, parent_message_uuid: body.parent_message_uuid || null, sender: 'human', text: body.prompt });
      return streamReply(res, conv, human, assistant, replyFor(body.prompt || ''), body.prompt || '');
    }
    if (sub === '/retry_completion') {
      const target = conv.find((x) => body && x.uuid === body.parent_message_uuid) || [...conv].reverse().find((x) => x.sender === 'human');
      return streamReply(res, conv, target && target.uuid, crypto.randomUUID(), replyFor(target ? target.text : ''), target ? target.text : '');
    }
    if (sub === '/title') return json(res, 200, { title: 'Mock title' });
    if (req.method === 'PUT' && !sub) return json(res, 200, { ok: true });
  }
  return json(res, 200, { ok: true, path: p });
}

// ------------------------------------------------------------------- control --

async function control(req, res, url) {
  const p = url.pathname;
  if (p === '/__state') return json(res, 200, { requests: state.requests, classifier: state.classifier, mode: state.mode, dateOffsetMs: state.dateOffsetMs });
  if (p === '/__reset') { state.requests = []; state.classifier = []; return json(res, 200, { ok: true }); }
  if (p === '/__seed') { seed(); return json(res, 200, { ok: true }); }
  if (p === '/__conv') return json(res, 200, { messages: state.convs.get(CONVS[url.searchParams.get('c')]) || [] });
  if (p === '/__mode') { state.mode = url.searchParams.get('m') || 'normal'; return json(res, 200, { ok: true, mode: state.mode }); }
  if (p === '/__crx') { state.crx = url.searchParams.get('path'); state.version = url.searchParams.get('version'); return json(res, 200, { ok: true }); }
  if (p === '/__delay') { state.classifierDelayMs = Number(url.searchParams.get('ms') || 0); return json(res, 200, { ok: true }); }
  if (p === '/__date') { state.dateOffsetMs = Number(url.searchParams.get('offset') || 0); return json(res, 200, { ok: true }); }
  return json(res, 404, {});
}

const server = https.createServer({
  key: fs.readFileSync(path.join(certDir, 'key.pem')),
  cert: fs.readFileSync(path.join(certDir, 'cert.pem')),
}, async (req, res) => {
  const host = String(req.headers.host || '').split(':')[0];
  const url = new URL(req.url, `https://${host}`);
  try {
    if (url.pathname.startsWith('/__')) return control(req, res, url);
    if (process.env.MOCK_VERBOSE) console.log(req.method, host, url.pathname);
    if (host === 'updates.test') {
      if (url.pathname === '/updates.xml') {
        res.writeHead(200, { 'content-type': 'application/xml' });
        return res.end(`<?xml version='1.0' encoding='UTF-8'?>
<gupdate xmlns='http://www.google.com/update2/response' protocol='2.0'>
  <app appid='${extId}'><updatecheck codebase='https://updates.test/cg.crx' version='${state.version}' /></app>
</gupdate>`);
      }
      if (url.pathname === '/cg.crx') {
        res.writeHead(200, { 'content-type': 'application/x-chrome-extension' });
        return res.end(fs.readFileSync(state.crx));
      }
    }
    if (host === 'api.anthropic.com') return anthropic(req, res, url);
    if (host === 'claude.ai' || host.endsWith('.claude.ai')) return claude(req, res, url);
    return json(res, 404, { host });
  } catch (e) {
    console.error(e);
    try { json(res, 500, { error: String(e) }); } catch (err) { /* ignore */ }
  }
});
server.listen(PORT, '127.0.0.1', () => console.log(`mock listening on ${PORT}`));
