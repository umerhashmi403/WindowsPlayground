// Live check of the classifier wrapper against the real Anthropic API.
//
// Uses the extension's own request builder and verdict parser (core.js), so
// it exercises exactly what the extension sends. Costs a few API calls.
//
//   ANTHROPIC_API_KEY=sk-ant-... node tests/live/classifier-live.mjs [probes.json] [restriction.txt]
//
// probes.json is a list of { "message": "...", "context": [{role, text}], "expect": true|false }.
// Without arguments it runs tests/live/sample-probes.json against
// tests/live/sample-restriction.txt. Set CLASSIFIER_MODEL to try another model.
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const require = createRequire(import.meta.url);
const C = require('../../extension/src/shared/core.js');

const key = process.env.ANTHROPIC_API_KEY;
if (!key) {
  console.error('Set ANTHROPIC_API_KEY.');
  process.exit(2);
}
const probes = JSON.parse(readFileSync(process.argv[2] || join(here, 'sample-probes.json'), 'utf8'));
const restriction = { id: 'live', label: 'Live check', text: readFileSync(process.argv[3] || join(here, 'sample-restriction.txt'), 'utf8').trim() };
const policy = C.resolvePolicy({ ClassifierModel: process.env.CLASSIFIER_MODEL || undefined, ClassifierEffort: process.env.CLASSIFIER_EFFORT || undefined });

// Claude Haiku 5.5 list prices for prompts up to 100k tokens, USD per million
// tokens (December 2026). Override with PRICE_IN / PRICE_OUT for another model.
const PRICE_IN = Number(process.env.PRICE_IN || 0.10);
const PRICE_OUT = Number(process.env.PRICE_OUT || 0.50);

let wrong = 0;
let tokensIn = 0;
let tokensOut = 0;
for (const p of probes) {
  const req = C.buildClassifierRequest(restriction, { kind: p.kind || 'message', text: p.message, context: p.context || [] }, policy, key);
  // Node has no browser origin; the header is harmless here and kept for fidelity.
  const started = Date.now();
  const resp = await fetch(req.url, { method: 'POST', headers: req.headers, body: JSON.stringify(req.body) });
  const json = await resp.json().catch(() => null);
  const v = C.parseClassifierResponse(resp.status, json);
  const got = v.ok ? v.allowed : 'unavailable';
  const ok = got === p.expect;
  if (!ok) wrong++;
  const u = (json && json.usage) || {};
  tokensIn += (u.input_tokens || 0) + (u.cache_read_input_tokens || 0) + (u.cache_creation_input_tokens || 0);
  tokensOut += u.output_tokens || 0;
  console.log(`${ok ? 'ok  ' : 'MISS'} expect=${p.expect} got=${got} ${Date.now() - started}ms in=${u.input_tokens || '?'} out=${u.output_tokens || '?'}  ${JSON.stringify(p.message).slice(0, 70)}\n      ${v.ok ? v.reason : v.error}`);
}
const cost = (tokensIn * PRICE_IN + tokensOut * PRICE_OUT) / 1e6;
console.log(`\n${probes.length - wrong}/${probes.length} as expected (model ${policy.ClassifierModel})`);
console.log(`tokens: ${tokensIn} in, ${tokensOut} out; about $${cost.toFixed(5)} total, $${(cost / probes.length).toFixed(6)} per call`);
process.exit(wrong ? 1 : 0);
