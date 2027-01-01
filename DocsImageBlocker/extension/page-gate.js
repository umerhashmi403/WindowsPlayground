/*
 * Inserted Image Blocker for Google Docs: canvas gate, in the page's MAIN world.
 *
 * Google Docs paints a document onto <canvas>. Text, bullets, chips and their
 * icons are drawn as text and vector shapes; inserted images and drawings are
 * the only things painted with drawImage (or, for picture fills, createPattern).
 * This script runs before Docs does and puts a grey box in their place.
 *
 * It is the layer that catches what the network rules in rules.json can't see:
 * a picture that was just pasted (blob:), one from Docs' offline copy
 * (filesystem:), and drawings, which load from an address Sheets may share.
 *
 * Anything it doesn't recognize is treated as a picture and covered.
 */
(() => {
  'use strict';

  const ICON_MAX = 24; // px, in document units: the largest box a remote chip icon may fill
  const FILL = '#e8eaed';
  const EDGE = '#bdc1c6';

  const kindOf = (o) => Object.prototype.toString.call(o).slice(8, -1);
  const makeBitmap = window.createImageBitmap;

  // ImageBitmaps known to hold no picture (made from a canvas or an icon).
  const cleanBitmaps = new WeakSet();

  // Google's own interface images. Nothing a user inserts is served from here.
  function isInterfaceHost(url) {
    return url.protocol === 'https:' &&
      (url.hostname === 'gstatic.com' || url.hostname.endsWith('.gstatic.com'));
  }

  // Where Docs serves inserted images and drawings from.
  function isDocsContent(url) {
    return url.hostname === 'docs.google.com' || url.hostname.endsWith('.docs.google.com') ||
      /^\/docsz?\//.test(url.pathname);
  }

  function urlAllowed(address, w, h) {
    let url;
    try { url = new URL(address, document.baseURI); } catch (e) { return false; }
    if (isInterfaceHost(url)) return true;
    // Icon of a third-party smart chip: remote, tiny, and not document content.
    return url.protocol === 'https:' && !isDocsContent(url) &&
      Math.abs(w) <= ICON_MAX && Math.abs(h) <= ICON_MAX;
  }

  // May this source be painted into a w by h box?
  function allowed(source, w, h) {
    switch (kindOf(source)) {
      case 'HTMLCanvasElement':
      case 'OffscreenCanvas':
        return true; // whatever is on it already went through this gate
      case 'HTMLImageElement':
        return urlAllowed(source.currentSrc || source.src, w, h);
      case 'SVGImageElement':
        return urlAllowed(source.href.baseVal, w, h);
      case 'ImageBitmap':
        return cleanBitmaps.has(source);
      default:
        return false;
    }
  }

  function sizeOf(source) {
    const n = (v) => (typeof v === 'number' ? v : (v && v.baseVal ? v.baseVal.value : 0)) || 0;
    return [n(source.naturalWidth) || n(source.width), n(source.naturalHeight) || n(source.height)];
  }

  function gateContext(proto) {
    const draw = proto.drawImage;
    const pattern = proto.createPattern;

    function cover(ctx, x, y, w, h) {
      ctx.save();
      ctx.filter = 'none';
      ctx.shadowColor = 'transparent';
      ctx.fillStyle = FILL;
      ctx.fillRect(x, y, w, h);
      if (Math.abs(w) > ICON_MAX && Math.abs(h) > ICON_MAX) {
        ctx.strokeStyle = EDGE;
        ctx.lineWidth = 1;
        ctx.setLineDash([]);
        ctx.strokeRect(x + 0.5, y + 0.5, w - 1, h - 1);
      }
      ctx.restore();
    }

    proto.drawImage = function drawImage(source, ...a) {
      // (x, y) | (x, y, w, h) | (sx, sy, sw, sh, x, y, w, h)
      const box = a.length >= 8 ? a.slice(4, 8) : a.length >= 4 ? a.slice(0, 4) : [a[0], a[1], ...sizeOf(source)];
      if (allowed(source, box[2], box[3])) return draw.call(this, source, ...a);
      cover(this, ...box);
      return undefined;
    };

    proto.createPattern = function createPattern(source, repetition) {
      if (allowed(source, ...sizeOf(source))) return pattern.call(this, source, repetition);
      const blank = new OffscreenCanvas(1, 1);
      const ctx = blank.getContext('2d');
      ctx.fillStyle = FILL;
      ctx.fillRect(0, 0, 1, 1);
      return pattern.call(this, blank, 'repeat');
    };
  }

  gateContext(CanvasRenderingContext2D.prototype);
  gateContext(OffscreenCanvasRenderingContext2D.prototype);

  window.createImageBitmap = function createImageBitmap(source, ...a) {
    const clean = kindOf(source) === 'ImageData' || (kindOf(source) !== 'Blob' && allowed(source, ...sizeOf(source)));
    return makeBitmap.call(window, source, ...a).then((bitmap) => {
      if (clean) cleanBitmaps.add(bitmap);
      return bitmap;
    });
  };

  const transfer = OffscreenCanvas.prototype.transferToImageBitmap;
  OffscreenCanvas.prototype.transferToImageBitmap = function transferToImageBitmap() {
    const bitmap = transfer.call(this);
    cleanBitmaps.add(bitmap);
    return bitmap;
  };
})();
