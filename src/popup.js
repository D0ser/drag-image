(function () {
  'use strict';

  const {
    DEFAULT_SETTINGS,
    normalizeBgMode,
    normalizeEnhanceMode,
    normalizeWatermarkMode,
    normalizeOutputFormat,
    normalizeThemeMode,
    parseShortcut,
    formatShortcutFromEvent,
    getShortcutConflictWarning,
    displayShortcut,
    getPlatformInstallInfo
  } = globalThis.DragImageUtils;

  const toggleEnabled = document.getElementById('toggle-enabled');
  const toggleConvert = document.getElementById('toggle-convert');
  const toggleUnlock = document.getElementById('toggle-unlock');
  const toggleAlt = document.getElementById('toggle-alt');
  const bgModeButtons = Array.from(document.querySelectorAll('#bg-mode-control .segment-btn'));
  const enhanceModeButtons = Array.from(document.querySelectorAll('#enhance-mode-control .segment-btn'));
  const watermarkModeButtons = Array.from(document.querySelectorAll('#watermark-mode-control .segment-btn'));
  const outputFormatButtons = Array.from(document.querySelectorAll('#output-format-control .segment-btn'));
  const themeModeButtons = Array.from(document.querySelectorAll('#theme-mode-control .segment-btn'));
  const bgModeHint = document.getElementById('bg-mode-hint');
  const controlsEl = document.getElementById('controls');
  const siteRow = document.getElementById('site-row');
  const siteHostnameEl = document.getElementById('site-hostname');
  const btnToggleSite = document.getElementById('btn-toggle-site');

  const nativeTitleEl = document.getElementById('native-title');
  const nativePill = document.getElementById('native-pill');
  const nativeConnectedActions = document.getElementById('native-connected-actions');
  const btnOpenShelf = document.getElementById('btn-open-shelf');
  const aiSetupBox = document.getElementById('ai-setup-box');
  const aiSetupText = document.getElementById('ai-setup-text');
  const btnInstallAi = document.getElementById('btn-install-ai');
  const btnRecordShortcut = document.getElementById('btn-record-shortcut');
  const btnResetShortcut = document.getElementById('btn-reset-shortcut');
  const shortcutHintEl = document.getElementById('shortcut-hint');
  const nativeSetup = document.getElementById('native-setup');
  const extIdEl = document.getElementById('ext-id');
  const btnCopyId = document.getElementById('btn-copy-id');
  const btnCopyInstall = document.getElementById('btn-copy-install');
  const btnRecheckNative = document.getElementById('btn-recheck-native');
  const installFeedback = document.getElementById('install-feedback');

  let currentSettings = { ...DEFAULT_SETTINGS };
  let activeHost = null;
  let nativeConnected = false;
  let pythonInstalled = true;
  let bgAvailable = true;
  let aiInstallLaunched = false;
  let currentOs = 'win';
  let recordingShortcut = false;
  let osHotKeyConflict = false;
  const lightMedia = window.matchMedia('(prefers-color-scheme: light)');

  function renderPlatformInfo() {
    const info = getPlatformInstallInfo(currentOs, chrome.runtime.id);
    document.querySelectorAll('kbd').forEach((el) => {
      el.dataset.key = el.dataset.key || el.textContent;
      el.textContent = displayShortcut(el.dataset.key, currentOs);
    });
    if (btnResetShortcut) {
      btnResetShortcut.title = `Restaurar ${displayShortcut('Ctrl+Alt+D', currentOs)}`;
    }
    renderShortcutState();
    if (nativeTitleEl) {
      nativeTitleEl.textContent = info.title;
    }
    if (btnCopyInstall) {
      btnCopyInstall.textContent = info.buttonLabel;
    }
    if (installFeedback && !installFeedback.dataset.copied) {
      installFeedback.textContent = info.hintText;
    }
  }

  function applyPopupTheme() {
    const mode = normalizeThemeMode(currentSettings.themeMode);
    const effective = mode === 'auto' ? (lightMedia.matches ? 'light' : 'dark') : mode;
    document.documentElement.dataset.theme = effective;
  }

  function renderShortcutState() {
    const parsed = parseShortcut(currentSettings.shelfShortcut) || parseShortcut('Ctrl+Alt+D');
    const label = displayShortcut(parsed ? parsed.label : 'Ctrl+Alt+D', currentOs);
    const k = (l) => displayShortcut(l, currentOs);

    if (btnRecordShortcut) {
      btnRecordShortcut.classList.toggle('recording', recordingShortcut);
      btnRecordShortcut.textContent = recordingShortcut ? 'Presiona teclas...' : label;
    }
    if (btnOpenShelf) {
      btnOpenShelf.textContent = `Abrir / cerrar estante (${label})`;
    }
    if (shortcutHintEl) {
      const browserWarn = getShortcutConflictWarning(parsed && parsed.label);
      if (osHotKeyConflict) {
        shortcutHintEl.textContent =
          `Otro programa ya ocupa ${label} en el sistema. Aún funciona dentro de Chrome o elige otra combinación.`;
        shortcutHintEl.className = 'shortcut-hint warning';
      } else if (browserWarn) {
        shortcutHintEl.textContent = `${browserWarn} Mejor usa ${k('Ctrl+Alt')}+... o ${k('Alt+Shift')}+...`;
        shortcutHintEl.className = 'shortcut-hint warning';
      } else {
        shortcutHintEl.textContent = `Atajo ${label} activo para abrir y cerrar el estante.`;
        shortcutHintEl.className = 'shortcut-hint ok';
      }
    }
  }

  function render() {
    toggleEnabled.checked = Boolean(currentSettings.enabled);
    toggleConvert.checked = Boolean(currentSettings.convertWebpAvif);
    toggleUnlock.checked = Boolean(currentSettings.unlockNormalDrag);
    toggleAlt.checked = Boolean(currentSettings.altPierceMode);
    applyPopupTheme();

    const activeBgMode = normalizeBgMode(currentSettings.bgMode);
    for (const btn of bgModeButtons) {
      const isSelected = btn.dataset.bgMode === activeBgMode;
      btn.classList.toggle('active', isSelected);
      btn.setAttribute('aria-checked', isSelected ? 'true' : 'false');
    }

    const activeEnhanceMode = normalizeEnhanceMode(currentSettings.enhanceMode);
    for (const btn of enhanceModeButtons) {
      const isSelected = btn.dataset.enhanceMode === activeEnhanceMode;
      btn.classList.toggle('active', isSelected);
      btn.setAttribute('aria-checked', isSelected ? 'true' : 'false');
    }

    const activeWatermarkMode = normalizeWatermarkMode(currentSettings.watermarkMode);
    for (const btn of watermarkModeButtons) {
      const isSelected = btn.dataset.watermarkMode === activeWatermarkMode;
      btn.classList.toggle('active', isSelected);
      btn.setAttribute('aria-checked', isSelected ? 'true' : 'false');
    }

    const activeOutputFormat = normalizeOutputFormat(currentSettings.outputFormat);
    for (const btn of outputFormatButtons) {
      const isSelected = btn.dataset.outputFormat === activeOutputFormat;
      btn.classList.toggle('active', isSelected);
      btn.setAttribute('aria-checked', isSelected ? 'true' : 'false');
    }

    const activeThemeMode = normalizeThemeMode(currentSettings.themeMode);
    for (const btn of themeModeButtons) {
      const isSelected = btn.dataset.themeMode === activeThemeMode;
      btn.classList.toggle('active', isSelected);
      btn.setAttribute('aria-checked', isSelected ? 'true' : 'false');
    }

    renderShortcutState();

    if (!bgAvailable && (activeBgMode !== 'original' || activeEnhanceMode !== 'off' || activeWatermarkMode !== 'off' || activeOutputFormat !== 'png')) {
      bgModeHint.textContent = pythonInstalled
        ? 'Faltan librerías IA; instala con el botón inferior o usará Original.'
        : 'No se detectó Python; instala Python + IA con el botón inferior.';
      bgModeHint.classList.remove('hidden');
    } else {
      bgModeHint.classList.add('hidden');
    }

    if (aiSetupBox && btnInstallAi && aiSetupText) {
      const needAiSetup = nativeConnected && (!pythonInstalled || !bgAvailable);
      aiSetupBox.classList.toggle('hidden', !needAiSetup);
      if (needAiSetup) {
        if (aiInstallLaunched) {
          aiSetupText.textContent = 'Se abrió el instalador automático. Completa los pasos y luego comprueba.';
          btnInstallAi.textContent = 'Comprobar instalación IA';
        } else if (!pythonInstalled) {
          const info = getPlatformInstallInfo(currentOs, chrome.runtime.id);
          aiSetupText.textContent = `No se detectó Python en ${info.osLabel}. Instálalo con todos los módulos IA en 1 clic.`;
          btnInstallAi.textContent = `Instalar Python (${info.osLabel}) + IA`;
        } else {
          aiSetupText.textContent = 'Python detectado, pero faltan librerías IA (rembg / ONNX / modelos).';
          btnInstallAi.textContent = 'Instalar librerías IA (1 clic)';
        }
      }
    }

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

  function checkNativeStatus(forceCheck = false) {
    nativePill.textContent = 'Comprobando';
    nativePill.className = 'status-pill checking';

    chrome.runtime.sendMessage({ type: 'NATIVE_STATUS', forceCheck }, (res) => {
      if (chrome.runtime.lastError || !res || !res.connected) {
        nativeConnected = false;
        pythonInstalled = true;
        bgAvailable = true;
        aiInstallLaunched = false;
        nativePill.textContent = 'Sin vincular';
        nativePill.className = 'status-pill disconnected';
        extIdEl.textContent = chrome.runtime.id;
        nativeConnectedActions.classList.add('hidden');
        nativeSetup.classList.remove('hidden');
        render();
        return;
      }

      nativeConnected = true;
      pythonInstalled = res.pythonInstalled !== false;
      bgAvailable = res.bgAvailable !== false;
      if (pythonInstalled && bgAvailable) {
        aiInstallLaunched = false;
      }
      osHotKeyConflict = res.hotKeyRegistered === false;
      nativePill.textContent = 'Conectado';
      nativePill.className = 'status-pill connected';
      nativeSetup.classList.add('hidden');
      nativeConnectedActions.classList.remove('hidden');
      render();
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

  for (const btn of bgModeButtons) {
    btn.addEventListener('click', () => {
      const bgMode = normalizeBgMode(btn.dataset.bgMode);
      saveSetting({ bgMode });
      chrome.runtime.sendMessage({ type: 'SET_BG_MODE', bgMode }, () => {
        void chrome.runtime.lastError;
      });
    });
  }

  for (const btn of enhanceModeButtons) {
    btn.addEventListener('click', () => {
      const enhanceMode = normalizeEnhanceMode(btn.dataset.enhanceMode);
      saveSetting({ enhanceMode });
      chrome.runtime.sendMessage({ type: 'SET_ENHANCE_MODE', enhanceMode }, () => {
        void chrome.runtime.lastError;
      });
    });
  }

  for (const btn of watermarkModeButtons) {
    btn.addEventListener('click', () => {
      const watermarkMode = normalizeWatermarkMode(btn.dataset.watermarkMode);
      saveSetting({ watermarkMode });
      chrome.runtime.sendMessage({ type: 'SET_WATERMARK_MODE', watermarkMode }, () => {
        void chrome.runtime.lastError;
      });
    });
  }

  for (const btn of outputFormatButtons) {
    btn.addEventListener('click', () => {
      const outputFormat = normalizeOutputFormat(btn.dataset.outputFormat);
      saveSetting({ outputFormat });
      chrome.runtime.sendMessage({ type: 'SET_OUTPUT_FORMAT', outputFormat }, () => {
        void chrome.runtime.lastError;
      });
    });
  }

  for (const btn of themeModeButtons) {
    btn.addEventListener('click', () => {
      const themeMode = normalizeThemeMode(btn.dataset.themeMode);
      saveSetting({ themeMode });
      chrome.runtime.sendMessage({ type: 'SET_THEME', themeMode }, () => {
        void chrome.runtime.lastError;
      });
    });
  }

  lightMedia.addEventListener('change', () => {
    if (normalizeThemeMode(currentSettings.themeMode) === 'auto') {
      applyPopupTheme();
    }
  });

  function applyNewShortcut(nextLabel) {
    const parsed = parseShortcut(nextLabel);
    if (!parsed) return;
    recordingShortcut = false;
    osHotKeyConflict = false;
    saveSetting({ shelfShortcut: parsed.label });
    chrome.runtime.sendMessage({ type: 'SET_HOTKEY', shortcut: parsed.label }, (res) => {
      void chrome.runtime.lastError;
      osHotKeyConflict = Boolean(res && res.conflict);
      renderShortcutState();
    });
  }

  if (btnRecordShortcut) {
    btnRecordShortcut.addEventListener('click', () => {
      recordingShortcut = !recordingShortcut;
      renderShortcutState();
    });
  }

  if (btnResetShortcut) {
    btnResetShortcut.addEventListener('click', () => {
      applyNewShortcut('Ctrl+Alt+D');
    });
  }

  window.addEventListener(
    'keydown',
    (e) => {
      if (!recordingShortcut) return;
      e.preventDefault();
      e.stopPropagation();
      if (e.key === 'Escape') {
        recordingShortcut = false;
        renderShortcutState();
        return;
      }
      const formatted = formatShortcutFromEvent(e);
      if (formatted) {
        applyNewShortcut(formatted);
      } else if (shortcutHintEl) {
        shortcutHintEl.textContent = `Usa ${displayShortcut('Ctrl', currentOs)} u ${displayShortcut('Alt', currentOs)} + una letra/número, o una tecla F1-F12.`;
        shortcutHintEl.className = 'shortcut-hint warning';
      }
    },
    true
  );

  chrome.storage.onChanged.addListener((changes, areaName) => {
    if (areaName !== 'sync') return;
    let changed = false;
    for (const [key, change] of Object.entries(changes)) {
      currentSettings[key] = change.newValue;
      changed = true;
    }
    if (changed) {
      render();
    }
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
    const info = getPlatformInstallInfo(currentOs, chrome.runtime.id);
    installFeedback.dataset.copied = '1';
    try {
      await navigator.clipboard.writeText(chrome.runtime.id);
      installFeedback.textContent = `ID copiado (${info.osLabel}). Pégalo cuando el instalador lo solicite.`;
    } catch (_) {
      installFeedback.textContent = `ID: ${chrome.runtime.id}`;
    }
  });

  btnCopyInstall.addEventListener('click', async () => {
    const info = getPlatformInstallInfo(currentOs, chrome.runtime.id);
    installFeedback.dataset.copied = '1';
    try {
      await navigator.clipboard.writeText(info.installCommand);
      installFeedback.textContent = info.copiedFeedback;
    } catch (_) {
      installFeedback.textContent = info.installCommand;
    }
  });

  btnRecheckNative.addEventListener('click', () => {
    checkNativeStatus(true);
  });

  btnOpenShelf.addEventListener('click', () => {
    chrome.runtime.sendMessage({ type: 'TOGGLE_SHELF' }, () => {
      void chrome.runtime.lastError;
    });
  });

  if (btnInstallAi) {
    btnInstallAi.addEventListener('click', () => {
      if (aiInstallLaunched) {
        checkNativeStatus(true);
        return;
      }
      btnInstallAi.disabled = true;
      chrome.runtime.sendMessage({ type: 'INSTALL_AI_DEPS' }, (res) => {
        btnInstallAi.disabled = false;
        if (chrome.runtime.lastError || !res || !res.ok) {
          aiSetupText.textContent =
            (res && res.error) || 'No se pudo abrir el instalador automático. Ejecuta install.bat en la carpeta del proyecto.';
          return;
        }
        aiInstallLaunched = true;
        render();
      });
    });
  }

  if (chrome.runtime && typeof chrome.runtime.getPlatformInfo === 'function') {
    chrome.runtime.getPlatformInfo((plat) => {
      if (plat && plat.os) {
        currentOs = plat.os;
        renderPlatformInfo();
      }
    });
  }
  renderPlatformInfo();
  checkNativeStatus();
})();
