/* Classifier Gate: helpers shared by the popup and the log page. */
'use strict';

const UI = (() => {
  function send(msg) {
    return new Promise((resolve) => {
      try {
        chrome.runtime.sendMessage(msg, (resp) => {
          void chrome.runtime.lastError;
          resolve(resp || { ok: false, error: 'No response from the extension.' });
        });
      } catch (e) {
        resolve({ ok: false, error: String(e && e.message || e) });
      }
    });
  }

  const timeFmt = new Intl.DateTimeFormat(undefined, {
    weekday: 'short', month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit', second: '2-digit', timeZoneName: 'short',
  });

  function fmtTime(ms) {
    return Number.isFinite(ms) ? timeFmt.format(new Date(ms)) : '';
  }

  function el(tag, attrs, ...children) {
    const node = document.createElement(tag);
    for (const [k, v] of Object.entries(attrs || {})) {
      if (v === undefined || v === null || v === false) continue;
      if (k === 'class') node.className = v;
      else if (k === 'text') node.textContent = v;
      else if (k.startsWith('on') && typeof v === 'function') node.addEventListener(k.slice(2), v);
      else node.setAttribute(k, v === true ? '' : v);
    }
    for (const c of children.flat()) {
      if (c === null || c === undefined || c === false) continue;
      node.append(c instanceof Node ? c : document.createTextNode(String(c)));
    }
    return node;
  }

  /** Warnings worth showing on every page: missing key, network rules not on. */
  function warnings(state) {
    const out = [];
    if (!state || state.ok === false) return out;
    if (!state.hasPolicyKey && !state.hasLocalKey) {
      out.push(el('div', { class: 'notice bad' },
        el('strong', { text: 'No API key. ' }),
        'Admin policy sets no key, so while a restriction is active every message will be blocked as "classifier unavailable".'));
    }
    const rules = (state.active || []).length && state.backstop ? state.backstop.dnr : 'active';
    if (rules !== 'active') {
      out.push(el('div', { class: 'notice bad' },
        el('strong', { text: 'Network rules are not on. ' }), `Only the check inside the page is enforcing (${rules}).`));
    }
    return out;
  }

  return { send, fmtTime, el, warnings };
})();
