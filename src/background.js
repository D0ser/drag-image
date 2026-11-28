importScripts('utils.js');

const {
  DEFAULT_SETTINGS,
  detectImageTypeFromBytes,
  extToMime,
  buildSafeFilename,
  uint8ArrayToBase64
} = globalThis.DragImageUtils;

const MAX_IMAGE_BYTES = 25 * 1024 * 1024; // 25 MB
const NATIVE_HOST_NAME = 'com.dragimage.helper';

let nativePort = null;
let nativeReqSeq = 0;
const pendingNativeRequests = new Map();

function setupContextMenus() {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: 'dragimage-send-shelf',
      title: 'Enviar al estante flotante DragImage',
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
});

chrome.runtime.onStartup.addListener(() => {
  setupContextMenus();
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
    if (!msg || !msg.id) return;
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
  return port;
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

chrome.commands.onCommand.addListener((command) => {
  if (command !== 'toggle-shelf') return;
  sendNativeRequest({ type: 'TOGGLE_SHELF' }, 3000).catch(() => {});
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  if (!info || !info.srcUrl || info.menuItemId !== 'dragimage-send-shelf') return;
  const settings = await getSettingsAsync();
  const tabId = tab && tab.id ? tab.id : null;

  try {
    await handleSendToShelf({
      url: info.srcUrl,
      convertWebpAvif: settings.convertWebpAvif,
      showShelf: true
    });
    notifyTabToast(tabId, '✓ Imagen enviada al estante flotante');
  } catch (_) {
    notifyTabToast(tabId, 'Conecta el Asistente nativo desde el popup de DragImage', true);
  }
});

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (!message || !message.type) {
    return false;
  }

  if (message.type === 'NATIVE_STATUS') {
    sendNativeRequest({ type: 'PING' }, 3000)
      .then((res) => {
        sendResponse({
          connected: Boolean(res && res.ok),
          version: res && res.version ? res.version : null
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

  if (message.type === 'SHOW_SHELF' || message.type === 'TOGGLE_SHELF') {
    sendNativeRequest(
      {
        type: message.type,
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
        addToShelf: true,
        showShelf: params.showShelf !== false,
        x: params.x,
        y: params.y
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
    converted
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
