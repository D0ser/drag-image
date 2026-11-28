(function (root, factory) {
  const api = factory();
  root.DragImageUtils = api;
  if (typeof module === 'object' && module.exports) {
    module.exports = api;
  }
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  const DEFAULT_SETTINGS = {
    enabled: true,
    convertWebpAvif: true,
    unlockNormalDrag: true,
    altPierceMode: true,
    disabledHosts: []
  };

  const MIME_TO_EXT = {
    'image/png': 'png',
    'image/jpeg': 'jpg',
    'image/jpg': 'jpg',
    'image/gif': 'gif',
    'image/webp': 'webp',
    'image/avif': 'avif',
    'image/bmp': 'bmp',
    'image/svg+xml': 'svg',
    'image/x-icon': 'ico',
    'image/vnd.microsoft.icon': 'ico'
  };

  const EXT_TO_MIME = {
    png: 'image/png',
    jpg: 'image/jpeg',
    jpeg: 'image/jpeg',
    gif: 'image/gif',
    webp: 'image/webp',
    avif: 'image/avif',
    bmp: 'image/bmp',
    svg: 'image/svg+xml',
    ico: 'image/x-icon'
  };

  /**
   * Extract image URLs from a computed CSS background-image value.
   * Ignores `none` and CSS gradients.
   * @param {string} bgValue
   * @returns {string[]}
   */
  function extractBackgroundImageUrls(bgValue) {
    if (!bgValue || typeof bgValue !== 'string' || bgValue === 'none') {
      return [];
    }
    const urls = [];
    const regex = /url\(\s*(?:"([^"]*)"|'([^']*)'|([^)"'\s]+))\s*\)/gi;
    let match;
    while ((match = regex.exec(bgValue)) !== null) {
      const raw = (match[1] ?? match[2] ?? match[3] ?? '').trim();
      if (raw && !raw.startsWith('#')) {
        urls.push(raw);
      }
    }
    return urls;
  }

  /**
   * Detect image MIME type from raw file bytes (magic numbers).
   * @param {Uint8Array} bytes
   * @returns {string|null}
   */
  function detectImageTypeFromBytes(bytes) {
    if (!bytes || bytes.length < 4) {
      return null;
    }

    // PNG: 89 50 4E 47
    if (bytes[0] === 0x89 && bytes[1] === 0x50 && bytes[2] === 0x4e && bytes[3] === 0x47) {
      return 'image/png';
    }

    // JPEG: FF D8 FF
    if (bytes[0] === 0xff && bytes[1] === 0xd8 && bytes[2] === 0xff) {
      return 'image/jpeg';
    }

    // GIF: GIF8
    if (bytes[0] === 0x47 && bytes[1] === 0x49 && bytes[2] === 0x46 && bytes[3] === 0x38) {
      return 'image/gif';
    }

    // BMP: BM
    if (bytes[0] === 0x42 && bytes[1] === 0x4d) {
      return 'image/bmp';
    }

    // WebP: RIFF....WEBP
    if (
      bytes.length >= 12 &&
      bytes[0] === 0x52 && bytes[1] === 0x49 && bytes[2] === 0x46 && bytes[3] === 0x46 &&
      bytes[8] === 0x57 && bytes[9] === 0x45 && bytes[10] === 0x42 && bytes[11] === 0x50
    ) {
      return 'image/webp';
    }

    // AVIF: ....ftyp followed by avif / avis / mif1
    if (
      bytes.length >= 12 &&
      bytes[4] === 0x66 && bytes[5] === 0x74 && bytes[6] === 0x79 && bytes[7] === 0x70
    ) {
      const brand = String.fromCharCode(bytes[8], bytes[9], bytes[10], bytes[11]);
      if (brand === 'avif' || brand === 'avis' || brand === 'mif1') {
        return 'image/avif';
      }
    }

    // SVG: text starting with <svg or <?xml containing <svg
    const sampleLen = Math.min(bytes.length, 512);
    let head = '';
    for (let i = 0; i < sampleLen; i++) {
      head += String.fromCharCode(bytes[i]);
    }
    const trimmed = head.replace(/^\uFEFF/, '').trimStart().toLowerCase();
    if (trimmed.startsWith('<svg') || (trimmed.startsWith('<?xml') && trimmed.includes('<svg'))) {
      return 'image/svg+xml';
    }

    return null;
  }

  /**
   * Map a MIME type to a file extension.
   * @param {string} mime
   * @returns {string}
   */
  function mimeToExt(mime) {
    if (!mime || typeof mime !== 'string') return 'png';
    const clean = mime.split(';')[0].trim().toLowerCase();
    return MIME_TO_EXT[clean] || 'png';
  }

  /**
   * Map a file extension or URL to a MIME type.
   * @param {string} extOrUrl
   * @returns {string|null}
   */
  function extToMime(extOrUrl) {
    if (!extOrUrl || typeof extOrUrl !== 'string') return null;
    let ext = extOrUrl.trim().toLowerCase();
    if (ext.includes('/') || ext.includes('.')) {
      try {
        const parsed = new URL(ext, 'https://example.invalid');
        const lastSeg = parsed.pathname.split('/').pop() || '';
        const dotIdx = lastSeg.lastIndexOf('.');
        ext = dotIdx !== -1 ? lastSeg.slice(dotIdx + 1) : '';
      } catch (_) {
        const clean = ext.split(/[?#]/)[0];
        const dotIdx = clean.lastIndexOf('.');
        ext = dotIdx !== -1 ? clean.slice(dotIdx + 1) : clean;
      }
    }
    return EXT_TO_MIME[ext] || null;
  }

  /**
   * Check whether the MIME type or URL hints at WebP or AVIF.
   * @param {string} mime
   * @param {string} url
   * @returns {boolean}
   */
  function isWebpOrAvif(mime, url) {
    const cleanMime = (mime || '').split(';')[0].trim().toLowerCase();
    if (cleanMime === 'image/webp' || cleanMime === 'image/avif') {
      return true;
    }
    if (!url || typeof url !== 'string') {
      return false;
    }
    const lowerUrl = url.toLowerCase();
    if (/\.(webp|avif)(?:[?#]|$)/i.test(lowerUrl)) {
      return true;
    }
    if (/[?&](?:fm|format|f|auto|output)=(?:webp|avif)(?:&|#|$)/i.test(lowerUrl)) {
      return true;
    }
    return false;
  }

  /**
   * Build a Windows-safe filename with an extension matching the final MIME type.
   * @param {string} url
   * @param {string} mime
   * @param {string} [fallbackBase='imagen']
   * @returns {string}
   */
  function buildSafeFilename(url, mime, fallbackBase = 'imagen') {
    const targetExt = mimeToExt(mime);
    let base = fallbackBase;

    if (url && typeof url === 'string' && !url.startsWith('data:') && !url.startsWith('blob:')) {
      try {
        const parsed = new URL(url, 'https://example.invalid');
        const segments = parsed.pathname.split('/').filter(Boolean);
        const last = segments.length ? decodeURIComponent(segments[segments.length - 1]) : '';
        if (last) {
          base = last;
        }
      } catch (_) {
        const cleaned = url.split(/[?#]/)[0];
        const parts = cleaned.split('/').filter(Boolean);
        if (parts.length) {
          base = parts[parts.length - 1];
        }
      }
    }

    // Strip known image extension if present so we replace it cleanly with targetExt
    base = base.replace(/\.(png|jpe?g|gif|webp|avif|bmp|svg|ico)$/i, '');

    // Remove Windows-invalid characters and control characters
    base = base
      .replace(/[<>:"/\\|?*\x00-\x1f]/g, '_')
      .replace(/\s+/g, '_')
      .replace(/^_+|_+$/g, '');

    if (!base || base === '.' || base === '..') {
      base = fallbackBase;
    }

    const maxBaseLen = Math.max(1, 80 - targetExt.length - 1);
    if (base.length > maxBaseLen) {
      base = base.slice(0, maxBaseLen).replace(/_+$/g, '') || fallbackBase;
    }

    return `${base}.${targetExt}`;
  }

  /**
   * Convert a Uint8Array to a base64 string without overflowing the call stack.
   * @param {Uint8Array} bytes
   * @returns {string}
   */
  function uint8ArrayToBase64(bytes) {
    if (!bytes || bytes.length === 0) return '';
    const CHUNK = 0x8000;
    const parts = [];
    for (let i = 0; i < bytes.length; i += CHUNK) {
      const slice = bytes.subarray(i, i + CHUNK);
      parts.push(String.fromCharCode.apply(null, slice));
    }
    return btoa(parts.join(''));
  }

  /**
   * Decode a base64 string into a Uint8Array.
   * @param {string} base64
   * @returns {Uint8Array}
   */
  function base64ToUint8Array(base64) {
    if (!base64) return new Uint8Array(0);
    const binary = atob(base64);
    const bytes = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) {
      bytes[i] = binary.charCodeAt(i);
    }
    return bytes;
  }

  return {
    DEFAULT_SETTINGS,
    extractBackgroundImageUrls,
    detectImageTypeFromBytes,
    mimeToExt,
    extToMime,
    isWebpOrAvif,
    buildSafeFilename,
    uint8ArrayToBase64,
    base64ToUint8Array
  };
});
