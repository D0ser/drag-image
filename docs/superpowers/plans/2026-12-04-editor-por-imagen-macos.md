# Editor por imagen con vista previa (macOS) — Plan de implementación

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Turn the macOS watermark editor into an "Editar imagen" window with per-image options and a live preview. It opens on demand: double-click, "Editar…" in the card menu, or "Editar en DragImage…" in Chrome's context menu.

**Architecture:**
- The existing `WatermarkEditorWindow` (in `native-host/macos/DragImageHelper.swift`) becomes `ImageEditorWindow`. It drives the item through the existing `startProcessing` and its cache, and listens for changes through a per-item callback on the controller.
- Chrome adds a second context menu entry that sends the image with `openEditor: true`, all the way through `STAGE_FILE`.

**Tech Stack:** Swift/AppKit (single file), Chrome MV3 JS, `node:test`.

**Spec:** `docs/superpowers/specs/2026-12-04-editor-por-imagen-macos-design.md`

## Global Constraints

- macOS only. Do not touch `native-host/DragImageHelper.cs` or `native-host/linux/`.
- The normal send must not change. Dragging a card, "Enviar al estante flotante DragImage" and the drop overlay behave exactly as today.
- UI copy (Spanish, exact):
  - Window title: "Editar imagen".
  - Menu entries: "Editar…", "Editar en DragImage…".
  - Buttons: "Cancelar" (Esc), "Listo" (Enter), "Borrar marcas".
  - Segment labels: Fondo "Original / Blanco / Sin fondo"; HD "Off / 1× / 2× / 4×"; Marca "Off / Auto"; Formato "PNG / SVG".
  - Messages: "Procesando… n%", "Vista previa no disponible para este formato", and the existing "No se detectó texto; usa «Marcar marca de agua…»".
- One editor at a time. Opening another closes the current one as "Listo".
- Draft rectangles are sent only by "Borrar marcas". Regions are adopted only when the job succeeds (existing rule).
- Cancelar restores the snapshot taken at open: modes, `filePath`, `previewPath`, `regions`, `activeJob = nil`, and the card not busy.
- Build with `swiftc -O -framework AppKit -framework Foundation -o <scratch> native-host/macos/DragImageHelper.swift`: 0 errors, 0 warnings.
- JS tests: `node --test tests/`. The only allowed failures are the 2 known `.exe` tests. Never use npm.

## Review Focus

1. **Cancelar while a job is running:** the card must not stay busy, and a late `onComplete` must not overwrite the restored state. Task 2 pins this with a DEBUG self-check that snapshots, starts and then restores.
2. **Removing the item from the shelf while its editor is open:** the editor closes and nothing crashes (Task 2).
3. **A Chrome "Editar en DragImage…" arriving while another editor is open:** the open editor closes as Listo and the new one opens on the new item (Task 3).
4. **Format SVG with no `previewPath`:** keep the last image and show "Vista previa no disponible para este formato"; never load an `.svg` into `NSImage` (Task 2).
5. **Double-click vs drag:** a double-click opens the editor, and a click-drag still starts a drag session (Task 3).

---

### Task 1: Chrome — "Editar en DragImage…" and `openEditor` plumbing

**Files:**
- Modify: `src/background.js`
  - `setupContextMenus` ~24-32
  - `contextMenus.onClicked` ~199
  - `handleSendToShelf` ~383 and its `STAGE_FILE` request ~458
- Test: `tests/utils.test.js`, only if the menu IDs are exported (see Step 1).

**Interfaces:**
- Produces:
  - Context menu id `'dragimage-edit-shelf'` with the title "Editar en DragImage…" (contexts `['image']`).
  - `handleSendToShelf(params)` accepts `params.openEditor` (boolean) and adds `openEditor: true` to the `STAGE_FILE` native message only when it is true.
  - Helper contract (Task 3): `STAGE_FILE` may carry `openEditor: true`.

- [ ] **Step 1:** Add both menu ids as constants in `src/utils.js`: `SHELF_MENU_SEND = 'dragimage-send-shelf'` and `SHELF_MENU_EDIT = 'dragimage-edit-shelf'`, exported. Add a test asserting both values. Run `node --test tests/` and expect FAIL.
- [ ] **Step 2:** Implement:
  - Create the second menu entry.
  - `onClicked` accepts either id and passes `openEditor: info.menuItemId === SHELF_MENU_EDIT`.
  - `handleSendToShelf` forwards the flag into `STAGE_FILE`.

  The send path must be byte-identical when `openEditor` is false: no new key in the message.
- [ ] **Step 3:** Run `node --test tests/`. Expect PASS, apart from the 2 known `.exe` failures.
- [ ] **Step 4:** Commit with `feat(ext): "Editar en DragImage…" context menu`.

### Task 2: macOS — `ImageEditorWindow` with options, live preview, Cancel restore

**Files:**
- Modify: `native-host/macos/DragImageHelper.swift`
  - `WatermarkEditorWindow` ~758-1015: rename and extend.
  - `wmEditor` ~855.
  - `onMarkWatermark` ~1222.
  - `startProcessing` ~1244-1345.
  - `removeItem` ~1097.

**Interfaces:**
- Consumes:
  - `startProcessing(item:bgMode:enhanceMode:watermarkMode:outputFormat:regions:)`.
  - `ShelfItem`'s `activeBgMode`, `activeEnhanceMode`, `activeWatermarkMode`, `activeOutputFormat`, `filePath`, `previewPath`, `regions`, `activeJob`.
  - `orientedPixelSize` and the existing mapping function.
- Produces:
  - `final class ImageEditorWindow: NSWindow`, built with `init?(item: ShelfItem, controller: <controller type>)`.
  - `struct ItemSnapshot { bg, enh, wm, fmt: String; filePath: String; previewPath: String?; regions: [[Int]] }`.
  - Controller: `func openEditor(for item: ShelfItem)`.
    - It closes any open editor as Listo first.
    - It stores the new editor in `imageEditor` (which replaces `wmEditor`).
  - Controller: `func restore(_ item: ShelfItem, to snap: ItemSnapshot)`, which does the following:
    - cancels `activeJob` and sets it to nil;
    - restores every field;
    - calls `cardView?.setProgress(busy:false, text:"", pct:0)` and then `refreshDisplay()`.
  - `ShelfItem.onChange: ((ShelfItemEvent) -> Void)?` with `enum ShelfItemEvent { case progress(String, Int), completed(ok: Bool, message: String?) }`. `startProcessing`'s `onProgress` and `onComplete` call it after their existing UI updates.

- [ ] **Step 1:** Add a `#if DEBUG` startup self-check `restoreSelfCheck()` that runs without the GUI:
  - Build a `ShelfItem` on a temp PNG.
  - Take a snapshot, set `item.activeJob` to a dummy `BgJob`, change the modes, and call `restore(item, to: snap)`.
  - Assert that the modes, paths and regions equal the snapshot, that `activeJob == nil`, and that the dummy job is `cancelled`.

  Compile with `-Onone -D DEBUG` and run it. Expect a compile FAIL first, since the symbols don't exist yet.
- [ ] **Step 2:** Implement the window layout from the spec (Diseño → Ventana):
  - Left: the existing canvas.
  - Right: 4 `NSSegmentedControl`s with the exact labels.
  - Bottom: the status label, "Borrar marcas", "Cancelar" (Esc) and "Listo" (Enter).

  Use the existing HUD glass style, about 900×600.
- [ ] **Step 3:** Implement the behavior:
  - **Segment change:** `startProcessing` with the new modes and the item's saved regions only. Draft rectangles stay drawn.
  - **"Borrar marcas":** `startProcessing` with `regions: item.regions + drafts`. On success, clear the drafts.
  - **`onChange`:** on `.progress`, show "Procesando… n%" over the preview. On `.completed`, reload the preview from `previewPath ?? filePath`, never a `.svg`. If the only file is an `.svg`, keep the last image and show "Vista previa no disponible para este formato". Show the message on failure or on wm:none.
  - **Listo:** close and unregister `onChange`.
  - **Cancelar / Esc / close box:** call `restore(item, to: snapshot)`, then close.
- [ ] **Step 4:** Implement the remaining controller changes:
  - `removeItem` closes the editor if it belongs to that item.
  - "Marcar marca de agua…" now calls `openEditor(for:)`.
  - `wmEditor` and the old class name are gone.
- [ ] **Step 5:** Verify:
  - The DEBUG build runs and the self-check passes, exit 0.
  - The `-O` build gives 0 errors and 0 warnings.
  - Headless check against the real worker, the same way as before: feed `STAGE_FILE` on stdin to a scratch binary, then confirm a processing round-trip still works.

  State that the GUI was not clicked.
- [ ] **Step 6:** Commit with `feat(macos): per-image editor with live preview`.

### Task 3: macOS — triggers (double-click, "Editar…", `openEditor`)

**Files:**
- Modify: `native-host/macos/DragImageHelper.swift`
  - `ShelfCardView.mouseDown` ~613.
  - The card's `menu(for:)` ~630.
  - `addFile` ~1075.
  - The `STAGE_FILE` case ~1478-1510.

**Interfaces:**
- Consumes: `openEditor(for:)` from Task 2, and `STAGE_FILE.openEditor` from Task 1.
- Produces: `addFile(_:bgMode:enhanceMode:watermarkMode:outputFormat:process: Bool = true) -> ShelfItem?`. It returns the added item; with `process: false` it adds the item as Original without starting a job.

- [ ] **Step 1:** `mouseDown` with `event.clickCount == 2` calls `controller?.openEditor(for: item)`. A drag still starts from `mouseDragged`.
- [ ] **Step 2:** Add "Editar…" as the first entry of the card menu, calling `openEditor(for:)`.
- [ ] **Step 3:** `STAGE_FILE` with `openEditor == true` does the following:
  1. Calls `addFile(..., process: false)` with the item in Original.
  2. Calls `openEditor(for: item)`, whose segments start on the effective global modes without processing.
  3. Leaves the `STAGED` reply unchanged, apart from echoing `openEditor`.

  When `openEditor` is absent, the existing behavior stays identical.
- [ ] **Step 4:** Verify:
  - The `-O` build gives 0 errors and 0 warnings.
  - Headless run: `STAGE_FILE` without `openEditor` still starts a job with the globals. With `openEditor: true` it starts no job, which you can observe because no request reaches the worker; log through the existing debug path or inspect the reply.

  State what was not clicked.
- [ ] **Step 5:** Reinstall locally with `bash native-host/macos/install-macos.sh <extension id from the existing manifest> </dev/null`, so the user's Chrome picks it up. Commit with `feat(macos): open the editor on demand`.
