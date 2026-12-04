(function () {
  'use strict';

  if (window.__dragImageExtLoaded) {
    return;
  }
  window.__dragImageExtLoaded = true;

  const utils = globalThis.DragImageUtils;
  if (!utils) {
    return;
  }

  const {
    DEFAULT_SETTINGS,
    matchesShortcutEvent,
    extractBackgroundImageUrls,
    extToMime,
    isWebpOrAvif,
    uint8ArrayToBase64,
    base64ToUint8Array
  } = utils;

  const MAX_CACHE = 20;
  const MAX_EPHEMERAL_BLOBS = 15;
  const MAX_DATA_URL_BASE64_LEN = 5_500_000;
  const MIN_SIZE_PX = 16;

  let settings = { ...DEFAULT_SETTINGS };
  const imageCache = new Map();
  const ephemeralBlobUrls = [];
  const modifiedDraggableMap = new WeakMap();

  let altHeld = false;
  let didUseAlt = false;
  let isDragging = false;
  let lastMouseX = 0;
  let lastMouseY = 0;
  let rafPending = false;
  let currentTarget = null;
  let currentTargetBlobUrl = null;
  let currentTargetBlob = null;

  // Shake-to-open-shelf state (Dropshelf / Dropover style)
  let lastShakeX = 0;
  let lastShakeDir = 0;
  let shakeReversals = 0;
  let shakeWindowStart = 0;
  let lastShakeTriggerAt = 0;

  // Shadow DOM overlay elements
  let overlayHost = null;
  let overlayBox = null;
  let overlayBadge = null;
  let overlayProxy = null;

  // Separate toast host (top frame only)
  let toastHost = null;
  let toastTimer = null;

  // --- Settings sync ---

  function isActiveForSite() {
    if (!settings.enabled) return false;
    const host = location.hostname;
    if (host && Array.isArray(settings.disabledHosts) && settings.disabledHosts.includes(host)) {
      return false;
    }
    return true;
  }

  function loadSettings() {
    try {
      chrome.storage.sync.get(DEFAULT_SETTINGS, (stored) => {
        if (chrome.runtime.lastError || !stored) return;
        settings = { ...DEFAULT_SETTINGS, ...stored };
        if ((!isActiveForSite() || !settings.altPierceMode) && !isDragging) {
          hideAltOverlay();
        }
      });
    } catch (_) {
      // Ignore if context invalidated
    }
  }

  try {
    chrome.storage.onChanged.addListener((changes, areaName) => {
      if (areaName !== 'sync') return;
      for (const [key, change] of Object.entries(changes)) {
        settings[key] = change.newValue;
      }
      if ((!isActiveForSite() || !settings.altPierceMode) && !isDragging) {
        hideAltOverlay();
      }
    });
  } catch (_) {
    // Ignore if context unavailable
  }

  loadSettings();

  // --- Toast UI ---

  function showToast(text, isError = false) {
    if (window !== window.top) return;
    if (!toastHost) {
      toastHost = document.createElement('div');
      toastHost.id = 'dragimage-toast-host';
      toastHost.style.cssText =
        'position:fixed;right:18px;bottom:18px;z-index:2147483647;pointer-events:none;margin:0;padding:0;';
      const shadow = toastHost.attachShadow({ mode: 'closed' });
      const pill = document.createElement('div');
      pill.id = 'pill';
      pill.style.cssText =
        'padding:10px 16px;border-radius:999px;font-family:-apple-system,BlinkMacSystemFont,"SF Pro Text","Segoe UI",Roboto,sans-serif;font-size:12px;font-weight:600;backdrop-filter:blur(24px) saturate(195%);-webkit-backdrop-filter:blur(24px) saturate(195%);box-shadow:inset 0 1px 0 rgba(255,255,255,0.42),0 14px 34px rgba(0,0,0,0.48);border:1px solid rgba(255,255,255,0.28);background:rgba(22,24,30,0.72);color:#f8fafc;';
      shadow.appendChild(pill);
      toastHost.__pill = pill;
      const root = document.documentElement || document.body;
      if (root) root.appendChild(toastHost);
    }

    const pill = toastHost.__pill;
    pill.textContent = text;
    if (isError) {
      pill.style.background = 'linear-gradient(155deg, rgba(120, 28, 28, 0.78), rgba(68, 14, 18, 0.84))';
      pill.style.borderColor = 'rgba(255, 130, 125, 0.52)';
      pill.style.color = '#fef2f2';
    } else {
      pill.style.background = 'linear-gradient(155deg, rgba(30, 34, 44, 0.76), rgba(16, 18, 24, 0.82))';
      pill.style.borderColor = 'rgba(255, 255, 255, 0.36)';
      pill.style.color = '#f8fafc';
    }
    toastHost.style.display = 'block';

    if (toastTimer) clearTimeout(toastTimer);
    toastTimer = setTimeout(() => {
      if (toastHost) toastHost.style.display = 'none';
      toastTimer = null;
    }, 2600);
  }

  // --- Runtime Message Listener (Toasts) ---

  try {
    chrome.runtime.onMessage.addListener((msg) => {
      if (!msg || !msg.type) return false;

      if (msg.type === 'SHOW_TOAST') {
        showToast(msg.text || '', Boolean(msg.isError));
        return false;
      }

      return false;
    });
  } catch (_) {
    // Ignore if context unavailable
  }

  // --- LRU Cache, Ephemeral Blobs & Prefetch ---

  function evictIfNeeded() {
    while (imageCache.size >= MAX_CACHE) {
      const oldestKey = imageCache.keys().next().value;
      const oldest = imageCache.get(oldestKey);
      if (oldest && oldest.blobUrl) {
        URL.revokeObjectURL(oldest.blobUrl);
      }
      imageCache.delete(oldestKey);
    }
  }

  function registerEphemeralBlob(blobUrl) {
    if (!blobUrl) return;
    ephemeralBlobUrls.push(blobUrl);
    while (ephemeralBlobUrls.length > MAX_EPHEMERAL_BLOBS) {
      const oldest = ephemeralBlobUrls.shift();
      if (oldest) {
        URL.revokeObjectURL(oldest);
      }
    }
  }

  function clearAllCache() {
    for (const entry of imageCache.values()) {
      if (entry.blobUrl) {
        URL.revokeObjectURL(entry.blobUrl);
      }
    }
    imageCache.clear();
    while (ephemeralBlobUrls.length > 0) {
      const blobUrl = ephemeralBlobUrls.shift();
      if (blobUrl) {
        URL.revokeObjectURL(blobUrl);
      }
    }
    currentTargetBlobUrl = null;
    currentTargetBlob = null;
  }

  window.addEventListener('pagehide', clearAllCache);

  function getCacheKey(url) {
    return `${settings.convertWebpAvif ? 'conv' : 'raw'}:${url}`;
  }

  function sendMessageAsync(payload) {
    return new Promise((resolve) => {
      try {
        chrome.runtime.sendMessage(payload, (response) => {
          if (chrome.runtime.lastError || !response) {
            resolve(null);
            return;
          }
          resolve(response);
        });
      } catch (_) {
        resolve(null);
      }
    });
  }

  function prefetchImage(url) {
    if (!url || typeof url !== 'string') return null;
    if (!url.startsWith('http://') && !url.startsWith('https://') && !url.startsWith('data:')) {
      return null;
    }

    const key = getCacheKey(url);
    const existing = imageCache.get(key);
    if (existing) {
      imageCache.delete(key);
      imageCache.set(key, existing);
      return existing;
    }

    evictIfNeeded();

    const entry = {
      status: 'pending',
      blobUrl: null,
      dragUrl: url,
      mime: null,
      filename: null,
      width: 0,
      height: 0,
      converted: false,
      sourceUrl: url,
      promise: null
    };

    entry.promise = sendMessageAsync({
      type: 'FETCH_IMAGE',
      url,
      convertWebpAvif: Boolean(settings.convertWebpAvif)
    }).then((response) => {
      if (!response || !response.ok) {
        entry.status = 'error';
        return entry;
      }
      try {
        const bytes = base64ToUint8Array(response.base64);
        const blob = new Blob([bytes], { type: response.mime });
        entry.blobUrl = URL.createObjectURL(blob);
        entry.mime = response.mime;
        entry.filename = response.filename;
        entry.width = response.width || 0;
        entry.height = response.height || 0;
        entry.converted = Boolean(response.converted);

        if (entry.converted) {
          entry.dragUrl =
            response.base64 && response.base64.length <= MAX_DATA_URL_BASE64_LEN
              ? `data:image/png;base64,${response.base64}`
              : entry.blobUrl;

          const pre = new Image();
          pre.src = entry.dragUrl;
        } else {
          entry.dragUrl = url;
        }

        entry.status = 'ready';
      } catch (_) {
        entry.status = 'error';
      }

      if (altHeld && currentTarget && currentTarget.url === url) {
        if (overlayProxy && entry.status === 'ready') {
          overlayProxy.src = entry.converted ? entry.dragUrl : url;
        }
        refreshBadgeForCurrentTarget();
      }
      return entry;
    });

    imageCache.set(key, entry);
    return entry;
  }

  // --- Shake-to-Open Shelf while Dragging (Dropshelf / Dropover) ---

  document.addEventListener(
    'drag',
    (e) => {
      if (!isActiveForSite()) return;
      if (e.screenX === 0 && e.screenY === 0) return;

      const now = Date.now();
      if (now - lastShakeTriggerAt < 1500) {
        lastShakeX = e.screenX;
        return;
      }

      const dx = e.screenX - lastShakeX;
      if (Math.abs(dx) < 14) return;

      const dir = dx > 0 ? 1 : -1;
      lastShakeX = e.screenX;

      if (now - shakeWindowStart > 550) {
        shakeWindowStart = now;
        shakeReversals = 0;
        lastShakeDir = dir;
        return;
      }

      if (lastShakeDir !== 0 && dir !== lastShakeDir) {
        shakeReversals += 1;
        lastShakeDir = dir;
        if (shakeReversals >= 3) {
          shakeReversals = 0;
          lastShakeTriggerAt = now;
          sendMessageAsync({
            type: 'SHOW_SHELF',
            x: e.screenX,
            y: e.screenY
          });
        }
      } else {
        lastShakeDir = dir;
      }
    },
    true
  );

  // --- Mode 1: Smart Normal Drag (100% Native Chrome Drag — NEVER preventDefault) ---

  function resolveImgUrl(img) {
    return img.currentSrc || img.src || '';
  }

  function isLargeEnoughRect(rect) {
    return rect && rect.width >= MIN_SIZE_PX && rect.height >= MIN_SIZE_PX;
  }

  function restoreDraggable(img) {
    const saved = modifiedDraggableMap.get(img);
    if (!saved) return;

    if (saved.modifiedDrag) {
      if (saved.hadDraggableAttr) {
        img.setAttribute('draggable', saved.draggableAttrValue);
      } else {
        img.removeAttribute('draggable');
      }
      img.style.webkitUserDrag = saved.webkitUserDrag;
    }

    if (saved.swappedSrc) {
      if (saved.hadSrcAttr) {
        img.setAttribute('src', saved.origSrcAttr);
      } else {
        img.removeAttribute('src');
      }
      if (saved.hadSrcsetAttr) {
        img.setAttribute('srcset', saved.origSrcsetAttr);
      } else {
        img.removeAttribute('srcset');
      }
      for (const s of saved.pictureSources) {
        if (s.hadSrcset) {
          s.el.setAttribute('srcset', s.origSrcset);
        } else {
          s.el.removeAttribute('srcset');
        }
      }
    }

    modifiedDraggableMap.delete(img);
  }

  document.addEventListener(
    'pointerover',
    (e) => {
      if (!isActiveForSite() || !settings.unlockNormalDrag || !settings.convertWebpAvif) return;
      const target = e.target;
      if (!(target instanceof HTMLImageElement)) return;
      if (overlayHost && (target === overlayHost || overlayHost.contains(target))) return;
      const src = resolveImgUrl(target);
      if (!src) return;
      const rect = target.getBoundingClientRect();
      if (!isLargeEnoughRect(rect)) return;
      prefetchImage(src);
    },
    { capture: true, passive: true }
  );

  document.addEventListener(
    'pointerdown',
    (e) => {
      if (e.button !== 0 || altHeld || !isActiveForSite() || !settings.unlockNormalDrag) return;
      const target = e.target;
      if (!(target instanceof HTMLImageElement)) return;
      if (overlayHost && (target === overlayHost || overlayHost.contains(target))) return;

      const src = resolveImgUrl(target);
      if (!src) return;

      if (settings.convertWebpAvif) {
        prefetchImage(src);
      }

      const computed = getComputedStyle(target);
      const isBlocked = target.draggable === false || computed.webkitUserDrag === 'none';
      const entry = imageCache.get(getCacheKey(src));
      const hasConverted =
        Boolean(settings.convertWebpAvif) &&
        entry &&
        entry.status === 'ready' &&
        entry.converted &&
        Boolean(entry.dragUrl);

      if (!isBlocked && !hasConverted) return;

      const pictureSources = [];
      if (hasConverted && target.parentElement && target.parentElement.tagName === 'PICTURE') {
        const sources = target.parentElement.querySelectorAll('source');
        for (const s of sources) {
          pictureSources.push({
            el: s,
            hadSrcset: s.hasAttribute('srcset'),
            origSrcset: s.getAttribute('srcset')
          });
        }
      }

      const saved = {
        isDragging: false,
        modifiedDrag: isBlocked,
        hadDraggableAttr: target.hasAttribute('draggable'),
        draggableAttrValue: target.getAttribute('draggable'),
        webkitUserDrag: target.style.webkitUserDrag,
        swappedSrc: hasConverted,
        hadSrcAttr: target.hasAttribute('src'),
        origSrcAttr: target.getAttribute('src'),
        hadSrcsetAttr: target.hasAttribute('srcset'),
        origSrcsetAttr: target.getAttribute('srcset'),
        pictureSources
      };
      modifiedDraggableMap.set(target, saved);

      if (isBlocked) {
        target.draggable = true;
        target.style.webkitUserDrag = 'element';
      }

      if (hasConverted) {
        target.removeAttribute('srcset');
        for (const s of pictureSources) {
          s.el.removeAttribute('srcset');
        }
        target.src = entry.dragUrl;
      }

      target.addEventListener(
        'pointerup',
        () => {
          const current = modifiedDraggableMap.get(target);
          if (current && !current.isDragging) {
            restoreDraggable(target);
          }
        },
        { once: true }
      );
      target.addEventListener(
        'dragend',
        () => {
          restoreDraggable(target);
        },
        { once: true }
      );
    },
    { capture: true }
  );

  document.addEventListener(
    'dragstart',
    (e) => {
      if (!isActiveForSite() || !settings.unlockNormalDrag) return;
      if (overlayHost && (e.target === overlayHost || overlayHost.contains(e.target))) return;

      const target = e.target;
      if (!(target instanceof HTMLImageElement)) return;

      const saved = modifiedDraggableMap.get(target);
      if (saved) {
        saved.isDragging = true;
      }

      lastShakeX = e.screenX;
      lastShakeDir = 0;
      shakeReversals = 0;

      // Stop site anti-drag handlers; NEVER call preventDefault() so Chrome drag runs normally
      e.stopImmediatePropagation();
    },
    { capture: true }
  );

  // --- Mode 2: Alt Pierce Mode (overlays, CSS backgrounds, SVG, Canvas + Alt+Clic to Shelf) ---

  function ensureOverlay() {
    if (overlayHost) return;

    overlayHost = document.createElement('div');
    overlayHost.id = 'dragimage-ext-host';
    overlayHost.style.cssText =
      'position:fixed;inset:0;pointer-events:none;z-index:2147483647;display:none;margin:0;padding:0;border:0;';

    const shadow = overlayHost.attachShadow({ mode: 'closed' });

    const style = document.createElement('style');
    style.textContent = `
      .di-box {
        position: fixed;
        box-sizing: border-box;
        border: 1.5px solid rgba(255, 255, 255, 0.65);
        background: linear-gradient(155deg, rgba(255, 255, 255, 0.16), rgba(255, 255, 255, 0.04));
        border-radius: 14px;
        box-shadow:
          inset 0 1px 0 rgba(255, 255, 255, 0.55),
          0 12px 32px rgba(0, 0, 0, 0.34);
        pointer-events: none;
        transition: top 70ms cubic-bezier(0.32, 0.72, 0, 1), left 70ms cubic-bezier(0.32, 0.72, 0, 1), width 70ms cubic-bezier(0.32, 0.72, 0, 1), height 70ms cubic-bezier(0.32, 0.72, 0, 1);
      }
      .di-badge {
        position: fixed;
        padding: 6px 13px;
        border-radius: 999px;
        background: linear-gradient(155deg, rgba(32, 35, 44, 0.72), rgba(16, 18, 24, 0.82));
        backdrop-filter: blur(24px) saturate(195%);
        -webkit-backdrop-filter: blur(24px) saturate(195%);
        color: #f8fafc;
        border: 1px solid rgba(255, 255, 255, 0.34);
        font-family: -apple-system, BlinkMacSystemFont, "SF Pro Text", "Segoe UI", Roboto, sans-serif;
        font-size: 11px;
        font-weight: 600;
        line-height: 1.3;
        letter-spacing: 0.01em;
        white-space: nowrap;
        pointer-events: none;
        box-shadow:
          inset 0 1px 0 rgba(255, 255, 255, 0.45),
          0 10px 26px rgba(0, 0, 0, 0.44);
      }
      .di-proxy {
        position: fixed;
        opacity: 0.001;
        object-fit: contain;
        pointer-events: auto;
        cursor: grab;
        user-select: none;
        -webkit-user-drag: element;
      }
      .di-proxy:active {
        cursor: grabbing;
      }
    `;

    overlayBox = document.createElement('div');
    overlayBox.className = 'di-box';

    overlayBadge = document.createElement('div');
    overlayBadge.className = 'di-badge';

    overlayProxy = document.createElement('img');
    overlayProxy.className = 'di-proxy';
    overlayProxy.draggable = true;
    overlayProxy.alt = '';

    overlayProxy.addEventListener('dragstart', handleProxyDragStart);
    overlayProxy.addEventListener('dragend', handleProxyDragEnd);
    overlayProxy.addEventListener('click', handleProxyClick);

    shadow.appendChild(style);
    shadow.appendChild(overlayBox);
    shadow.appendChild(overlayBadge);
    shadow.appendChild(overlayProxy);

    const root = document.documentElement || document.body;
    if (root) {
      root.appendChild(overlayHost);
    }
  }

  async function sendTargetToFloatingShelf(targetSnapshot, blobSnapshot, screenX, screenY) {
    if (!targetSnapshot) return;

    const bgMode = utils.normalizeBgMode ? utils.normalizeBgMode(settings.bgMode) : (settings.bgMode || 'original');
    const enhanceMode = utils.normalizeEnhanceMode
      ? utils.normalizeEnhanceMode(settings.enhanceMode)
      : (settings.enhanceMode || 'off');
    const watermarkMode = utils.normalizeWatermarkMode
      ? utils.normalizeWatermarkMode(settings.watermarkMode)
      : 'off';
    const outputFormat = utils.normalizeOutputFormat
      ? utils.normalizeOutputFormat(settings.outputFormat)
      : 'png';
    let payload = null;
    if (targetSnapshot.url) {
      payload = {
        type: 'SEND_TO_SHELF',
        url: targetSnapshot.url,
        convertWebpAvif: Boolean(settings.convertWebpAvif),
        bgMode,
        enhanceMode,
        watermarkMode,
        outputFormat,
        showShelf: true,
        x: screenX,
        y: screenY
      };
    } else if (blobSnapshot) {
      const buf = await blobSnapshot.arrayBuffer();
      const base64 = uint8ArrayToBase64(new Uint8Array(buf));
      const ext = targetSnapshot.kind === 'svg' ? 'svg' : 'png';
      payload = {
        type: 'SEND_TO_SHELF',
        filename: `${targetSnapshot.kind}_${targetSnapshot.width}x${targetSnapshot.height}.${ext}`,
        base64,
        bgMode,
        enhanceMode,
        watermarkMode,
        outputFormat,
        showShelf: true,
        x: screenX,
        y: screenY
      };
    }

    if (!payload) return;

    const res = await sendMessageAsync(payload);
    if (!res || !res.ok) {
      showToast('Conecta el Asistente nativo desde el popup de DragImage', true);
    } else if (res.processing) {
      let msg = 'Procesando en el estante...';
      if (watermarkMode === 'auto') {
        msg = 'Quitando marca de agua en el estante...';
      } else if (outputFormat === 'svg') {
        msg = 'Vectorizando a SVG en el estante...';
      } else if (bgMode !== 'original' && enhanceMode !== 'off') {
        msg = `Procesando fondo y mejora ${enhanceMode.toUpperCase()} en el estante...`;
      } else if (enhanceMode !== 'off') {
        msg = `Mejorando calidad ${enhanceMode.toUpperCase()} en el estante...`;
      } else if (bgMode === 'white') {
        msg = 'Procesando fondo blanco en el estante...';
      } else if (bgMode === 'transparent') {
        msg = 'Quitando fondo en el estante...';
      }
      showToast(msg);
    }
  }

  function handleProxyClick(e) {
    if (!currentTarget) return;
    e.preventDefault();
    e.stopPropagation();
    didUseAlt = true;
    const targetSnap = currentTarget;
    const blobSnap = currentTargetBlob;
    const sx = e.screenX;
    const sy = e.screenY;
    hideAltOverlay();
    sendTargetToFloatingShelf(targetSnap, blobSnap, sx, sy);
  }

  function handleProxyDragStart(e) {
    if (!currentTarget || !overlayProxy || !overlayProxy.getAttribute('src')) {
      e.preventDefault();
      return;
    }

    isDragging = true;
    didUseAlt = true;
    lastShakeX = e.screenX;
    lastShakeDir = 0;
    shakeReversals = 0;
    e.stopPropagation();

    requestAnimationFrame(() => {
      if (overlayBox) overlayBox.style.display = 'none';
      if (overlayBadge) overlayBadge.style.display = 'none';
    });
  }

  function handleProxyDragEnd() {
    isDragging = false;
    altHeld = false;
    didUseAlt = false;
    hideAltOverlay();
  }

  function hideAltOverlay() {
    currentTarget = null;
    currentTargetBlobUrl = null;
    currentTargetBlob = null;
    if (overlayHost) {
      overlayHost.style.display = 'none';
    }
    if (overlayProxy) {
      overlayProxy.removeAttribute('src');
    }
    if (overlayBox) overlayBox.style.display = 'block';
    if (overlayBadge) overlayBadge.style.display = 'block';
  }

  function findImageAtPoint(x, y) {
    let elements;
    if (overlayHost) {
      const prevDisplay = overlayHost.style.display;
      overlayHost.style.display = 'none';
      elements = document.elementsFromPoint(x, y);
      overlayHost.style.display = prevDisplay;
    } else {
      elements = document.elementsFromPoint(x, y);
    }

    for (const el of elements) {
      if (!el || el === overlayHost) continue;

      if (el instanceof HTMLImageElement) {
        const src = resolveImgUrl(el);
        const rect = el.getBoundingClientRect();
        if (src && isLargeEnoughRect(rect)) {
          return {
            kind: 'img',
            element: el,
            url: src,
            rect,
            width: el.naturalWidth || Math.round(rect.width),
            height: el.naturalHeight || Math.round(rect.height)
          };
        }
      }

      if (el.tagName === 'PICTURE' || el.tagName === 'FIGURE') {
        const innerImg = el.querySelector('img');
        if (innerImg) {
          const src = resolveImgUrl(innerImg);
          const rect = innerImg.getBoundingClientRect();
          if (
            src &&
            isLargeEnoughRect(rect) &&
            x >= rect.left &&
            x <= rect.right &&
            y >= rect.top &&
            y <= rect.bottom
          ) {
            return {
              kind: 'img',
              element: innerImg,
              url: src,
              rect,
              width: innerImg.naturalWidth || Math.round(rect.width),
              height: innerImg.naturalHeight || Math.round(rect.height)
            };
          }
        }
      }

      if (el instanceof HTMLCanvasElement && el.width > 0 && el.height > 0) {
        const rect = el.getBoundingClientRect();
        if (isLargeEnoughRect(rect)) {
          return {
            kind: 'canvas',
            element: el,
            url: null,
            rect,
            width: el.width,
            height: el.height
          };
        }
      }

      const svgEl = el instanceof SVGSVGElement ? el : (el.closest ? el.closest('svg') : null);
      if (svgEl instanceof SVGSVGElement) {
        const rect = svgEl.getBoundingClientRect();
        if (isLargeEnoughRect(rect)) {
          return {
            kind: 'svg',
            element: svgEl,
            url: null,
            rect,
            width: Math.round(rect.width),
            height: Math.round(rect.height)
          };
        }
      }

      const style = getComputedStyle(el);
      const bgUrls = extractBackgroundImageUrls(style.backgroundImage);
      if (bgUrls.length > 0) {
        const rect = el.getBoundingClientRect();
        if (isLargeEnoughRect(rect)) {
          return {
            kind: 'bg',
            element: el,
            url: bgUrls[0],
            rect,
            width: Math.round(rect.width),
            height: Math.round(rect.height)
          };
        }
      }

      if (el instanceof HTMLVideoElement && el.poster) {
        const rect = el.getBoundingClientRect();
        if (isLargeEnoughRect(rect)) {
          return {
            kind: 'poster',
            element: el,
            url: el.poster,
            rect,
            width: Math.round(rect.width),
            height: Math.round(rect.height)
          };
        }
      }
    }

    return null;
  }

  function prepareCanvasTarget(target) {
    try {
      target.element.toBlob((blob) => {
        if (!blob || currentTarget !== target) return;
        const blobUrl = URL.createObjectURL(blob);
        registerEphemeralBlob(blobUrl);
        currentTargetBlob = blob;
        currentTargetBlobUrl = blobUrl;
        if (overlayProxy) {
          overlayProxy.src = blobUrl;
        }
        refreshBadgeForCurrentTarget();
      }, 'image/png');
    } catch (_) {
      if (overlayBadge) {
        overlayBadge.textContent = 'Canvas protegido (CORS) · No exportable';
      }
    }
  }

  function prepareSvgTarget(target) {
    try {
      const clone = target.element.cloneNode(true);
      if (!clone.getAttribute('xmlns')) {
        clone.setAttribute('xmlns', 'http://www.w3.org/2000/svg');
      }
      const xml = new XMLSerializer().serializeToString(clone);
      const blob = new Blob([xml], { type: 'image/svg+xml;charset=utf-8' });
      const blobUrl = URL.createObjectURL(blob);
      registerEphemeralBlob(blobUrl);
      currentTargetBlob = blob;
      currentTargetBlobUrl = blobUrl;
      if (overlayProxy) {
        overlayProxy.src = blobUrl;
      }
      refreshBadgeForCurrentTarget();
    } catch (_) {
      if (overlayBadge) {
        overlayBadge.textContent = 'SVG · Error al serializar';
      }
    }
  }

  function refreshBadgeForCurrentTarget() {
    if (!overlayBadge || !currentTarget) return;

    const dims = `${currentTarget.width}×${currentTarget.height}`;
    const hint = `Arrastra o ${/Mac/.test(navigator.platform) ? 'Option' : 'Alt'}+Clic → Estante`;

    if (currentTarget.kind === 'canvas') {
      overlayBadge.textContent = currentTargetBlobUrl
        ? `PNG (Canvas) · ${dims} · ${hint}`
        : `Canvas · ${dims} · Preparando...`;
      return;
    }

    if (currentTarget.kind === 'svg') {
      overlayBadge.textContent = `SVG · ${dims} · ${hint}`;
      return;
    }

    const entry = currentTarget.url ? imageCache.get(getCacheKey(currentTarget.url)) : null;
    if (entry && entry.status === 'ready') {
      const extLabel = (entry.mime || 'image/png').replace('image/', '').toUpperCase();
      const convNote = entry.converted ? ' (WebP/AVIF→PNG)' : '';
      const finalDims = entry.width && entry.height ? `${entry.width}×${entry.height}` : dims;
      overlayBadge.textContent = `${extLabel}${convNote} · ${finalDims} · ${hint}`;
    } else if (entry && entry.status === 'pending') {
      const willConvert = settings.convertWebpAvif && isWebpOrAvif('', currentTarget.url);
      overlayBadge.textContent = willConvert
        ? `Convirtiendo a PNG... · ${dims}`
        : `Preparando... · ${dims}`;
    } else {
      const guessed = (extToMime(currentTarget.url) || 'image').replace('image/', '').toUpperCase();
      overlayBadge.textContent = `${guessed} · ${dims} · ${hint}`;
    }
  }

  function positionOverlayForTarget(target) {
    ensureOverlay();
    const { rect } = target;

    overlayHost.style.display = 'block';
    overlayBox.style.display = 'block';
    overlayBadge.style.display = 'block';

    const top = Math.max(0, rect.top);
    const left = Math.max(0, rect.left);
    const width = Math.min(window.innerWidth - left, rect.width);
    const height = Math.min(window.innerHeight - top, rect.height);

    for (const el of [overlayBox, overlayProxy]) {
      el.style.top = `${top}px`;
      el.style.left = `${left}px`;
      el.style.width = `${width}px`;
      el.style.height = `${height}px`;
    }

    const badgeTop = top >= 30 ? top - 28 : Math.min(window.innerHeight - 28, top + 6);
    const badgeLeft = Math.min(window.innerWidth - 270, Math.max(6, left));
    overlayBadge.style.top = `${badgeTop}px`;
    overlayBadge.style.left = `${badgeLeft}px`;
  }

  function updateAltTarget(x, y) {
    if (isDragging) return;
    if (!altHeld || !isActiveForSite() || !settings.altPierceMode) {
      hideAltOverlay();
      return;
    }

    const target = findImageAtPoint(x, y);
    if (!target) {
      hideAltOverlay();
      return;
    }

    const sameElement = currentTarget && currentTarget.element === target.element && currentTarget.url === target.url;
    currentTarget = target;
    positionOverlayForTarget(target);

    if (!sameElement) {
      currentTargetBlobUrl = null;
      currentTargetBlob = null;

      if (target.url) {
        const entry = prefetchImage(target.url);
        if (overlayProxy) {
          overlayProxy.src =
            entry && entry.status === 'ready' && entry.converted && entry.dragUrl
              ? entry.dragUrl
              : target.url;
        }
      } else if (target.kind === 'canvas') {
        if (overlayProxy) overlayProxy.removeAttribute('src');
        prepareCanvasTarget(target);
      } else if (target.kind === 'svg') {
        if (overlayProxy) overlayProxy.removeAttribute('src');
        prepareSvgTarget(target);
      }
    }

    refreshBadgeForCurrentTarget();
  }

  document.addEventListener(
    'mousemove',
    (e) => {
      lastMouseX = e.clientX;
      lastMouseY = e.clientY;
      if (isDragging || !altHeld || !isActiveForSite() || !settings.altPierceMode) return;
      if (rafPending) return;
      rafPending = true;
      requestAnimationFrame(() => {
        rafPending = false;
        updateAltTarget(lastMouseX, lastMouseY);
      });
    },
    { capture: true, passive: true }
  );

  window.addEventListener(
    'keydown',
    (e) => {
      const configured = settings.shelfShortcut || 'Ctrl+Alt+D';
      const isConfiguredShortcut = matchesShortcutEvent(e, configured);
      const isKeyD = e.code === 'KeyD' || (e.key && e.key.toLowerCase() === 'd');
      const isAltShiftD =
        configured === 'Ctrl+Alt+D' &&
        e.altKey &&
        e.shiftKey &&
        !e.ctrlKey &&
        !e.metaKey &&
        isKeyD;
      if ((isConfiguredShortcut || isAltShiftD) && !e.repeat) {
        e.preventDefault();
        e.stopPropagation();
        altHeld = false;
        didUseAlt = false;
        hideAltOverlay();
        sendMessageAsync({ type: 'TOGGLE_SHELF' }).then((res) => {
          if (!res) {
            showToast('Recarga esta pestaña para activar el atajo de DragImage', true);
          } else if (!res.ok) {
            showToast('Conecta el Asistente nativo desde el popup de DragImage', true);
          }
        });
        return;
      }

      if (e.key !== 'Alt' || altHeld || isDragging) return;
      if (!isActiveForSite() || !settings.altPierceMode) return;
      altHeld = true;
      didUseAlt = false;
      updateAltTarget(lastMouseX, lastMouseY);
      if (currentTarget) {
        didUseAlt = true;
      }
    },
    true
  );

  window.addEventListener(
    'keyup',
    (e) => {
      if (e.key !== 'Alt') return;
      if (didUseAlt) {
        e.preventDefault();
      }
      altHeld = false;
      if (isDragging) {
        if (overlayBox) overlayBox.style.display = 'none';
        if (overlayBadge) overlayBadge.style.display = 'none';
        return;
      }
      didUseAlt = false;
      hideAltOverlay();
    },
    true
  );

  window.addEventListener('blur', () => {
    altHeld = false;
    if (isDragging) {
      if (overlayBox) overlayBox.style.display = 'none';
      if (overlayBadge) overlayBadge.style.display = 'none';
      return;
    }
    didUseAlt = false;
    hideAltOverlay();
  });
})();
