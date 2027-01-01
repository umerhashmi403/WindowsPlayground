/*
 * Classifier Gate: the decision log, in chrome.storage.local.
 *
 * Kept in segments (log.0, log.1, ...) with an index (logIndex), so adding a
 * line rewrites a small segment and not the whole log. Extension storage
 * holds 10 MB in all; the log keeps to BUDGET_BYTES by dropping its oldest
 * segments, so it can never crowd out the commitments.
 */
'use strict';

self.CGLogStore = function CGLogStore(storage) {
  const INDEX = 'logIndex';
  const SEGMENT_BYTES = 200 * 1024;
  const BUDGET_BYTES = 6 * 1024 * 1024;
  const encoder = new TextEncoder();
  const sizeOf = (v) => encoder.encode(JSON.stringify(v)).length;
  const keyOf = (n) => `log.${n}`;

  let index = null; // { next, segments: [{ n, bytes, first, last }] }, oldest first
  let current = []; // entries of the newest segment
  let queue = Promise.resolve();

  /** One operation at a time; a failure never blocks the next one. */
  function run(fn) {
    const p = queue.then(fn);
    queue = p.catch(() => {});
    return p;
  }

  async function load() {
    if (index) return;
    const got = await storage.get([INDEX, 'log']);
    const ix = got[INDEX];
    index = ix && Array.isArray(ix.segments) && Number.isInteger(ix.next) ? ix : { next: 0, segments: [] };
    const newest = index.segments[index.segments.length - 1];
    if (newest) {
      const s = await storage.get(keyOf(newest.n));
      current = Array.isArray(s[keyOf(newest.n)]) ? s[keyOf(newest.n)] : [];
    }
    if (Array.isArray(got.log)) { // version 1.0.0 kept one list
      const old = got.log.filter((e) => e && Number.isFinite(e.t));
      await storage.remove('log');
      for (const e of old) await add(e);
    }
  }

  async function drop(count) {
    const gone = index.segments.splice(0, count);
    if (!gone.length) return;
    if (!index.segments.length) current = [];
    await storage.remove(gone.map((s) => keyOf(s.n)));
    await storage.set({ [INDEX]: index });
  }

  async function add(entry) {
    const bytes = sizeOf(entry) + 1;
    let seg = index.segments[index.segments.length - 1];
    if (!seg || seg.bytes + bytes > SEGMENT_BYTES) {
      seg = { n: index.next++, bytes: 0, first: entry.t, last: entry.t };
      index.segments.push(seg);
      current = [];
    }
    current.push(entry);
    seg.bytes += bytes;
    seg.first = Math.min(seg.first, entry.t);
    seg.last = Math.max(seg.last, entry.t);
    let total = index.segments.reduce((n, s) => n + s.bytes, 0);
    let extra = 0;
    while (total > BUDGET_BYTES && extra < index.segments.length - 1) total -= index.segments[extra++].bytes;
    if (extra) await drop(extra);
    await storage.set({ [keyOf(seg.n)]: current, [INDEX]: index });
  }

  return {
    append: (entry) => run(async () => { await load(); await add(entry); }),

    /** Every entry newer than the cutoff, oldest first. */
    read: (cutoff) => run(async () => {
      await load();
      const keys = index.segments.map((s) => keyOf(s.n));
      const got = await storage.get(keys);
      return keys.flatMap((k) => (Array.isArray(got[k]) ? got[k] : [])).filter((e) => e && e.t >= cutoff);
    }),

    /** Delete entries older than the cutoff. Returns whether any are left. */
    purge: (cutoff) => run(async () => {
      await load();
      let old = 0;
      while (old < index.segments.length && index.segments[old].last < cutoff) old++;
      await drop(old);
      const seg = index.segments[0];
      if (seg && seg.first < cutoff) {
        const key = keyOf(seg.n);
        const newest = index.segments.length === 1;
        const kept = (newest ? current : ((await storage.get(key))[key] || [])).filter((e) => e.t >= cutoff);
        seg.bytes = sizeOf(kept);
        seg.first = kept.length ? kept[0].t : seg.last;
        if (newest) current = kept;
        await storage.set({ [key]: kept, [INDEX]: index });
      }
      return index.segments.length > 0;
    }),

    /** Make room for something more important: drop the oldest half. */
    shrink: () => run(async () => { await load(); await drop(Math.ceil(index.segments.length / 2)); }),
  };
};
