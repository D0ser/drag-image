(function () {
  'use strict';

  const { DEFAULT_SETTINGS } = globalThis.DragImageUtils;

  const toggleEnabled = document.getElementById('toggle-enabled');
  const toggleConvert = document.getElementById('toggle-convert');
  const toggleUnlock = document.getElementById('toggle-unlock');
  const toggleAlt = document.getElementById('toggle-alt');
  const controlsEl = document.getElementById('controls');
  const siteRow = document.getElementById('site-row');
  const siteHostnameEl = document.getElementById('site-hostname');
  const btnToggleSite = document.getElementById('btn-toggle-site');

  const nativePill = document.getElementById('native-pill');
  const nativeConnectedActions = document.getElementById('native-connected-actions');
  const btnOpenShelf = document.getElementById('btn-open-shelf');
  const nativeSetup = document.getElementById('native-setup');
  const extIdEl = document.getElementById('ext-id');
  const btnCopyId = document.getElementById('btn-copy-id');
  const btnCopyInstall = document.getElementById('btn-copy-install');
  const btnRecheckNative = document.getElementById('btn-recheck-native');
  const installFeedback = document.getElementById('install-feedback');

  let currentSettings = { ...DEFAULT_SETTINGS };
  let activeHost = null;

  function render() {
    toggleEnabled.checked = Boolean(currentSettings.enabled);
    toggleConvert.checked = Boolean(currentSettings.convertWebpAvif);
    toggleUnlock.checked = Boolean(currentSettings.unlockNormalDrag);
    toggleAlt.checked = Boolean(currentSettings.altPierceMode);

    controlsEl.classList.toggle('disabled', !currentSettings.enabled);

    if (activeHost) {
      siteRow.classList.remove('hidden');
      siteHostnameEl.textContent = activeHost;
      const isDisabledHere =
        Array.isArray(currentSettings.disabledHosts) &&
        currentSettings.disabledHosts.includes(activeHost);
      btnToggleSite.textContent = isDisabledHere ? 'Activar aquí' : 'Desactivar aquí';
      btnToggleSite.classList.toggle('is-disabled', isDisabledHere);
    } else {
      siteRow.classList.add('hidden');
    }
  }

  function checkNativeStatus() {
    nativePill.textContent = 'Comprobando';
    nativePill.className = 'status-pill checking';

    chrome.runtime.sendMessage({ type: 'NATIVE_STATUS' }, (res) => {
      if (chrome.runtime.lastError || !res || !res.connected) {
        nativePill.textContent = 'Sin vincular';
        nativePill.className = 'status-pill disconnected';
        extIdEl.textContent = chrome.runtime.id;
        nativeConnectedActions.classList.add('hidden');
        nativeSetup.classList.remove('hidden');
        return;
      }

      nativePill.textContent = 'Conectado';
      nativePill.className = 'status-pill connected';
      nativeSetup.classList.add('hidden');
      nativeConnectedActions.classList.remove('hidden');
    });
  }

  function saveSetting(partial) {
    currentSettings = { ...currentSettings, ...partial };
    render();
    chrome.storage.sync.set(partial);
  }

  chrome.storage.sync.get(DEFAULT_SETTINGS, (stored) => {
    currentSettings = { ...DEFAULT_SETTINGS, ...stored };
    render();
  });

  chrome.tabs.query({ active: true, currentWindow: true }, (tabs) => {
    const tab = tabs && tabs[0];
    if (!tab || !tab.url) return;
    try {
      const parsed = new URL(tab.url);
      if (parsed.protocol === 'http:' || parsed.protocol === 'https:') {
        activeHost = parsed.hostname;
        render();
      }
    } catch (_) {
      // Ignore non-standard URLs like chrome://
    }
  });

  toggleEnabled.addEventListener('change', () => {
    saveSetting({ enabled: toggleEnabled.checked });
  });

  toggleConvert.addEventListener('change', () => {
    saveSetting({ convertWebpAvif: toggleConvert.checked });
  });

  toggleUnlock.addEventListener('change', () => {
    saveSetting({ unlockNormalDrag: toggleUnlock.checked });
  });

  toggleAlt.addEventListener('change', () => {
    saveSetting({ altPierceMode: toggleAlt.checked });
  });

  btnToggleSite.addEventListener('click', () => {
    if (!activeHost) return;
    const list = Array.isArray(currentSettings.disabledHosts)
      ? [...currentSettings.disabledHosts]
      : [];
    const idx = list.indexOf(activeHost);
    if (idx === -1) {
      list.push(activeHost);
    } else {
      list.splice(idx, 1);
    }
    saveSetting({ disabledHosts: list });
  });

  btnCopyId.addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText(chrome.runtime.id);
      installFeedback.textContent = 'ID copiado. Ejecuta install.bat en la carpeta de DragImage y pega el ID.';
    } catch (_) {
      installFeedback.textContent = `ID: ${chrome.runtime.id}`;
    }
  });

  btnCopyInstall.addEventListener('click', async () => {
    const cmd = `powershell -ExecutionPolicy Bypass -File ".\\native-host\\install-helper.ps1" -ExtensionId "${chrome.runtime.id}"`;
    try {
      await navigator.clipboard.writeText(cmd);
      installFeedback.textContent = 'Comando copiado. Ejecútalo dentro de la carpeta del proyecto en PowerShell.';
    } catch (_) {
      installFeedback.textContent = cmd;
    }
  });

  btnRecheckNative.addEventListener('click', () => {
    checkNativeStatus();
  });

  btnOpenShelf.addEventListener('click', () => {
    chrome.runtime.sendMessage({ type: 'TOGGLE_SHELF' }, () => {
      void chrome.runtime.lastError;
    });
  });

  checkNativeStatus();
})();
