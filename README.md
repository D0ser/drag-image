<p align="center">
  <img src="assets/hero-banner.png" alt="DragImage — Liquid Glass Image Shelf for Chrome, Windows, macOS & Linux" width="100%">
</p>

<h1 align="center">DragImage</h1>

<p align="center">
  <strong>Estante flotante multiplataforma con IA local (remoción de fondo + super-resolución 4×) y arrastre nativo de archivos reales directamente a tu editor de escritorio.</strong>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Chrome-Manifest%20V3-0A84FF?style=for-the-badge&logo=googlechrome&logoColor=white" alt="Chrome Manifest V3">
  <img src="https://img.shields.io/badge/OS-Windows%20%7C%20macOS%20%7C%20Linux-0078D4?style=for-the-badge" alt="Windows macOS Linux">
  <img src="https://img.shields.io/badge/IA%20Local-rembg%20%2B%20upscayl--ncnn-30D158?style=for-the-badge" alt="IA Local">
  <img src="https://img.shields.io/badge/Theme-Auto%20%7C%20Dark%20%7C%20Light-1E293B?style=for-the-badge" alt="Auto Dark Light">
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-ffffff?style=for-the-badge" alt="MIT License"></a>
</p>

---

## ¿Por qué DragImage?

Por seguridad, Chrome no entrega archivos físicos reales (`CF_HDROP` en Windows / file promise & pasteboard en macOS / `text/uri-list` en Linux) cuando arrastras una imagen desde una página web hacia programas de escritorio. Eso impide soltar imágenes en editores que exigen archivos reales o hace que formatos modernos como **WebP** y **AVIF** fallen.

**DragImage** combina una extensión ligera de Chrome (Manifest V3) con un **estante flotante nativo para Windows, macOS y Linux** e incluye procesamiento local con IA listo para diseño y e-commerce:

<p align="center">
  <img src="assets/shelf-showcase.png" alt="Estante flotante DragImage arrastrando una miniatura sobre un lienzo de edición" width="100%">
</p>

<p align="center">
  <em>Suelta o envía imágenes al estante flotante, procesa el fondo o escala hasta 4× con IA local y arrastra archivos PNG listos a Photoshop u otros editores.</em>
</p>

---

## Características principales

<p align="center">
  <img src="assets/features-showcase.png" alt="Popup Liquid Glass de DragImage y selector con tecla Alt" width="100%">
</p>

| Función | Descripción |
|---|---|
| **Estante Flotante Multiplataforma** | Asistente nativo compilado por sistema operativo: **Windows** (`C# 5.0 / WinForms`, `CF_HDROP`), **macOS** (`Swift / AppKit`) y **Linux** (`C / GTK3`). Ventana siempre visible (`TopMost`) con arrastre individual o en lote (**Todos**). |
| **IA Local de Fondo (`rembg`)** | Selector sincronizado **Original \| Blanco \| Sin fondo**. Usa `isnet-general-use` en trabajador persistente ([`bg_worker.py`](native-host/bg_worker.py)) con modo Estudio (preserva sombras suaves, gotas y tapas translúcidas) y modo Recorte para fondos complejos. |
| **Super-Resolución IA (`Off \| 1× \| 2× \| 4×`)** | Mejora de nitidez (`1x-SuperScale_SPAN.onnx`) y escalado HD GPU Vulkan (`upscayl-ncnn` con `high-fidelity-4x` para `2×`/`4×` + fallback ONNX) optimizado para producto y tipografía, con salida PNG mínima de **`150 PPP`** para mesas de trabajo de Photoshop. |
| **Reprocesado por tarjeta** | Clic derecho sobre cualquier tarjeta del estante para cambiar solo esa imagen entre *Original*, *Fondo blanco*, *Sin fondo*, *1× / 2× / 4×*, *Marca de agua* y *Formato*, con caché instantánea y vista damero para transparencia. |
| **Borrado de marcas de agua (`Off \| Auto`)** | Selector sincronizado entre el popup y el estante. En **Auto** detecta el texto con PaddleOCR y lo rellena con LaMa: borra **todo el texto detectado**, no solo las marcas de agua (máx. 8 zonas por imagen, las más grandes). Cada zona tarda **~2 s en CPU**. Si no detecta nada, el estante sugiere marcarla a mano. |
| **Editor manual «Marcar marca de agua…»** | Clic derecho sobre una tarjeta → **Marcar marca de agua…**: dibuja rectángulos sobre la imagen y pulsa **Borrar marcas**. Las zonas se suman a las ya marcadas y siempre se borran, con o sin modo Auto. |
| **Formato de salida (`PNG \| SVG`)** | Selector sincronizado en el popup y el estante. **SVG** vectoriza el resultado con `vtracer` (ideal para logotipos e ilustraciones planas); la miniatura del estante usa una vista previa PNG. |
| **Atajo global personalizable** | Abre y cierra el estante con la misma combinación dentro y fuera de Chrome (**`Ctrl+Alt+D`** por defecto). Puedes grabar tu propio atajo desde el popup con detección automática de choques con Chrome o Windows. |
| **Tema Automático / Oscuro / Claro** | Selector sincronizado entre el popup y el estante nativo: en modo **Automático** sigue en vivo el tema del sistema (`AppsUseLightTheme` en Windows y `prefers-color-scheme` en Chrome). |
| **Desbloqueo, WebP/AVIF → PNG y Modo `Alt`** | Anula bloqueos anti-arrastre, convierte `.webp`/`.avif` a `.png` sin pérdida, atraviesa capas transparentes con `Alt` (`<img>`, `<picture>`, fondos CSS, `<svg>`, `<canvas>`, pósters de `<video>`) y permite excluir dominios. |
| **Instalación de Python + IA en 1 clic** | Detecta el sistema operativo, comprueba si existe Python ≥ 3.10 (si falta, ofrece instalar la última versión oficial), crea el entorno aislado `~/.dragimage/venv`, instala `requirements.txt` y descarga los modelos automáticamente. |

---

## Atajos y gestos

| Acción | Cómo usarlo |
|---|---|
| **Mostrar u ocultar el estante (global)** | **`Ctrl + Alt + D`** (en macOS **`Control + Option + D`**) dentro o fuera de Chrome (personalizable en el popup; respaldo `Alt + Shift + D` / `Option + Shift + D`) |
| **Enviar al estante al instante** | `Alt + Clic` (`Option + Clic` en macOS) sobre cualquier imagen, fondo CSS, `<svg>` o `<canvas>` |
| **Abrir estante mientras arrastras** | Agita el cursor horizontalmente mientras sostienes una imagen |
| **Menú contextual web** | Clic derecho sobre una imagen → **Enviar al estante flotante DragImage** |
| **Reprocesar tarjeta en el estante** | Clic derecho sobre una tarjeta → elegir fondo, escala IA, marca de agua o formato (`Original`, `Blanco`, `Sin fondo`, `1×`, `2×`, `4×`, `Marca de agua: Off/Auto`, `Formato: PNG/SVG`) |
| **Borrar una marca de agua a mano** | Clic derecho sobre una tarjeta → **Marcar marca de agua…** → dibuja rectángulos → **Borrar marcas** |
| **Arrastrar varias imágenes** | Arrastra desde el botón azul **Todos** en la barra superior del estante |

---

## Instalación (PC nueva)

### Paso 1 — Cargar la extensión en Chrome
1. Clona o descarga este repositorio:
   ```bash
   git clone https://github.com/D0ser/drag-image.git
   ```
2. Abre `chrome://extensions/` en Google Chrome.
3. Activa el **Modo de desarrollador** (esquina superior derecha).
4. Haz clic en **Cargar descomprimida** (`Load unpacked`) y selecciona la carpeta del repositorio.

### Paso 2 — Vincular el asistente nativo + IA (automático según tu SO)

El popup detecta automáticamente si estás en **Windows**, **macOS** o **Linux** y te da el comando exacto con tu ID de extensión:

- **Windows:** Haz doble clic en **`install.bat`** (o pega el comando PowerShell del popup). Compila [`DragImageHelper.exe`](native-host/DragImageHelper.cs) con `.NET Framework 4.x`, registra Native Messaging en `HKCU`, detecta Python ≥ 3.10 (ofreciendo instalar la última versión vía `winget` / `python.org` si falta), crea `~/.dragimage/venv`, instala [`requirements.txt`](native-host/requirements.txt) y precalienta los modelos de IA.
- **macOS:** Haz doble clic en **`install.command`** (te pedirá el ID de la extensión) o ejecuta en Terminal (requiere Xcode Command Line Tools / `swiftc`):
  ```bash
  bash ./native-host/macos/install-macos.sh "<EXTENSION_ID>"
  ```
- **Linux:** Ejecuta **`./install.sh`** o en Terminal (requiere `gcc`, `libgtk-3-dev`, `libjson-glib-dev`):
  ```bash
  bash ./native-host/linux/install-linux.sh "<EXTENSION_ID>"
  ```

> La primera vez que uses **Marca de agua** (Auto o el editor manual), el trabajador descarga **~210 MB** de modelos (detector de texto PaddleOCR + LaMa) en `~/.dragimage/models`; los instaladores ya intentan descargarlos al precalentar la IA.

> Si ya vinculaste el asistente nativo sin Python/IA, abre el popup de **DragImage** y pulsa el botón **Instalar Python + IA (1 clic)**. El modo **Original** y el arrastre nativo funcionan incluso sin Python instalado.

> Para desinstalar el registro en cualquier sistema ejecuta [`uninstall-helper.ps1`](native-host/uninstall-helper.ps1), [`uninstall-macos.sh`](native-host/macos/uninstall-macos.sh) o [`uninstall-linux.sh`](native-host/linux/uninstall-linux.sh).

---

## Arquitectura del proyecto

```text
dragimage/
├── manifest.json                         # Configuración Chrome Manifest V3
├── install.bat                           # Instalador todo-en-uno para Windows
├── install.command                       # Instalador doble clic para macOS
├── install.sh                            # Instalador todo-en-uno para Linux
├── DESIGN.md                             # Especificación del sistema visual Liquid Glass
├── LICENSE                               # Licencia MIT
├── .github/workflows/
│   └── build-native-helpers.yml          # CI: compila y empaqueta Win, macOS, Linux y extensión en cada push
├── assets/                               # Recursos visuales del repositorio
├── icons/                                # Iconos de la extensión (16, 32, 48, 128 px)
├── src/
│   ├── background.js                     # Service worker, menú contextual, Native Messaging y hotkeys
│   ├── content.js                        # Desbloqueo inteligente, modo Alt, atajo, agitar y toasts
│   ├── utils.js                          # Validación de atajos/temas, magic bytes, comandos por SO
│   └── popup.html / .css / .js           # Popup (tema Auto/Oscuro/Claro, grabador de atajo, IA 1 clic)
├── native-host/
│   ├── DragImageHelper.cs                # Estante Windows (C# 5.0 / WinForms, RegisterHotKey, CF_HDROP)
│   ├── bg_worker.py                      # Worker persistente rembg + upscayl-ncnn Vulkan GPU + ONNX + 150 PPP
│   ├── requirements.txt                  # Dependencias Python de IA (rembg, onnxruntime, pillow, numpy, scipy)
│   ├── install-helper.ps1                # Instalador Windows (helper + Python + venv + warmup)
│   ├── uninstall-helper.ps1              # Desinstalador Windows
│   ├── macos/
│   │   ├── DragImageHelper.swift         # Estante nativo macOS (Swift / AppKit)
│   │   ├── install-macos.sh              # Instalador macOS + Python/IA
│   │   └── uninstall-macos.sh
│   └── linux/
│       ├── dragimage-helper.c            # Estante nativo Linux (C / GTK3 / json-glib)
│       ├── install-linux.sh              # Instalador Linux + Python/IA
│       └── uninstall-linux.sh
├── scripts/
│   └── package-extension.ps1             # Empaqueta el .zip limpio de Chrome en dist/
└── tests/
    ├── utils.test.js                     # Pruebas unitarias (formatos, atajos, temas, comandos SO)
    └── native-helper.test.js             # Pruebas stdio de Chrome Native Messaging (Win / macOS / Linux)
```

---

## Desarrollo, pruebas y CI

```powershell
# Ejecutar toda la suite de pruebas (Node.js 18+)
node --test tests/utils.test.js tests/native-helper.test.js

# Verificar worker de IA
python native-host/bg_worker.py --check

# Generar .zip limpio de la extensión en dist/dragimage-chrome-extension.zip
powershell -ExecutionPolicy Bypass -File .\scripts\package-extension.ps1
```

Cada `git push` ejecuta automáticamente [`.github/workflows/build-native-helpers.yml`](.github/workflows/build-native-helpers.yml) para compilar y probar los binarios nativos de **Windows**, **macOS** y **Linux**, junto con el paquete de la extensión.

Consulta [DESIGN.md](DESIGN.md) para ver los tokens de tema oscuro/claro, arquitectura de renderizado sin parpadeos y componentes Liquid Glass.

---

## Consejos en Windows

- **Permisos de aplicación (UIPI):** Si ejecutas Photoshop u otro editor como *Administrador* y Chrome está abierto en modo normal, Windows bloquea el arrastre entre ventanas por seguridad. Ejecuta ambos programas con el mismo nivel de permisos.
- **Atajo global y teclado en español:** Si alguna app externa ocupa `Ctrl+Alt+D` (o `AltGr` interfiere con la distribución de tu teclado), haz clic en el botón del atajo dentro del popup para asignar tu propia combinación libre (por ejemplo `Ctrl+Alt+K` o `Ctrl+Shift+Y`).

## Licencia y créditos de terceros

El código propio de **DragImage** se distribuye bajo la licencia [MIT](LICENSE). Este repositorio **no redistribuye binarios ni pesos de modelos de terceros**; cuando el usuario activa los modos opcionales de IA local, el trabajador los descarga directamente en su equipo desde sus fuentes originales:

- **[rembg](https://github.com/danielgatis/rembg)** — MIT License.
- **[IS-Net (`isnet-general-use` / DIS)](https://github.com/xuebinqin/DIS)** — Apache License 2.0.
- **[LaMa](https://github.com/advimman/lama)** (pesos ONNX de Carve) — Apache License 2.0.
- **[PaddleOCR](https://github.com/PaddlePaddle/PaddleOCR)** (detector de texto, pesos ONNX) — Apache License 2.0.
- **[vtracer](https://github.com/visioncortex/vtracer)** — MIT License.
- **[ONNX Runtime](https://github.com/microsoft/onnxruntime), Pillow, NumPy y SciPy** — licencias permisivas MIT / BSD / HPND.
- **[upscayl-ncnn](https://github.com/upscayl/upscayl-ncnn) y modelo `high-fidelity-4x` ([Upscayl](https://github.com/upscayl/upscayl))** — GNU AGPL-3.0 (ejecutados como proceso externo opcional descargado por el usuario).
- **Modelos ONNX de respaldo (`1x-SuperScale_SPAN`, `2xNomosUni`, `4xNomos8k`, vía [OpenModelDB](https://openmodeldb.info/) / [notaneimu/onnx-image-models](https://huggingface.co/notaneimu/onnx-image-models))** — Creative Commons Attribution 4.0 (CC BY 4.0; créditos a Philip Hofmann / autores de OpenModelDB).
