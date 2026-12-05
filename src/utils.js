(function (root, factory) {
  const api = factory();
  root.DragImageUtils = api;
  if (typeof module === 'object' && module.exports) {
    module.exports = api;
  }
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  const SHELF_MENU_SEND = 'dragimage-send-shelf';
  const SHELF_MENU_EDIT = 'dragimage-edit-shelf';

  const DEFAULT_SETTINGS = {
    enabled: true,
    convertWebpAvif: true,
    unlockNormalDrag: true,
    altPierceMode: true,
    bgMode: 'original',
    enhanceMode: 'off',
    watermarkMode: 'off',
    outputFormat: 'png',
    shelfShortcut: 'Ctrl+Alt+D',
    themeMode: 'auto',
    disabledHosts: []
  };

  /**
   * Normalize background processing mode to one of: 'original', 'white', 'transparent'.
   * @param {string} mode
   * @returns {'original'|'white'|'transparent'}
   */
  function normalizeBgMode(mode) {
    if (typeof mode !== 'string') return 'original';
    const clean = mode.trim().toLowerCase();
    if (clean === 'white' || clean === 'transparent') {
      return clean;
    }
    return 'original';
  }

  /**
   * Normalize neural photo enhancer mode to one of: 'off', '1x', '2x', '4x'.
   * @param {string} mode
   * @returns {'off'|'1x'|'2x'|'4x'}
   */
  function normalizeEnhanceMode(mode) {
    if (typeof mode !== 'string') return 'off';
    const clean = mode.trim().toLowerCase();
    if (clean === '1x' || clean === '2x' || clean === '4x') {
      return clean;
    }
    return 'off';
  }

  /** @returns {'off'|'auto'} */
  function normalizeWatermarkMode(mode) {
    return typeof mode === 'string' && mode.trim().toLowerCase() === 'auto' ? 'auto' : 'off';
  }

  /** @returns {'png'|'svg'} */
  function normalizeOutputFormat(fmt) {
    return typeof fmt === 'string' && fmt.trim().toLowerCase() === 'svg' ? 'svg' : 'png';
  }

  /**
   * Normalize UI theme mode to one of: 'auto', 'dark', 'light'.
   * @param {string} mode
   * @returns {'auto'|'dark'|'light'}
   */
  function normalizeThemeMode(mode) {
    if (typeof mode !== 'string') return 'auto';
    const clean = mode.trim().toLowerCase();
    if (clean === 'dark' || clean === 'light') {
      return clean;
    }
    return 'auto';
  }

  const SHORTCUT_CONFLICTS = {
    'Ctrl+C': 'Copiar en el sistema/navegador',
    'Ctrl+V': 'Pegar en el sistema/navegador',
    'Ctrl+X': 'Cortar en el sistema/navegador',
    'Ctrl+Z': 'Deshacer en el sistema/navegador',
    'Ctrl+Y': 'Rehacer en el sistema/navegador',
    'Ctrl+A': 'Seleccionar todo',
    'Ctrl+T': 'Nueva pestaña en Chrome',
    'Ctrl+W': 'Cerrar pestaña en Chrome',
    'Ctrl+N': 'Nueva ventana en Chrome',
    'Ctrl+R': 'Recargar página en Chrome',
    'Ctrl+L': 'Barra de direcciones en Chrome',
    'Ctrl+F': 'Buscar en la página',
    'Ctrl+P': 'Imprimir en Chrome',
    'Ctrl+S': 'Guardar en Chrome/Photoshop',
    'Ctrl+H': 'Historial de Chrome',
    'Ctrl+J': 'Descargas de Chrome',
    'Ctrl+D': 'Guardar marcador en Chrome',
    'Ctrl+Shift+T': 'Reabrir pestaña cerrada en Chrome',
    'Ctrl+Shift+N': 'Ventana incógnito en Chrome',
    'Ctrl+Shift+I': 'Herramientas de desarrollador',
    'Ctrl+Shift+J': 'Consola de desarrollador',
    'Alt+F4': 'Cerrar ventana activa en Windows',
    F5: 'Recargar página',
    F11: 'Pantalla completa',
    F12: 'Herramientas de desarrollador'
  };

  function resolveShortcutKey(rawToken) {
    if (!rawToken || typeof rawToken !== 'string') return null;
    const token = rawToken.trim();
    if (/^[a-zA-Z]$/.test(token)) {
      const upper = token.toUpperCase();
      return { key: upper, code: `Key${upper}`, vk: upper.charCodeAt(0), isFn: false };
    }
    if (/^[0-9]$/.test(token)) {
      return { key: token, code: `Digit${token}`, vk: 48 + Number(token), isFn: false };
    }
    const fnMatch = /^F([1-9]|1[0-2])$/i.exec(token);
    if (fnMatch) {
      const num = Number(fnMatch[1]);
      return { key: `F${num}`, code: `F${num}`, vk: 111 + num, isFn: true };
    }
    return null;
  }

  /**
   * Parse a keyboard shortcut string such as "Ctrl+Alt+D" into normalized metadata.
   * Non-function keys require Ctrl or Alt so typing isn't intercepted.
   * @param {string} raw
   * @returns {{label:string,ctrl:boolean,alt:boolean,shift:boolean,key:string,code:string,mods:number,vk:number}|null}
   */
  function parseShortcut(raw) {
    if (typeof raw !== 'string') return null;
    const parts = raw
      .split('+')
      .map((p) => p.trim())
      .filter(Boolean);
    if (parts.length === 0) return null;

    let ctrl = false;
    let alt = false;
    let shift = false;
    let keyToken = null;

    for (const part of parts) {
      const low = part.toLowerCase();
      if (low === 'ctrl' || low === 'control') {
        ctrl = true;
      } else if (low === 'alt' || low === 'option') {
        alt = true;
      } else if (low === 'shift') {
        shift = true;
      } else if (keyToken === null) {
        keyToken = part;
      } else {
        return null;
      }
    }

    const resolved = resolveShortcutKey(keyToken);
    if (!resolved) return null;

    if (!ctrl && !alt && !shift) return null;
    if (!resolved.isFn && !ctrl && !alt) return null;

    const labelParts = [];
    if (ctrl) labelParts.push('Ctrl');
    if (alt) labelParts.push('Alt');
    if (shift) labelParts.push('Shift');
    labelParts.push(resolved.key);

    return {
      label: labelParts.join('+'),
      ctrl,
      alt,
      shift,
      key: resolved.key,
      code: resolved.code,
      mods: (alt ? 1 : 0) | (ctrl ? 2 : 0) | (shift ? 4 : 0),
      vk: resolved.vk
    };
  }

  /**
   * Format a browser KeyboardEvent into a canonical shortcut label, or null if incomplete/invalid.
   * @param {KeyboardEvent} e
   * @returns {string|null}
   */
  function formatShortcutFromEvent(e) {
    if (!e || e.metaKey) return null;
    const ignored = new Set(['Control', 'Alt', 'Shift', 'Meta', 'AltGraph']);
    if (e.key && ignored.has(e.key)) return null;

    let keyPart = null;
    if (e.code && /^Key([A-Z])$/.test(e.code)) {
      keyPart = e.code.slice(3);
    } else if (e.code && /^Digit([0-9])$/.test(e.code)) {
      keyPart = e.code.slice(5);
    } else if (e.code && /^F([1-9]|1[0-2])$/.test(e.code)) {
      keyPart = e.code;
    } else if (e.key) {
      keyPart = e.key;
    }

    if (!keyPart) return null;
    const parts = [];
    if (e.ctrlKey) parts.push('Ctrl');
    if (e.altKey) parts.push('Alt');
    if (e.shiftKey) parts.push('Shift');
    parts.push(keyPart);
    const parsed = parseShortcut(parts.join('+'));
    return parsed ? parsed.label : null;
  }

  /**
   * Check whether a KeyboardEvent matches a configured shortcut string.
   * @param {KeyboardEvent} e
   * @param {string} shortcutStr
   * @returns {boolean}
   */
  function matchesShortcutEvent(e, shortcutStr) {
    if (!e || e.metaKey) return false;
    const parsed = parseShortcut(shortcutStr) || parseShortcut('Ctrl+Alt+D');
    if (!parsed) return false;
    if (
      Boolean(e.ctrlKey) !== parsed.ctrl ||
      Boolean(e.altKey) !== parsed.alt ||
      Boolean(e.shiftKey) !== parsed.shift
    ) {
      return false;
    }
    return (
      e.code === parsed.code ||
      (typeof e.key === 'string' && e.key.toUpperCase() === parsed.key)
    );
  }

  /**
   * Human label for a canonical shortcut on the given OS (macOS names the keys Control/Option).
   * @param {string} label canonical label, e.g. "Ctrl+Alt+D"
   * @param {string} os chrome.runtime.getPlatformInfo().os
   * @returns {string}
   */
  function displayShortcut(label, os) {
    if (os !== 'mac' || typeof label !== 'string') return label;
    const names = { Ctrl: 'Control', Alt: 'Option' };
    return label
      .split('+')
      .map((p) => names[p] || p)
      .join('+');
  }

  /**
   * Warn if a shortcut collides with common browser or OS hotkeys.
   * @param {string} shortcutStr
   * @returns {string|null}
   */
  function getShortcutConflictWarning(shortcutStr) {
    const parsed = parseShortcut(shortcutStr);
    if (!parsed) return null;
    const reason = SHORTCUT_CONFLICTS[parsed.label];
    if (!reason) return null;
    return `Puede chocar con "${reason}" (${parsed.label}).`;
  }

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

  /**
   * Build OS-specific installation labels and commands for the extension popup.
   * @param {string} os - 'win', 'mac', or 'linux'
   * @param {string} extensionId
   * @returns {{os: string, osLabel: string, title: string, buttonLabel: string, installCommand: string, hintText: string, copiedFeedback: string}}
   */
  function getPlatformInstallInfo(os, extensionId) {
    const cleanId = typeof extensionId === 'string' ? extensionId.trim() : '';
    const normOs = os === 'mac' || os === 'linux' ? os : 'win';
    if (normOs === 'mac') {
      return {
        os: 'mac',
        osLabel: 'macOS',
        title: 'Asistente nativo de macOS',
        buttonLabel: 'Copiar comando Terminal',
        installCommand: `bash ./native-host/macos/install-macos.sh "${cleanId}"`,
        hintText: 'Haz doble clic en install.command (carpeta del proyecto) o pega el comando en Terminal y pulsa Reprobar.',
        copiedFeedback: 'Comando copiado. Ejecútalo dentro de la carpeta del proyecto en Terminal.'
      };
    }
    if (normOs === 'linux') {
      return {
        os: 'linux',
        osLabel: 'Linux',
        title: 'Asistente nativo de Linux',
        buttonLabel: 'Copiar comando Terminal',
        installCommand: `bash ./native-host/linux/install-linux.sh "${cleanId}"`,
        hintText: 'Ejecuta ./install.sh en la carpeta del proyecto o pega el comando en Terminal y pulsa Reprobar.',
        copiedFeedback: 'Comando copiado. Ejecútalo dentro de la carpeta del proyecto en Terminal.'
      };
    }
    return {
      os: 'win',
      osLabel: 'Windows',
      title: 'Asistente nativo de Windows',
      buttonLabel: 'Copiar comando PowerShell',
      installCommand: `powershell -ExecutionPolicy Bypass -File ".\\native-host\\install-helper.ps1" -ExtensionId "${cleanId}"`,
      hintText: 'Ejecuta install.bat en la carpeta del proyecto o pega el comando en PowerShell y pulsa Reprobar.',
      copiedFeedback: 'Comando copiado. Ejecútalo dentro de la carpeta del proyecto en PowerShell.'
    };
  }

  return {
    DEFAULT_SETTINGS,
    normalizeBgMode,
    normalizeEnhanceMode,
    normalizeWatermarkMode,
    normalizeOutputFormat,
    normalizeThemeMode,
    parseShortcut,
    formatShortcutFromEvent,
    matchesShortcutEvent,
    getShortcutConflictWarning,
    displayShortcut,
    getPlatformInstallInfo,
    extractBackgroundImageUrls,
    detectImageTypeFromBytes,
    mimeToExt,
    extToMime,
    isWebpOrAvif,
    buildSafeFilename,
    uint8ArrayToBase64,
    base64ToUint8Array,
    SHELF_MENU_SEND,
    SHELF_MENU_EDIT
  };
});
