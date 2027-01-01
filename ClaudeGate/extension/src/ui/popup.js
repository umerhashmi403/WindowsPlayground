/* Classifier Gate: toolbar popup. Adds and shows restrictions; never removes or changes one. */
'use strict';

const C = globalThis.CGCore;
const { send, fmtTime, el } = UI;
const $ = (id) => document.getElementById(id);

let state = null;
let pendingCommit = null; // the input shown on the confirmation screen

// ------------------------------------------------------------------ views --

function show(view) {
  for (const id of ['statusView', 'formView', 'confirmView']) $(id).hidden = id !== view;
}

function remaining(ms) {
  return C.formatDuration(Math.max(0, ms));
}

function card(r, kind) {
  const now = Date.now();
  let times;
  if (kind === 'pending') {
    times = [el('div', {}, 'Starts ', fmtTime(r.startsAt)), el('div', {}, 'Ends ', fmtTime(r.endsAt)),
      el('div', {}, 'Starts in ', el('span', { class: 'remain', 'data-until': r.startsAt }, remaining(r.startsAt - now)))];
  } else if (kind === 'active') {
    const waiting = (state.awaitingExpiry || []).includes(r.id);
    times = [el('div', {}, 'Started ', fmtTime(r.startsAt)), el('div', {}, 'Ends ', fmtTime(r.endsAt)),
      waiting ? el('div', {}, el('span', { class: 'remain' }, 'Confirming the end time with the server…'))
        : el('div', {}, el('span', { class: 'remain', 'data-until': r.endsAt }, remaining(r.endsAt - now)), ' left')];
  } else {
    times = [el('div', {}, fmtTime(r.startsAt), ' to ', fmtTime(r.endsAt))];
  }
  return el('div', { class: 'card', 'data-id': r.id },
    el('div', { class: 'head' },
      el('span', { class: 'name', text: r.label }),
      el('span', { class: `chip ${kind}`, text: kind })),
    el('div', { class: 'times' }, times),
    el('details', {}, el('summary', { text: 'Full text' }), el('div', { class: 'fulltext', text: r.text })));
}

/** Ids of the cards whose full text is open, so a refresh can leave them open. */
function openCards() {
  return new Set([...document.querySelectorAll('.card')].filter((c) => c.querySelector('details').open).map((c) => c.dataset.id));
}

function renderStatus() {
  const open = openCards();
  const w = $('warnings');
  w.replaceChildren(...UI.warnings(state));
  if (!state || state.ok === false) {
    $('summary').textContent = state && state.error ? state.error : 'The extension is not responding.';
    $('newBtn').disabled = true;
    return;
  }
  const a = state.active.length;
  const p = state.pending.length;
  $('summary').textContent = a || p
    ? [a ? `${a} active` : null, p ? `${p} pending` : null].filter(Boolean).join(' · ')
    : 'No active restrictions. claude.ai works normally.';

  const live = [...state.active.map((r) => card(r, 'active')), ...state.pending.map((r) => card(r, 'pending'))];
  $('live').replaceChildren(...(live.length ? live : [el('p', { class: 'empty', text: 'None.' })]));

  $('historyCount').textContent = String(state.expired.length);
  $('history').replaceChildren(...state.expired.map((r) => card(r, 'expired')));
  for (const c of document.querySelectorAll('.card')) c.querySelector('details').open = open.has(c.dataset.id);

  const atCap = a + p >= state.policy.MaxRestrictions;
  $('newBtn').disabled = atCap;
  $('capNote').hidden = !atCap;
  if (atCap) {
    $('capNote').textContent = `At the cap of ${state.policy.MaxRestrictions}. The next slot frees up at ${fmtTime(state.nextSlot)}.`;
  }
}

function tickCountdowns() {
  const now = Date.now();
  for (const span of document.querySelectorAll('[data-until]')) {
    span.textContent = remaining(Number(span.getAttribute('data-until')) - now);
  }
}

async function refresh() {
  state = await send({ t: 'refresh' });
  if (!$('statusView').hidden) renderStatus();
}

// ------------------------------------------------------------------- form --

function num(id) {
  const v = Number($(id).value);
  return Number.isFinite(v) && v > 0 ? v : 0;
}

function startMode() {
  return document.querySelector('input[name="start"]:checked').value;
}

/** Read the form into a commit input plus a preview, or an error. */
function readForm() {
  const label = $('label').value.trim();
  const text = $('text').value.trim();
  const durationMs = ((num('durD') * 24 + num('durH')) * 60 + num('durM')) * C.MINUTE;
  const now = Date.now();
  let delayMs = 0;
  let startAt = null;
  const mode = startMode();
  if (mode === 'after') delayMs = ((num('delayD') * 24 + num('delayH')) * 60 + num('delayM')) * C.MINUTE;
  if (mode === 'at') {
    const v = $('startAt').value;
    startAt = v ? new Date(v).getTime() : NaN;
  }
  const input = { label, text, durationMs };
  if (mode === 'at') input.startAt = startAt;
  else input.delayMs = delayMs;

  const policy = state.policy;
  const live = state.active.length + state.pending.length;
  let error = '';
  if (mode === 'at' && !Number.isFinite(startAt)) error = 'Choose a start date and time.';
  else if (mode === 'at' && startAt < now) error = 'That start time has passed.';
  const startsAt = mode === 'at' ? startAt : now + delayMs;
  const effDelay = startsAt - now;
  if (!error && effDelay > policy.MaxDelayMinutes * C.MINUTE) {
    error = `The delay can be at most ${C.formatDuration(policy.MaxDelayMinutes * C.MINUTE)} (admin policy).`;
  }
  if (!error && durationMs < C.MIN_DURATION_MS) error = 'The duration must be at least 1 minute.';
  if (!error && durationMs > policy.MaxDurationMinutes * C.MINUTE) {
    error = `The duration can be at most ${C.formatDuration(policy.MaxDurationMinutes * C.MINUTE)} (admin policy).`;
  }
  if (!error && live >= policy.MaxRestrictions) error = `At the cap of ${policy.MaxRestrictions}. The next slot frees up at ${fmtTime(state.nextSlot)}.`;
  return { input, mode, startsAt, endsAt: startsAt + durationMs, durationMs, error, missing: !label || !text };
}

function renderForm() {
  const f = readForm();
  $('afterBox').hidden = f.mode !== 'after';
  $('atBox').hidden = f.mode !== 'at';
  $('textCount').textContent = String($('text').value.length);
  $('preview').replaceChildren(
    el('div', {}, el('strong', { text: 'Starts: ' }), f.mode === 'now' ? 'when you commit' : (Number.isFinite(f.startsAt) ? fmtTime(f.startsAt) : '—')),
    el('div', {}, el('strong', { text: 'Ends: ' }), Number.isFinite(f.endsAt) ? fmtTime(f.endsAt) : '—'),
    el('div', {}, el('strong', { text: 'Lasts: ' }), C.formatDuration(f.durationMs)));
  $('formError').hidden = !f.error;
  $('formError').textContent = f.error;
  $('reviewBtn').disabled = !!f.error || f.missing;
}

function openForm() {
  $('textMax').textContent = String(state.policy.MaxRestrictionTextLength);
  $('text').maxLength = state.policy.MaxRestrictionTextLength;
  show('formView');
  renderForm();
  $('text').focus();
}

// ---------------------------------------------------------------- confirm --

function openConfirm() {
  const f = readForm();
  if (f.error || f.missing) return;
  pendingCommit = f;
  $('cLabel').textContent = f.input.label;
  $('cText').textContent = f.input.text;
  $('cStart').textContent = f.mode === 'now' ? `Immediately (${fmtTime(Date.now())})` : fmtTime(f.startsAt);
  $('cEnd').textContent = fmtTime(f.endsAt);
  $('cDur').textContent = C.formatDuration(f.durationMs);
  $('cTimingNote').textContent = f.mode === 'at'
    ? 'The start time is fixed. The end is the start plus the duration.'
    : 'Times count from the moment you press Commit, so they may shift by the seconds you spend here.';
  // Committing is the user's consent to this, so it is said here.
  const p = state.policy;
  $('cSharing').textContent = `By committing you agree that, while it is active, ${p.ReplyCheck ? 'your messages on claude.ai, the turns before them and the replies' : 'your messages on claude.ai and the turns before them'}`
    + " are sent to Anthropic's API to be checked against it. "
    + (p.LogMessageText ? `They are also kept in the decision log on this device for ${p.LogRetentionDays} ${p.LogRetentionDays === 1 ? 'day' : 'days'}.` : 'The decision log on this device keeps the verdicts, not the text.');
  $('phrase').textContent = state.confirmPhrase;
  $('phraseInput').value = '';
  $('commitBtn').disabled = true;
  $('confirmError').hidden = true;
  show('confirmView');
  $('phraseInput').focus();
}

async function commit() {
  if (!pendingCommit || $('phraseInput').value !== state.confirmPhrase) return;
  $('commitBtn').disabled = true;
  const resp = await send({ t: 'addRestriction', input: pendingCommit.input });
  if (!resp || !resp.ok) {
    $('confirmError').hidden = false;
    $('confirmError').textContent = (resp && resp.error) || 'The commit failed.';
    $('commitBtn').disabled = false;
    return;
  }
  pendingCommit = null;
  $('text').value = '';
  $('label').value = '';
  show('statusView');
  await refresh();
}

// ------------------------------------------------------------------ wiring --

$('openLog').addEventListener('click', (e) => { e.preventDefault(); chrome.runtime.openOptionsPage(); });
$('newBtn').addEventListener('click', openForm);
$('cancelForm').addEventListener('click', () => { show('statusView'); renderStatus(); });
$('reviewBtn').addEventListener('click', openConfirm);
$('backBtn').addEventListener('click', () => { show('formView'); renderForm(); });
$('commitBtn').addEventListener('click', commit);
$('phraseInput').addEventListener('input', () => {
  $('commitBtn').disabled = $('phraseInput').value !== state.confirmPhrase;
});
$('phraseInput').addEventListener('paste', (e) => e.preventDefault());
for (const id of ['text', 'label', 'delayD', 'delayH', 'delayM', 'startAt', 'durD', 'durH', 'durM']) {
  $(id).addEventListener('input', renderForm);
}
for (const r of document.querySelectorAll('input[name="start"]')) r.addEventListener('change', renderForm);

(async () => {
  await refresh();
  renderStatus();
  setInterval(() => {
    tickCountdowns();
    if (!$('formView').hidden) renderForm();
  }, 1000);
  setInterval(refresh, 5000);
})();
