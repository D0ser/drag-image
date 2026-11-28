# DESIGN.md — DragImage

## Visual World & Mode
- **Mode:** Operate (tool UI, extension popup, and always-on-top desktop shelf).
- **Aesthetic Direction:** **Liquid Glass** — neutral dark-obsidian atmospheric depth with optical translucent capsules, diagonal specular refraction rims, convex top light sheen, live desktop blur behind the native Windows shelf, and crisp vector iconography.

## Color Tokens

| Role | Value | Usage |
|---|---|---|
| Ground (Popup) | `#090A0F` | Deep obsidian canvas behind blurred capsules |
| Ambient Luminance Orbs | `rgba(226,238,255,0.24)` / `rgba(10,132,255,0.26)` | Soft refractive light sources behind glass |
| Native Shelf Backdrop | `ACCENT_ENABLE_ACRYLICBLURBEHIND` (`0x85201A16`) | Live Windows DWM blur behind desktop shelf |
| Glass Capsule Fill | `linear-gradient(155deg, rgba(255,255,255,0.115), rgba(255,255,255,0.035))` | Primary popup/overlay containers |
| Specular Rim | `135deg` gradient (`rgba(255,255,255,0.52)` → `0.06` → `0.24`) | Optical curved glass edge |
| Text Primary | `#F8FAFC` | Headings, control titles, active labels |
| Text Secondary | `#B4C0D0` | Descriptions, hints (≥ 4.5:1 over dark glass) |
| Primary Accent | `#0A84FF` (iOS System Blue) | Primary CTA pills (`Todos`, `Abrir estante`, `Copiar`) |
| Active Switch | `#30D158` (iOS Emerald) | Enabled toggle switches |
| Danger / Remove | `#FF453A` (iOS Red) | Close/remove pill hover & disabled-site border |

## Typography
- **Font Stack:** `-apple-system, BlinkMacSystemFont, "SF Pro Text", "Segoe UI", Roboto, sans-serif` (CSS) and `Segoe UI` with `TextRenderingHint.AntiAliasGridFit` (WinForms GDI+ over DWM Acrylic).
- **Scale:** Compact Operate hierarchy (`15.5px` brand title, `12.5px` control titles, `11px` descriptions/hints, `10px` uppercase site label).

## Surfaces & Components
- **Popup (`src/popup.html`, `src/popup.css`):** Unified `.glass-capsule` settings container with `1px` hairline dividers (`rgba(255,255,255,0.08)`), 1.5px stroke inline SVG row icons, tactile iOS pill switches (`42×24px`), and a dedicated Native Helper status capsule.
- **Desktop Floating Shelf (`native-host/DragImageHelper.cs`):** Live DWM Acrylic `ShelfForm` (`356×286px`), GDI+ custom-painted header/footer/cards (zero GDI `Label` alpha-punching), Win32 `ReleaseCapture` + `WM_NCLBUTTONDOWN` dragging, `GlassPillButton` controls, `GlassCard` thumbnail tiles, and `EmptyDropZone`.
- **On-Page Overlay & Toasts (`src/content.js`):** Closed Shadow DOM capsules (`backdrop-filter: blur(24px) saturate(195%)`) with specular highlights and spring transitions (`cubic-bezier(0.32, 0.72, 0, 1)`).
