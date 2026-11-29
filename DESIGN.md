# DESIGN.md — DragImage

## Visual World & Mode
- **Mode:** Operate (tool UI, extension popup, and always-on-top cross-platform desktop shelf).
- **Aesthetic Direction:** **Liquid Glass** con soporte adaptativo **Automático / Oscuro / Claro** — cápsulas translúcidas con bordes especulares en Chrome y superficie sólida de doble búfer en Windows (`DWMWCP_ROUND` + `DWMWA_USE_IMMERSIVE_DARK_MODE`) para eliminar perforaciones alpha o parpadeos transparentes al mostrar/ocultar o hacer scroll.

## Color Tokens (Dark & Light)

| Role | Dark Theme | Light Theme | Usage |
|---|---|---|---|
| Ground (Popup) | `#090A0F` | `#EEF2F8` | Canvas del popup bajo las cápsulas |
| Native Shelf Surface | `#12141B` | `#F3F5FA` | Fondo sólido doble búfer del estante nativo |
| Ambient Luminance Orbs | `rgba(226,238,255,0.24)` / `rgba(10,132,255,0.26)` | `rgba(255,255,255,0.9)` / `rgba(10,132,255,0.18)` | Fuentes de luz suaves en el popup |
| Glass Capsule Fill | `rgba(255,255,255,0.115→0.035)` | `rgba(255,255,255,0.88)→rgba(244,247,252,0.78)` | Contenedores `.glass-capsule` del popup |
| Controls Well / Pills | `rgba(10,12,18,0.57)` | `rgba(229,234,243,0.88)` | Cápsulas segmentadas de modo Fondo / IA / Tema |
| Text Primary | `#F8FAFC` | `#0F172A` | Títulos, botones activos, nombres de archivo |
| Text Secondary | `#B4C0D0` | `#475569` | Descripciones e hints (≥ 4.5:1) |
| Primary Accent | `#0A84FF` (iOS System Blue) | `#0A84FF` | Pills CTA y selector de fondo activo |
| AI / Success Accent | `#30D158` / `#10B981` | `#30D158` / `#10B981` | Switches activos, escalas IA (`1×`/`2×`/`4×`), estado conectado |
| Danger / Remove | `#FF453A` | `#FF453A` | Hover de cierre/eliminar y sitio excluido |

## Typography
- **Font Stack:** `-apple-system, BlinkMacSystemFont, "SF Pro Text", "Segoe UI", Roboto, sans-serif` (CSS) y `Segoe UI` con `TextRenderingHint.AntiAliasGridFit` (WinForms GDI+).
- **Scale:** Jerarquía compacta Operate (`15.5px` marca, `12.5px` controles, `11px` descripciones/hints, `10px` etiqueta de sitio y badges).

## Surfaces & Components
- **Popup (`src/popup.html`, `src/popup.css`):** Cápsulas `.glass-capsule` sincronizadas mediante `[data-theme="dark"|"light"]`, controles segmentados para **Fondo (`Original | Blanco | Sin fondo`)**, **IA (`Off | 1× | 2× | 4×`)**, **Tema (`Automático | Oscuro | Claro`)**, grabador interactivo de atajos con detector de conflictos y bloque dinámico de instalación de Python + IA en 1 clic.
- **Desktop Floating Shelf (`native-host/DragImageHelper.cs`, `macos/DragImageHelper.swift`, `linux/dragimage-helper.c`):** `ShelfForm` (`356×358px`) con `DoubleBufferedFlowPanel` opaco, `GlassHeaderPanel`, `GlassModeBar` (dos filas: Fondo + IA), `GlassCard` con damero de transparencia, barra de progreso animada con shimmer, badge de modo y menú contextual por tarjeta.
- **On-Page Overlay & Toasts (`src/content.js`):** Shadow DOM cerrado (`backdrop-filter: blur(24px) saturate(195%)`) con transiciones spring (`cubic-bezier(0.32, 0.72, 0, 1)`).
