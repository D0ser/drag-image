importScripts('utils.js');

const {
  DEFAULT_SETTINGS,
  normalizeBgMode,
  normalizeEnhanceMode,
  normalizeWatermarkMode,
  normalizeOutputFormat,
  normalizeThemeMode,
  parseShortcut,
  detectImageTypeFromBytes,
  extToMime,
  buildSafeFilename,
  uint8ArrayToBase64,
  SHELF_MENU_SEND,
  SHELF_MENU_EDIT
} = globalThis.DragImageUtils;

const MAX_IMAGE_BYTES = 25 * 1024 * 1024; // 25 MB
const NATIVE_HOST_NAME = 'com.dragimage.helper';

let nativePort = null;
let nativeReqSeq = 0;
const pendingNativeRequests = new Map();

function setupContextMenus() {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: SHELF_MENU_SEND,
      title: 'Enviar al estante flotante DragImage',
      contexts: ['image']
    });
    chrome.contextMenus.create({
      id: SHELF_MENU_EDIT,
      title: 'Editar en DragImage…',
      contexts: ['image']
    });
  });
}

chrome.runtime.onInstalled.addListener(() => {
  chrome.storage.sync.get(null, (existing) => {
    const toSet = {};
    for (const [key, val] of Object.entries(DEFAULT_SETTINGS)) {
      if (existing[key] === undefined) {
        toSet[key] = val;
      }
    }
    if (Object.keys(toSet).length > 0) {
      chrome.storage.sync.set(toSet);
    }
  });
  setupContextMenus();
  warmNativePort();
});

chrome.runtime.onStartup.addListener(() => {
  setupContextMenus();
  warmNativePort();
});

function getSettingsAsync() {
  return new Promise((resolve) => {
    chrome.storage.sync.get(DEFAULT_SETTINGS, (stored) => {
      resolve({ ...DEFAULT_SETTINGS, ...(stored || {}) });
    });
  });
}

function notifyTabToast(tabId, text, isError = false) {
  if (!tabId) return;
  chrome.tabs.sendMessage(tabId, { type: 'SHOW_TOAST', text, isError }, () => {
    void chrome.runtime.lastError;
  });
}

function rejectAllPending(reason) {
  for (const [id, entry] of pendingNativeRequests.entries()) {
    clearTimeout(entry.timer);
    entry.reject(new Error(reason));
    pendingNativeRequests.delete(id);
  }
}

function ensureNativePort() {
  if (nativePort) {
    return nativePort;
  }

  const port = chrome.runtime.connectNative(NATIVE_HOST_NAME);
  port.onMessage.addListener((msg) => {
    if (!msg) return;
    if (!msg.id) {
      if (msg.type === 'BG_MODE_CHANGED') {
        const bgMode = normalizeBgMode(msg.bgMode);
        chrome.storage.sync.set({ bgMode });
      } else if (msg.type === 'ENHANCE_MODE_CHANGED') {
        const enhanceMode = normalizeEnhanceMode(msg.enhanceMode);
        chrome.storage.sync.set({ enhanceMode });
      } else if (msg.type === 'WATERMARK_MODE_CHANGED') {
        chrome.storage.sync.set({ watermarkMode: normalizeWatermarkMode(msg.watermarkMode) });
      } else if (msg.type === 'OUTPUT_FORMAT_CHANGED') {
        chrome.storage.sync.set({ outputFormat: normalizeOutputFormat(msg.outputFormat) });
      }
      return;
    }
    const pending = pendingNativeRequests.get(msg.id);
    if (!pending) return;
    clearTimeout(pending.timer);
    pendingNativeRequests.delete(msg.id);
    pending.resolve(msg);
  });

  port.onDisconnect.addListener(() => {
    const errMsg =
      (chrome.runtime.lastError && chrome.runtime.lastError.message) ||
      'El asistente nativo se desconectó';
    if (nativePort === port) {
      nativePort = null;
    }
    rejectAllPending(errMsg);
  });

  nativePort = port;
  getSettingsAsync()
    .then((settings) => {
      if (nativePort === port) {
        try {
          const parsedShortcut =
            parseShortcut(settings.shelfShortcut) || parseShortcut('Ctrl+Alt+D');
          port.postMessage({ type: 'SET_BG_MODE', bgMode: normalizeBgMode(settings.bgMode) });
          port.postMessage({ type: 'SET_ENHANCE_MODE', enhanceMode: normalizeEnhanceMode(settings.enhanceMode) });
          port.postMessage({ type: 'SET_WATERMARK_MODE', watermarkMode: normalizeWatermarkMode(settings.watermarkMode) });
          port.postMessage({ type: 'SET_OUTPUT_FORMAT', outputFormat: normalizeOutputFormat(settings.outputFormat) });
          port.postMessage({ type: 'SET_THEME', themeMode: normalizeThemeMode(settings.themeMode) });
          if (parsedShortcut) {
            port.postMessage({
              type: 'SET_HOTKEY',
              shortcut: parsedShortcut.label,
              mods: parsedShortcut.mods,
              vk: parsedShortcut.vk
            });
          }
        } catch (_) {
          // Ignore if port disconnected before sync
        }
      }
    })
    .catch(() => {});
  return port;
}

function warmNativePort() {
  try {
    ensureNativePort();
  } catch (_) {
    // Native host not installed yet; popup handles setup
  }
}

function sendNativeRequest(payload, timeoutMs = 10000) {
  return new Promise((resolve, reject) => {
    let port;
    try {
      port = ensureNativePort();
    } catch (err) {
      reject(err);
      return;
    }

    const id = `req_${++nativeReqSeq}_${Date.now()}`;
    const timer = setTimeout(() => {
      pendingNativeRequests.delete(id);
      reject(new Error('Tiempo de espera agotado esperando al asistente nativo'));
    }, timeoutMs);

    pendingNativeRequests.set(id, { resolve, reject, timer });

    try {
      port.postMessage({ ...payload, id });
    } catch (err) {
      clearTimeout(timer);
      pendingNativeRequests.delete(id);
      nativePort = null;
      reject(err);
    }
  });
}

let lastShelfToggleAt = 0;

function requestToggleShelf(x, y) {
  const now = Date.now();
  if (now - lastShelfToggleAt < 250) {
    return Promise.resolve({ ok: true, debounced: true });
  }
  lastShelfToggleAt = now;
  return sendNativeRequest({ type: 'TOGGLE_SHELF', x, y }, 3000);
}

chrome.commands.onCommand.addListener((command) => {
  if (command !== 'toggle-shelf') return;
  requestToggleShelf().catch(() => {});
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  if (!info || !info.srcUrl || (info.menuItemId !== SHELF_MENU_SEND && info.menuItemId !== SHELF_MENU_EDIT)) return;
  const settings = await getSettingsAsync();
  const tabId = tab && tab.id ? tab.id : null;
  const bgMode = normalizeBgMode(settings.bgMode);
  const enhanceMode = normalizeEnhanceMode(settings.enhanceMode);
  const watermarkMode = normalizeWatermarkMode(settings.watermarkMode);
  const outputFormat = normalizeOutputFormat(settings.outputFormat);

  try {
    const result = await handleSendToShelf({
      url: info.srcUrl,
      convertWebpAvif: settings.convertWebpAvif,
      bgMode,
      enhanceMode,
      watermarkMode,
      outputFormat,
      showShelf: true,
      openEditor: info.menuItemId === SHELF_MENU_EDIT
    });
    notifyTabToast(
      tabId,
      result && result.processing
        ? '✓ Enviada al estante (procesando con IA...)'
        : '✓ Imagen enviada al estante flotante'
    );
  } catch (_) {
    notifyTabToast(tabId, 'Conecta el Asistente nativo desde el popup de DragImage', true);
  }
});

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (!message || !message.type) {
    return false;
  }

  if (message.type === 'NATIVE_STATUS') {
    sendNativeRequest({ type: 'PING', forceCheck: Boolean(message.forceCheck) }, 5000)
      .then((res) => {
        sendResponse({
          connected: Boolean(res && res.ok),
          version: res && res.version ? res.version : null,
          bgMode: res && res.bgMode ? normalizeBgMode(res.bgMode) : 'original',
          enhanceMode: res && res.enhanceMode ? normalizeEnhanceMode(res.enhanceMode) : 'off',
          watermarkMode: normalizeWatermarkMode(res && res.watermarkMode),
          outputFormat: normalizeOutputFormat(res && res.outputFormat),
          pythonInstalled: res && typeof res.pythonInstalled === 'boolean' ? res.pythonInstalled : Boolean(res && res.bgAvailable),
          bgAvailable: Boolean(res && res.bgAvailable),
          hotKeyRegistered: Boolean(res && res.hotKeyRegistered),
          shortcut: res && res.shortcut ? res.shortcut : 'Ctrl+Alt+D',
          themeMode: res && res.themeMode ? normalizeThemeMode(res.themeMode) : 'auto',
          effectiveTheme: res && res.effectiveTheme ? res.effectiveTheme : 'dark'
        });
      })
      .catch((err) => {
        sendResponse({
          connected: false,
          error: err && err.message ? err.message : String(err)
        });
      });
    return true;
  }

  if (message.type === 'INSTALL_AI_DEPS') {
    sendNativeRequest({ type: 'INSTALL_AI_DEPS' }, 5000)
      .then((res) => sendResponse(res || { ok: true }))
      .catch((err) =>
        sendResponse({
          ok: false,
          nativeUnavailable: true,
          error: err && err.message ? err.message : String(err)
        })
      );
    return true;
  }

  if (message.type === 'SET_BG_MODE') {
    const bgMode = normalizeBgMode(message.bgMode);
    sendNativeRequest({ type: 'SET_BG_MODE', bgMode }, 3000)
      .then((res) => sendResponse(res || { ok: true, bgMode }))
      .catch((err) =>
        sendResponse({
          ok: false,
          nativeUnavailable: true,
          error: err && err.message ? err.message : String(err)
        })
      );
    return true;
  }

  if (message.type === 'SET_ENHANCE_MODE') {
    const enhanceMode = normalizeEnhanceMode(message.enhanceMode);
    sendNativeRequest({ type: 'SET_ENHANCE_MODE', enhanceMode }, 3000)
      .then((res) => sendResponse(res || { ok: true, enhanceMode }))
      .catch((err) =>
        sendResponse({
          ok: false,
          nativeUnavailable: true,
          error: err && err.message ? err.message : String(err)
        })
      );
    return true;
  }

  if (message.type === 'SET_WATERMARK_MODE') {
    const watermarkMode = normalizeWatermarkMode(message.watermarkMode);
    sendNativeRequest({ type: 'SET_WATERMARK_MODE', watermarkMode }, 3000)
      .then((res) => sendResponse(res || { ok: true, watermarkMode }))
      .catch((err) =>
        sendResponse({
          ok: false,
          nativeUnavailable: true,
          error: err && err.message ? err.message : String(err)
        })
      );
    return true;
  }

  if (message.type === 'SET_OUTPUT_FORMAT') {
    const outputFormat = normalizeOutputFormat(message.outputFormat);
    sendNativeRequest({ type: 'SET_OUTPUT_FORMAT', outputFormat }, 3000)
      .then((res) => sendResponse(res || { ok: true, outputFormat }))
      .catch((err) =>
        sendResponse({
          ok: false,
          nativeUnavailable: true,
          error: err && err.message ? err.message : String(err)
        })
      );
    return true;
  }

  if (message.type === 'SET_THEME') {
    const themeMode = normalizeThemeMode(message.themeMode);
    sendNativeRequest({ type: 'SET_THEME', themeMode }, 3000)
      .then((res) => sendResponse(res || { ok: true, themeMode }))
      .catch((err) =>
        sendResponse({
          ok: false,
          nativeUnavailable: true,
          error: err && err.message ? err.message : String(err)
        })
      );
    return true;
  }

  if (message.type === 'SET_HOTKEY') {
    const parsed = parseShortcut(message.shortcut);
    if (!parsed) {
      sendResponse({ ok: false, error: 'Atajo inválido' });
      return false;
    }
    sendNativeRequest(
      { type: 'SET_HOTKEY', shortcut: parsed.label, mods: parsed.mods, vk: parsed.vk },
      3000
    )
      .then((res) => sendResponse(res || { ok: true, shortcut: parsed.label, registered: true }))
      .catch((err) =>
        sendResponse({
          ok: false,
          nativeUnavailable: true,
          error: err && err.message ? err.message : String(err)
        })
      );
    return true;
  }

  if (message.type === 'TOGGLE_SHELF') {
    requestToggleShelf(message.x, message.y)
      .then((res) => sendResponse(res || { ok: true }))
      .catch((err) =>
        sendResponse({
          ok: false,
          nativeUnavailable: true,
          error: err && err.message ? err.message : String(err)
        })
      );
    return true;
  }

  if (message.type === 'SHOW_SHELF') {
    sendNativeRequest(
      {
        type: 'SHOW_SHELF',
        x: message.x,
        y: message.y
      },
      3000
    )
      .then((res) => sendResponse(res || { ok: true }))
      .catch((err) =>
        sendResponse({
          ok: false,
          nativeUnavailable: true,
          error: err && err.message ? err.message : String(err)
        })
      );
    return true;
  }

  if (message.type === 'FETCH_IMAGE') {
    handleFetchImage(message.url, Boolean(message.convertWebpAvif))
      .then(sendResponse)
      .catch((err) => {
        sendResponse({ ok: false, error: err && err.message ? err.message : String(err) });
      });
    return true;
  }

  if (message.type === 'SEND_TO_SHELF') {
    handleSendToShelf(message)
      .then(sendResponse)
      .catch((err) => {
        sendResponse({
          ok: false,
          nativeUnavailable: Boolean(err && err.nativeUnavailable),
          error: err && err.message ? err.message : String(err)
        });
      });
    return true;
  }

  return false;
});

async function handleSendToShelf(params) {
  const settings = await getSettingsAsync();
  const bgMode = params.bgMode
    ? normalizeBgMode(params.bgMode)
    : normalizeBgMode(settings.bgMode);
  const enhanceMode = params.enhanceMode
    ? normalizeEnhanceMode(params.enhanceMode)
    : normalizeEnhanceMode(settings.enhanceMode);
  const watermarkMode = params.watermarkMode
    ? normalizeWatermarkMode(params.watermarkMode)
    : normalizeWatermarkMode(settings.watermarkMode);
  const outputFormat = params.outputFormat
    ? normalizeOutputFormat(params.outputFormat)
    : normalizeOutputFormat(settings.outputFormat);
  let filename = params.filename || 'imagen.png';
  let base64 = params.base64 || '';
  let mime = 'image/png';
  let width = 0;
  let height = 0;
  let converted = false;

  if (!base64 && params.url) {
    const fetched = await handleFetchImage(params.url, Boolean(params.convertWebpAvif));
    filename = fetched.filename;
    base64 = fetched.base64;
    mime = fetched.mime;
    width = fetched.width;
    height = fetched.height;
    converted = fetched.converted;
  }

  let staged;
  try {
    staged = await sendNativeRequest(
      {
        type: 'STAGE_FILE',
        filename,
        base64,
        bgMode,
        enhanceMode,
        watermarkMode,
        outputFormat,
        addToShelf: true,
        showShelf: params.showShelf !== false,
        x: params.x,
        y: params.y,
        ...(params.openEditor === true ? { openEditor: true } : {})
      },
      10000
    );
  } catch (err) {
    const wrapped = new Error(err && err.message ? err.message : String(err));
    wrapped.nativeUnavailable = true;
    throw wrapped;
  }

  if (!staged || !staged.ok || !staged.path) {
    throw new Error((staged && staged.error) || 'No se pudo agregar al estante');
  }

  return {
    ok: true,
    path: staged.path,
    mime,
    filename,
    width,
    height,
    converted,
    bgMode: staged.bgMode ? normalizeBgMode(staged.bgMode) : bgMode,
    enhanceMode: staged.enhanceMode ? normalizeEnhanceMode(staged.enhanceMode) : enhanceMode,
    watermarkMode: staged.watermarkMode ? normalizeWatermarkMode(staged.watermarkMode) : watermarkMode,
    outputFormat: staged.outputFormat ? normalizeOutputFormat(staged.outputFormat) : outputFormat,
    processing: Boolean(staged.processing)
  };
}

/**
 * Fetch an image URL (bypassing page CORS via host_permissions), verify it is an image,
 * optionally convert WebP/AVIF to PNG via OffscreenCanvas, and return base64 payload.
 */
async function handleFetchImage(url, convertWebpAvif) {
  if (!url || typeof url !== 'string') {
    throw new Error('URL inválida');
  }

  let parsed;
  try {
    parsed = new URL(url);
  } catch (_) {
    throw new Error('Formato de URL inválido');
  }

  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:' && parsed.protocol !== 'data:') {
    throw new Error(`Protocolo no soportado: ${parsed.protocol}`);
  }

  const response = await fetch(url, {
    credentials: 'include',
    cache: 'force-cache'
  });

  if (!response.ok) {
    throw new Error(`HTTP ${response.status} al descargar imagen`);
  }

  const contentLengthHeader = response.headers.get('content-length');
  if (contentLengthHeader) {
    const declaredSize = Number(contentLengthHeader);
    if (Number.isFinite(declaredSize) && declaredSize > MAX_IMAGE_BYTES) {
      throw new Error('La imagen supera el límite de 25 MB');
    }
  }

  const buffer = await response.arrayBuffer();
  if (buffer.byteLength === 0) {
    throw new Error('La respuesta está vacía');
  }
  if (buffer.byteLength > MAX_IMAGE_BYTES) {
    throw new Error('La imagen supera el límite de 25 MB');
  }

  let bytes = new Uint8Array(buffer);
  const headerMime = (response.headers.get('content-type') || '').split(';')[0].trim().toLowerCase();
  const magicMime = detectImageTypeFromBytes(bytes);
  const urlMime = extToMime(url);

  let mime = magicMime || (headerMime.startsWith('image/') ? headerMime : null) || urlMime;
  if (!mime || !mime.startsWith('image/')) {
    throw new Error('El recurso no parece ser una imagen válida');
  }

  let converted = false;
  let width = 0;
  let height = 0;

  if (convertWebpAvif && (mime === 'image/webp' || mime === 'image/avif')) {
    const pngResult = await convertRasterToPng(bytes, mime);
    bytes = pngResult.bytes;
    width = pngResult.width;
    height = pngResult.height;
    mime = 'image/png';
    converted = true;
  }

  const filename = buildSafeFilename(url, mime);

  return {
    ok: true,
    mime,
    filename,
    base64: uint8ArrayToBase64(bytes),
    width,
    height,
    converted
  };
}

/**
 * Decode WebP/AVIF bytes via createImageBitmap and re-encode as lossless PNG using OffscreenCanvas.
 */
async function convertRasterToPng(bytes, sourceMime) {
  const sourceBlob = new Blob([bytes], { type: sourceMime });
  const bitmap = await createImageBitmap(sourceBlob);
  try {
    const width = bitmap.width;
    const height = bitmap.height;
    const canvas = new OffscreenCanvas(width, height);
    const ctx = canvas.getContext('2d');
    if (!ctx) {
      throw new Error('No se pudo inicializar el contexto 2D de OffscreenCanvas');
    }
    ctx.drawImage(bitmap, 0, 0);
    const pngBlob = await canvas.convertToBlob({ type: 'image/png' });
    const pngBuffer = await pngBlob.arrayBuffer();
    return {
      bytes: new Uint8Array(pngBuffer),
      width,
      height
    };
  } finally {
    bitmap.close();
  }
}
