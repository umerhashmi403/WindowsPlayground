/* Classifier Gate: decision log and policy view. Read-only, no clear button. */
'use strict';

const { send, fmtTime, el } = UI;
const $ = (id) => document.getElementById(id);
const PAGE = 300;

let entries = [];
let shown = PAGE;
let state = null;
let labels = new Map();
const opened = new Set(); // messages the reader has opened, by time and kind

function kv(target, rows) {
  target.replaceChildren(...rows.flatMap(([k, v]) => [el('dt', { text: k }), el('dd', {}, v)]));
}

function renderPolicy() {
  const p = state.policy;
  const set = new Set(state.policySet || []);
  const mark = (k, v) => [k, el('span', {}, String(v), set.has(k) ? '' : el('span', { class: 'muted', text: ' (default)' }))];
  kv($('policy'), [
    ['API key', state.hasPolicyKey ? 'set by policy' : (state.hasLocalKey ? 'not in policy; local key in use' : 'not set')],
    mark('ClassifierModel', p.ClassifierModel),
    mark('ClassifierEffort', p.ClassifierEffort || 'model default'),
    mark('ClassifierMaxTokens', p.ClassifierMaxTokens),
    mark('ClassifierTimeoutSeconds', p.ClassifierTimeoutSeconds),
    mark('MaxRestrictions', p.MaxRestrictions),
    mark('MaxDelayMinutes', p.MaxDelayMinutes),
    mark('MaxDurationMinutes', p.MaxDurationMinutes),
    mark('MaxRestrictionTextLength', p.MaxRestrictionTextLength),
    mark('MaxClassifiedChars', p.MaxClassifiedChars),
    mark('ContextTurns', p.ContextTurns),
    mark('ReplyCheck', p.ReplyCheck),
    mark('LogRetentionDays', p.LogRetentionDays),
    mark('LogMessageText', p.LogMessageText),
  ]);
  kv($('enforcement'), [
    ['Version', state.version],
    ['Active / pending', `${state.active.length} / ${state.pending.length}`],
    ['Network rules', state.backstop.dnr + (state.backstop.dnrLeftOut ? ` (${state.backstop.dnrLeftOut} exceptions left out: pattern too big)` : '')],
    ['Message body check', state.backstop.webRequest + (state.backstop.webRequestError ? ` (${state.backstop.webRequestError})` : '')],
    ['Last server time', state.serverHigh ? fmtTime(state.serverHigh) : 'none yet'],
  ]);
  $('keyBox').hidden = state.hasPolicyKey;
}

function resultChip(e) {
  if (e.kind === 'commit' || e.kind === 'policy' || e.kind === 'clock') return el('span', { class: 'chip expired', text: 'info' });
  if (e.allowed) return el('span', { class: 'chip ok', text: 'allowed' });
  return el('span', { class: 'chip no', text: e.unavailable ? 'denied (unavailable)' : 'denied' });
}

function restrictionName(e) {
  if (e.label) return e.label;
  const names = (e.restrictionIds || []).map((id) => labels.get(id)).filter(Boolean);
  return names.join(', ');
}

function renderRows() {
  const q = $('filter').value.trim().toLowerCase();
  const deniedOnly = $('deniedOnly').checked;
  const list = entries.filter((e) => {
    if (deniedOnly && (e.allowed || ['commit', 'policy', 'clock'].includes(e.kind))) return false;
    if (!q) return true;
    return [e.text, e.reason, restrictionName(e), e.kind, e.conversationId].some((s) => (s || '').toLowerCase().includes(q));
  });
  $('count').textContent = `${list.length} entr${list.length === 1 ? 'y' : 'ies'}`;
  const rows = list.slice(0, shown).map((e) => {
    const key = `${e.t} ${e.kind}`;
    const msgCell = el('td', { class: opened.has(key) ? 'msg open' : 'msg' }, el('div', { class: 'clip', text: e.text || '' }));
    msgCell.addEventListener('click', () => {
      if (msgCell.classList.toggle('open')) opened.add(key);
      else opened.delete(key);
    });
    return el('tr', {},
      el('td', { class: 'time', text: fmtTime(e.t) }),
      el('td', { text: e.kind }),
      el('td', { class: 'conv', text: e.conversationId ? e.conversationId.slice(0, 8) : '' }),
      el('td', {}, resultChip(e)),
      el('td', { text: restrictionName(e) }),
      el('td', { text: e.reason || '' }),
      msgCell);
  });
  $('rows').replaceChildren(...rows);
  $('more').hidden = list.length <= shown;
}

async function load() {
  state = await send({ t: 'getState' });
  if (!state || state.ok === false) {
    $('warnings').replaceChildren(el('div', { class: 'notice bad', text: (state && state.error) || 'The extension is not responding.' }));
    return;
  }
  labels = new Map([...state.active, ...state.pending, ...state.expired].map((r) => [r.id, r.label]));
  $('warnings').replaceChildren(...UI.warnings(state));
  renderPolicy();
  const resp = await send({ t: 'getLog' });
  entries = resp && resp.ok ? resp.log.slice().reverse() : [];
  renderRows();
}

$('filter').addEventListener('input', () => { shown = PAGE; renderRows(); });
$('deniedOnly').addEventListener('change', () => { shown = PAGE; renderRows(); });
$('more').addEventListener('click', () => { shown += PAGE; renderRows(); });
$('keySave').addEventListener('click', async () => {
  const resp = await send({ t: 'setLocalKey', key: $('keyInput').value });
  $('keyMsg').textContent = resp.ok ? 'Saved.' : resp.error;
  $('keyInput').value = '';
  load();
});

load();
setInterval(load, 10000);
