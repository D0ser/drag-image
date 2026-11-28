<p align="center">
  <img src="assets/hero-banner.png" alt="DragImage — Liquid Glass Image Shelf for Chrome & Windows" width="100%">
</p>

<h1 align="center">DragImage</h1>

<p align="center">
  <strong>Estante flotante Liquid Glass y desbloqueo inteligente para arrastrar imágenes desde cualquier web directamente a tu editor de escritorio.</strong>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Chrome-Manifest%20V3-0A84FF?style=for-the-badge&logo=googlechrome&logoColor=white" alt="Chrome Manifest V3">
  <img src="https://img.shields.io/badge/Windows-10%20%2F%2011-0078D4?style=for-the-badge&logo=windows&logoColor=white" alt="Windows 10/11">
  <img src="https://img.shields.io/badge/UI-Liquid%20Glass-1E293B?style=for-the-badge" alt="Liquid Glass">
  <img src="https://img.shields.io/badge/Dependencies-Zero-30D158?style=for-the-badge" alt="Zero Dependencies">
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-ffffff?style=for-the-badge" alt="MIT License"></a>
</p>

---

## ¿Por qué DragImage?

Por seguridad, Chrome no entrega archivos físicos reales (`CF_HDROP`) cuando arrastras una imagen desde una página web hacia programas de escritorio. Eso impide soltar imágenes directamente en editores que exigen archivos del sistema operativo o hace que formatos modernos como **WebP** y **AVIF** fallen al abrirse.

**DragImage** resuelve ambos problemas combinando una extensión ligera de Chrome con un **estante flotante nativo de Windows en estilo Liquid Glass** (con blur acrílico real en vivo):

<p align="center">
  <img src="assets/shelf-showcase.png" alt="Estante flotante DragImage arrastrando una miniatura sobre un lienzo de edición" width="100%">
</p>

<p align="center">
  <em>Suelta o envía imágenes al estante flotante y arrástralas como archivos físicos reales (<code>CF_HDROP</code>) directamente sobre tu mesa de trabajo.</em>
</p>

---

## Características principales

<p align="center">
  <img src="assets/features-showcase.png" alt="Popup Liquid Glass de DragImage y selector con tecla Alt" width="100%">
</p>

| Función | Descripción |
|---|---|
| **Estante Flotante Liquid Glass** | Ventana siempre visible (`TopMost`) con blur acrílico DWM en tiempo real, bordes especulares y tarjetas de miniatura listas para arrastrar individualmente o todas juntas (**Todos**). |
| **Arrastre real `CF_HDROP`** | Cada miniatura del estante se arrastra como un archivo físico del sistema operativo: Photoshop lo coloca como Objeto Inteligente centrado y ajustado; GIMP, Illustrator, Figma y el Explorador lo reciben de forma nativa. |
| **Conversión automática WebP / AVIF → PNG** | Descarga y convierte automáticamente `.webp` y `.avif` a `.png` sin pérdida mediante `OffscreenCanvas` antes de entregarlos al estante o al navegador. |
| **Desbloqueo inteligente** | Anula `draggable="false"`, CSS `-webkit-user-drag: none` y scripts anti-arrastre de cualquier sitio web. |
| **Modo `Alt` (atravesar capas)** | Mantén `Alt` sobre cualquier elemento para atravesar capas transparentes y capturar `<img>`, `<picture>`, fondos CSS (`background-image`), `<svg>`, `<canvas>` y pósters de `<video>`. |
| **Agitar para abrir el estante** | Agita el mouse horizontalmente mientras arrastras una imagen en Chrome para que el estante flotante aparezca junto a tu cursor. |
| **Control por sitio** | Interruptor global ON/OFF, toggles independientes por función y exclusión rápida por dominio desde el popup. |

---

## Atajos y gestos

| Acción | Cómo usarlo |
|---|---|
| **Enviar al estante al instante** | `Alt + Clic` sobre cualquier imagen, fondo CSS, `<svg>` o `<canvas>` |
| **Abrir estante mientras arrastras** | Agita el cursor de izquierda a derecha mientras sostienes una imagen |
| **Mostrar u ocultar el estante** | `Alt + Shift + D` desde cualquier pestaña |
| **Menú contextual** | Clic derecho sobre una imagen → **Enviar al estante flotante DragImage** |
| **Arrastrar varias imágenes** | Arrastra desde el botón azul **Todos** en la barra superior del estante |

---

## Instalación (Windows + Chrome)

No requiere Node.js, Rust ni permisos de administrador: el asistente nativo se compila localmente con `csc.exe` (.NET Framework 4.x incluido en Windows).

### Paso 1 — Cargar la extensión en Chrome
1. Clona o descarga este repositorio:
   ```bash
   git clone https://github.com/D0ser/drag-image.git
   ```
2. Abre `chrome://extensions/` en Google Chrome.
3. Activa el **Modo de desarrollador** (esquina superior derecha).
4. Haz clic en **Cargar descomprimida** (`Load unpacked`) y selecciona la carpeta del repositorio.

### Paso 2 — Vincular el estante flotante (una sola vez)
1. Haz doble clic en **`install.bat`** en la raíz del proyecto (o ejecuta `./native-host/install-helper.ps1` en PowerShell).
2. Haz clic en el icono de **DragImage** en Chrome, pulsa **Copiar ID** y pégalo cuando el instalador lo solicite.
3. En el popup, pulsa **Reprobar** hasta ver el indicador **Conectado** y recarga tus pestañas abiertas.

> Para desinstalar el registro del asistente nativo en cualquier momento, ejecuta `./native-host/uninstall-helper.ps1`.

---

## Arquitectura del proyecto

```text
dragimage/
├── manifest.json                 # Configuración Chrome Manifest V3
├── install.bat                   # Instalador de 1 clic para Windows
├── DESIGN.md                     # Especificación del sistema Liquid Glass
├── LICENSE                       # Licencia MIT
├── assets/                       # Recursos visuales del repositorio
│   ├── hero-banner.png
│   ├── shelf-showcase.png
│   └── features-showcase.png
├── icons/                        # Iconos de la extensión (16, 32, 48, 128 px)
├── src/
│   ├── background.js             # Service worker, menú contextual y Native Messaging
│   ├── content.js                # Modo inteligente, modo Alt, gesto de agitar y toasts
│   ├── utils.js                  # Detección de formatos por magic bytes y sanitización
│   └── popup.html / .css / .js   # Interfaz Liquid Glass del popup
├── native-host/
│   ├── DragImageHelper.cs        # Estante flotante Acrylic DWM (C# 5.0 / WinForms)
│   ├── install-helper.ps1        # Compilador y registro en HKCU
│   └── uninstall-helper.ps1      # Limpieza de registro y binarios locales
├── scripts/
│   └── package-extension.ps1     # Empaqueta el .zip limpio para Chrome Web Store / Releases
└── tests/
    ├── utils.test.js             # Pruebas unitarias de utilidades
    └── native-helper.test.js     # Pruebas stdio de Chrome Native Messaging
```

---

## Desarrollo, pruebas y empaquetado

```powershell
# Ejecutar toda la suite de pruebas (Node.js 18+)
node --test tests/utils.test.js tests/native-helper.test.js

# Generar .zip limpio de la extensión en dist/dragimage-chrome-extension.zip
powershell -ExecutionPolicy Bypass -File .\scripts\package-extension.ps1
```

Consulta [DESIGN.md](DESIGN.md) para ver los tokens de color, radios, reflejos especulares y decisiones del sistema visual **Liquid Glass**.

---

## Consejos en Windows

- **Permisos de aplicación (UIPI):** Si ejecutas tu editor de imágenes como *Administrador* y Chrome está abierto en modo normal, Windows bloquea el arrastre entre ventanas por seguridad. Ejecuta ambos programas con el mismo nivel de permisos.

## Licencia

Distribuido bajo la licencia [MIT](LICENSE).
