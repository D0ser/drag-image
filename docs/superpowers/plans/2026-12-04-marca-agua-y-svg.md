# Marca de agua (auto + manual) y salida SVG — Plan de implementación

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Añadir al worker y a los tres shelves la eliminación de marcas de agua (detección de texto automática + rectángulos manuales, relleno con LaMa) y la exportación a SVG con vtracer.

**Architecture:** Todo el procesamiento vive en `native-host/bg_worker.py` (un solo archivo, porque los instaladores copian solo ese). El protocolo JSON gana tres campos opcionales: `watermark`, `regions` y `format`, y el evento `done` gana `preview`. La extensión guarda dos ajustes nuevos y los reenvía igual que `bgMode`/`enhanceMode`. Cada helper añade entradas al menú contextual, una clave de caché ampliada y un editor de rectángulos.

**Tech Stack:** Python 3.10–3.13 (venv `~/.dragimage/venv`), onnxruntime, numpy, scipy, Pillow, vtracer; Swift/AppKit; C#/WinForms; C/GTK3; JS de extensión MV3 con `node:test`.

**Spec:** `docs/superpowers/specs/2026-12-04-marca-agua-y-svg-design.md`

## Global Constraints

- Local, de código abierto y rápido: LaMa trabaja solo sobre recortes a 512×512; el tiempo no crece con la resolución.
- Fuera de la máscara, cada píxel de salida es idéntico al de entrada (alfa incluido).
- Campos nuevos opcionales: si falta alguno, equivale a `watermark: "off"`, sin `regions`, `format: "png"`. Los helpers viejos no se rompen.
- Orden en el worker: marca de agua → mejora HD → fondo (orden actual) → SVG.
- Modelos: `https://huggingface.co/Carve/LaMa-ONNX/resolve/main/lama_fp32.onnx` y `https://huggingface.co/monkt/paddleocr-onnx/resolve/main/detection/v3/det.onnx`, descargados a `~/.dragimage/models/` con `_download_atomic`.
- Si faltan los modelos o vtracer, solo fallan esos modos, con un mensaje claro en español; el resto sigue funcionando.
- Sufijos de nombre: `_limpia` (marca de agua) y `_vector` (SVG), además de `_blanco`, `_transparente` y `_<enh>`.
- Textos de interfaz en español: "Marca de agua: Off", "Marca de agua: Auto", "Formato: PNG", "Formato: SVG", "Marcar marca de agua…", "Borrar marcas", "Cancelar".
- Solo se edita `native-host/bg_worker.py` y `native-host/requirements.txt`. Las copias de `native-host/macos/` y `native-host/linux/` las genera el instalador.
- Usar pnpm o node para los tests de JS (`node --test tests/`), nunca npm.

## Review Focus

1. Regiones fuera de la imagen, negativas o de tamaño 0 → se recortan a los bordes o se ignoran, sin romper el proceso (test en Task 1).
2. Imagen RGBA (PNG transparente con marca) → el alfa se conserva fuera de la máscara (test en Task 2).
3. Imagen más pequeña que 512 px, o marca pegada a un borde → la ventana de recorte se ajusta a la imagen y funciona (test en Task 2).
4. Sin conexión y sin modelos descargados → el trabajo falla con "Modelo de marca de agua no disponible" y una petición posterior con `watermark: "off"` sigue funcionando (test en Task 3).
5. Foto con EXIF girado → las regiones se interpretan en coordenadas después de `exif_transpose` (la imagen que ve el usuario en el editor) (test en Task 3).

---

### Task 1: Validar los campos nuevos de la petición

**Files:**
- Modify: `native-host/bg_worker.py` (cerca de `run_worker`, líneas ~726-735)
- Test: `tests/test_bg_worker_wm.py` (nuevo, `unittest`)

**Interfaces:**
- Produces: `parse_job_options(req: dict, img_w: int, img_h: int) -> tuple[str, list[tuple[int,int,int,int]], str]` que devuelve `(watermark, regions, fmt)`; lanza `ValueError("Marca de agua invalida: …")` o `ValueError("Formato invalido: …")`.

- [ ] **Step 1: Write the failing tests**

```python
class ParseJobOptionsTest(unittest.TestCase):
    def test_defaults(self):
        self.assertEqual(bw.parse_job_options({}, 100, 80), ("off", [], "png"))
    def test_clips_and_drops_regions(self):
        req = {"regions": [[-10, -10, 30, 30], [90, 70, 50, 50], [5, 5, 0, 10], "x", [1, 2]]}
        _, regions, _ = bw.parse_job_options(req, 100, 80)
        self.assertEqual(regions, [(0, 0, 20, 20), (90, 70, 10, 10)])
    def test_invalid_values(self):
        with self.assertRaises(ValueError): bw.parse_job_options({"watermark": "magic"}, 10, 10)
        with self.assertRaises(ValueError): bw.parse_job_options({"format": "jpg"}, 10, 10)
```

The test file adds `native-host/` to `sys.path` and does `import bg_worker as bw`.

- [ ] **Step 2: Run, expect FAIL** — `~/.dragimage/venv/bin/python -m unittest tests/test_bg_worker_wm.py -v` → `AttributeError: parse_job_options`.
- [ ] **Step 3: Implement `parse_job_options`.** Allowed values are `watermark ∈ {"off","auto"}` and `format ∈ {"png","svg"}`, compared case-insensitively. Regions are clipped to `[0,w)×[0,h)`, and any region that is malformed or ends up empty is dropped. Cap at 64 regions.
- [ ] **Step 4: Run, expect PASS.**
- [ ] **Step 5: Commit** — `git commit -m "feat(worker): parse watermark/regions/format job options"`

### Task 2: Inpainting por recortes (núcleo, sin modelo real)

**Files:**
- Modify: `native-host/bg_worker.py`
- Test: `tests/test_bg_worker_wm.py`

**Interfaces:**
- Consumes: the region list from Task 1.
- Produces:
  - `group_boxes(boxes: list[tuple], pad: int, gap: int) -> list[tuple]`: merges boxes closer than `gap`, after padding them by `pad`.
  - `inpaint_regions(img: Image.Image, boxes: list[tuple], inpaint_fn) -> Image.Image`, where `inpaint_fn(rgb512: np.ndarray[uint8,512,512,3], mask512: np.ndarray[uint8,512,512]) -> np.ndarray[uint8,512,512,3]`.

- [ ] **Step 1: Write the failing tests**

```python
def fake_fill(rgb, mask):  # pinta de rojo lo enmascarado
    out = rgb.copy(); out[mask > 0] = (255, 0, 0); return out

def test_only_mask_changes_and_alpha_kept(self):
    img = Image.new("RGBA", (300, 200), (10, 20, 30, 128))
    out = bw.inpaint_regions(img, [(250, 150, 50, 50)], fake_fill)
    a, b = np.asarray(img), np.asarray(out)
    self.assertEqual(out.mode, "RGBA"); self.assertEqual(out.size, img.size)
    self.assertTrue((a[:140, :240] == b[:140, :240]).all())   # lejos de la máscara: idéntico
    self.assertEqual(tuple(b[175, 275, :3]), (255, 0, 0))     # centro de la máscara: relleno
    self.assertTrue((b[..., 3] == 128).all())                  # alfa intacto

def test_large_image_crop_is_bounded(self):  # el fn siempre recibe 512x512
    seen = []
    bw.inpaint_regions(Image.new("RGB", (4000, 3000)), [(10, 10, 1500, 80)],
                       lambda r, m: (seen.append(r.shape), r)[1])
    self.assertTrue(seen and all(s == (512, 512, 3) for s in seen))

def test_group_boxes_merges_close(self):
    self.assertEqual(len(bw.group_boxes([(0,0,10,10),(15,0,10,10),(200,200,5,5)], pad=4, gap=8)), 2)
```

- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3: Implement.** For each group, take a square window around the group with context equal to the larger of 2× the group and 512 px, clamped to the image bounds. Resize it to 512, run `inpaint_fn`, resize the result back to the window size, and paste it **only** where the full-resolution mask is set. Feather the mask edge with a 3 px Gaussian blur (`scipy.ndimage.gaussian_filter`). Alpha is not passed through the model; it is copied unchanged.
- [ ] **Step 4: Run, expect PASS.**
- [ ] **Step 5: Commit** — `git commit -m "feat(worker): crop-based masked inpainting core"`

### Task 3: Modelos LaMa y detector + integración en el worker

**Files:**
- Modify: `native-host/bg_worker.py` (constants next to `UPSCAYL_*` at lines ~70-80; `run_worker`; `warmup_models`)
- Test: `tests/test_bg_worker_wm.py`

**Interfaces:**
- Consumes: `parse_job_options` and `inpaint_regions`.
- Produces:
  - `ensure_wm_models(job_id: str) -> bool`
  - `get_lama_fn(cache: dict) -> Callable` (the `inpaint_fn` from Task 2)
  - `detect_text_boxes(img: Image.Image, det_session) -> list[tuple]`
  - `remove_watermark(img, watermark: str, regions: list, cache: dict, job_id: str) -> tuple[Image.Image, str]`. The returned engine is `"wm:auto"`, `"wm:manual"`, `"wm:auto+manual"` or `"wm:none"`.

- [ ] **Step 1: Write the failing tests**

```python
def test_missing_models_fail_cleanly(self):
    with mock.patch.object(bw, "ensure_wm_models", return_value=False):
        with self.assertRaisesRegex(RuntimeError, "Modelo de marca de agua no disponible"):
            bw.remove_watermark(Image.new("RGB", (64, 64)), "auto", [], {}, "j")

def test_off_without_regions_is_noop(self):
    img = Image.new("RGB", (64, 64), (1, 2, 3))
    out, eng = bw.remove_watermark(img, "off", [], {}, "j")
    self.assertIs(out, img); self.assertEqual(eng, "")

def test_exif_rotated_regions_use_transposed_coords(self):
    p = os.path.join(self.tmp, "rot.jpg")
    exif = Image.Exif(); exif[0x0112] = 6
    Image.new("RGB", (200, 100)).save(p, exif=exif)
    img, _ = bw.load_input(p)
    self.assertEqual(img.size, (100, 200))
    _, regions, _ = bw.parse_job_options({"regions": [[0, 150, 100, 50]]}, *img.size)
    self.assertEqual(regions, [(0, 150, 100, 50)])
```

`load_input(path) -> (Image.Image RGBA, dpi)` is the load step of `run_worker` (`Image.open` + `resolve_output_dpi` + `exif_transpose` + `convert("RGBA")`), extracted unchanged. `self.tmp` is a `tempfile.mkdtemp()` created in `setUp`.

- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3: Implement the model and worker wiring.**
  - `WM_MODELS_DIR = ~/.dragimage/models`, plus the two URLs from Global Constraints. Download with `_download_atomic`, and emit `progress` with `stage: "wm_download"` while it runs.
  - LaMa (Carve): inputs are `image` `[1,3,512,512]` float32 in 0–1 and `mask` `[1,1,512,512]` in {0,1}. **Check the output range on the first run** and normalize it to uint8; the Carve export returns 0–255.
  - Detector (PaddleOCR DB v3): resize so the long side is ≤960 and a multiple of 32, with mean `[0.485,0.456,0.406]` and std `[0.229,0.224,0.225]`. Threshold the probability map at 0.3, find connected components with `scipy.ndimage.label`, and drop boxes under 8 px tall. Scale back to the original coordinates.
  - Cache the ONNX sessions in `cache`. Use `bajar_prioridad_windows` as before.
  - In `run_worker`, after loading the image and before `enhance`: call `parse_job_options` and then `remove_watermark`. Emit `progress` with `stage: "watermark"` at 10%, and shift the existing percentages up. Append the engine to `engine` as `wm:…+…`.
  - Add both models to `warmup_models` under the component `"watermark"`.
- [ ] **Step 4: Run, expect PASS.**
- [ ] **Step 5: Manual check with real models** — run `~/.dragimage/venv/bin/python native-host/bg_worker.py --warmup`, then send one JSON line by `echo` with `watermark: "auto"` over an image with visible text. Expected: `done ok:true`, `engine` contains `wm:auto`, and the text is gone. Record the time; it must be ≈1–2 s on CPU.
- [ ] **Step 6: Commit** — `git commit -m "feat(worker): LaMa + PaddleOCR watermark removal"`

### Task 4: Salida SVG con vtracer

**Files:**
- Modify: `native-host/bg_worker.py`, `native-host/requirements.txt` (add `vtracer==1.0.0`), `README.md` (third-party notices: LaMa Apache-2.0, PaddleOCR Apache-2.0, vtracer MIT)
- Test: `tests/test_bg_worker_wm.py`

**Interfaces:**
- Consumes: `fmt` from Task 1.
- Produces: `save_svg(img: Image.Image, svg_path: str) -> None`. When the format is SVG, the `done` event includes `"preview": <png path>` and `"output": <svg path>`.

- [ ] **Step 1: Write the failing test** — `save_svg(Image.new("RGBA",(32,32),(255,0,0,255)), p)` writes a file that starts with `<?xml` or `<svg` and contains `<path`. A second test patches `bw.vtracer = None` and expects `RuntimeError("Vectorizador SVG no disponible (vtracer)")`.
- [ ] **Step 2: Run, expect FAIL.**
- [ ] **Step 3: Implement.** Import vtracer as optional (`try/except ImportError: vtracer = None`), so that the import never blocks the worker. Use the 1.0 API with `colormode="color"` and `filter_speckle=4`, and write the file atomically. In `run_worker`, when `fmt == "svg"`: save the PNG with `save_atomic_png` to `output` with its extension changed to `.png`, then call `save_svg(resultado, output)`, and emit `preview`.
- [ ] **Step 4: Run, expect PASS** — then reinstall dependencies with `install.sh` (or `~/.dragimage/venv/bin/pip install -r native-host/requirements.txt`) and run the tests again.
- [ ] **Step 5: Commit** — `git commit -m "feat(worker): SVG output via vtracer"`

### Task 5: Extensión — ajustes, popup y reenvío al helper

**Files:**
- Modify: `src/utils.js` (`DEFAULT_SETTINGS` and the exports at lines ~10-61 and ~542), `src/popup.html` (two `segmented-control` blocks after `#enhance-mode-control`), `src/popup.js`, `src/background.js` (lines ~86-119, ~195-229, ~261-280, ~383), `src/content.js` (~609-650)
- Test: `tests/utils.test.js`

**Interfaces:**
- Produces:
  - `normalizeWatermarkMode(v) -> "off"|"auto"` and `normalizeOutputFormat(v) -> "png"|"svg"`
  - Settings `watermarkMode: 'off'` and `outputFormat: 'png'`
  - Messages to the helper: `{type:'SET_WATERMARK_MODE', watermarkMode}` and `{type:'SET_OUTPUT_FORMAT', outputFormat}`. Replies: `WATERMARK_MODE_SET` and `OUTPUT_FORMAT_SET`.
  - Events from the helper: `WATERMARK_MODE_CHANGED` and `OUTPUT_FORMAT_CHANGED`
  - `PONG` and `SEND_TO_SHELF`/`STAGED` carry both fields.

- [ ] **Step 1: Write the failing tests** — `normalizeWatermarkMode('AUTO')==='auto'`, `normalizeWatermarkMode(5)==='off'`, `normalizeOutputFormat(' SVG ')==='svg'`, `normalizeOutputFormat('jpg')==='png'`, and `DEFAULT_SETTINGS.watermarkMode==='off'`, `DEFAULT_SETTINGS.outputFormat==='png'`.
- [ ] **Step 2: Run, expect FAIL** — `node --test tests/`
- [ ] **Step 3: Implement.** Copy the existing `bgMode`/`enhanceMode` path one-to-one through popup, background and content. The popup has two segmented controls with `aria-label` "Quitar marca de agua con IA" ("Off" / "Auto") and "Formato de salida" ("PNG" / "SVG"). The `bg-mode-hint` hint also shows when `watermarkMode !== 'off'` or `outputFormat !== 'png'` and AI is not available.
- [ ] **Step 4: Run, expect PASS** — `node --test tests/`, including `native-helper.test.js`.
- [ ] **Step 5: Commit** — `git commit -m "feat(ext): watermark and output format settings"`

### Task 6: macOS — protocolo, menú y caché

**Files:** Modify `native-host/macos/DragImageHelper.swift` (`BgJob` ~186-197; request JSON ~340; `done` handling ~372; menu ~920-950; `startProcessing` ~952-990; host messages ~1060-1175; `currentBgMode` state ~766-783)

**Interfaces:**
- Consumes: the protocol from Tasks 1–4 and the messages from Task 5.
- Produces:
  - `ShelfItem` gains `activeWatermarkMode: String`, `activeOutputFormat: String` and `regions: [[Int]]`.
  - `startProcessing(item:bgMode:enhanceMode:watermarkMode:outputFormat:)`
  - `normalizeWatermarkMode(_:)` and `normalizeOutputFormat(_:)`

- [ ] **Step 1:** `BgJob` sends `watermark`, `regions` and `format`. On `done`, use `preview` (if present) for the thumbnail, and use `output` for the drag.
- [ ] **Step 2:** Context menu: add "Marca de agua: Off/Auto", "Formato: PNG/SVG" and "Marcar marca de agua…" (the last one opens the editor from Task 9; until then it stays disabled). Cache key is `"\(bg)|\(enh)|\(wm)|\(fmt)|\(regions.hashValue)"`. The "nothing to do" shortcut only applies when everything is off/png and there are no regions. Output extension is `.svg` or `.png`, and names get the `_limpia`/`_vector` suffixes.
- [ ] **Step 3:** Handle the host messages `SET_WATERMARK_MODE`/`SET_OUTPUT_FORMAT`, the `*_CHANGED` events, and both fields in `PONG` and staging.
- [ ] **Step 4: Verify** — build following the README (`swiftc` command), then drag a photo with text into the shelf → "Marca de agua: Auto" → the thumbnail shows the cleaned image. Then "Formato: SVG" → dragging into Finder produces a `.svg` that opens in a browser.
- [ ] **Step 5: Commit** — `git commit -m "feat(macos): watermark/SVG options in shelf"`

### Task 7: Windows — protocolo, menú y caché

**Files:** Modify `native-host/DragImageHelper.cs` (`ShelfItem.CachedOutputs` ~2329; request ~752; suffixes ~3030-3045; `BuildCardContextMenu` ~3050; host messages ~930, ~1043-1066; events ~330-345)

Same Interfaces and steps as Task 6, in C#/WinForms: `NormalizeWatermarkMode`, `NormalizeOutputFormat`, `ShelfItem.Regions` (`List<int[]>`), `ToolStripMenuItem` with the same labels. The cache key uses `string.Join(";", regions)`. Verify with the existing Windows build from the README, or, without Windows, check that it compiles with `dotnet build`/`csc` if available; if not, mark it as **not verified** in the commit.

- [ ] Steps 1–4 as in Task 6. **Step 5: Commit** — `git commit -m "feat(windows): watermark/SVG options in shelf"`

### Task 8: Linux — protocolo, menú y caché

**Files:** Modify `native-host/linux/dragimage-helper.c` (struct item ~36; cache ~468, ~824; menu ~732-747; host messages)

Same Interfaces and steps as Task 6, in C/GTK3: `GtkMenuItem` with the same labels; `item->regions` as a `GArray` of `int[4]`; cache key `g_strdup_printf("%s|%s|%s|%s|%u", …, regions_hash)`. Verify by compiling with the command in `install-linux.sh`, if `gtk+-3.0` and `json-glib` are available; if not, mark it as not verified.

- [ ] Steps 1–4 as in Task 6. **Step 5: Commit** — `git commit -m "feat(linux): watermark/SVG options in shelf"`

### Task 9: macOS — editor de rectángulos

**Files:** Modify `native-host/macos/DragImageHelper.swift` (new `final class WatermarkEditorWindow: NSWindow` in the same file, following the existing style)

**Interfaces:**
- Consumes: `ShelfItem.regions` and `startProcessing(...)` from Task 6.
- Produces: `WatermarkEditorWindow(imagePath: String, originalSize: CGSize, existing: [[Int]], onConfirm: ([[Int]]) -> Void)`

- [ ] **Step 1:** Coordinate mapping as a pure function, `viewRectToImageRect(_ r: CGRect, viewImageRect: CGRect, originalSize: CGSize) -> [Int]`. Add an `assert` self-check at startup under `#if DEBUG`: a 100×50 view over a 400×200 original maps `(10,10,20,10)` to `[40,40,80,40]`. Remember that AppKit's Y axis points up.
- [ ] **Step 2:** The window shows the item's current result with aspect fit, plus the existing regions in translucent red. Dragging creates a rectangle and clicking on one removes it. Buttons are "Borrar marcas" and "Cancelar", with Liquid Glass styling like the shelf.
- [ ] **Step 3:** On confirm: `item.regions += new` → `startProcessing` with the item's current modes. Enable the menu entry from Task 6.
- [ ] **Step 4: Verify** — mark a logo the auto mode does not detect → it disappears; mark again on the result → the regions add up and the image is not processed twice (the `engine` shows a single `wm:`).
- [ ] **Step 5: Commit** — `git commit -m "feat(macos): manual watermark region editor"`

### Task 10: Windows — editor de rectángulos

Same as Task 9 in `native-host/DragImageHelper.cs`: a `WatermarkEditorForm : Form` with a `PictureBox` (`SizeMode.Zoom`), mouse drag drawing in `Paint`, and a pure function `ViewRectToImageRect` with a self-check (`Debug.Assert`, same numbers, Y axis pointing down). Commit `feat(windows): manual watermark region editor`. Same verification note as Task 7.

### Task 11: Linux — editor de rectángulos

Same as Task 9 in `native-host/linux/dragimage-helper.c`: a `GtkDialog` with a `GtkDrawingArea` (cairo) and `button-press`/`motion-notify`/`button-release` handlers, and a pure function `view_rect_to_image_rect` with `g_assert` behind `#ifdef DRAGIMAGE_DEBUG`. Commit `feat(linux): manual watermark region editor`. Same verification note as Task 8.

### Task 12: Verificación final

- [ ] `~/.dragimage/venv/bin/python -m unittest tests/test_bg_worker_wm.py -v` and `node --test tests/` → everything PASS.
- [ ] Reinstall on macOS with `install.sh`, then repeat the end-to-end checks from Tasks 3, 4, 6 and 9 with the extension loaded.
- [ ] Update `README.md`: describe the new modes and the first-run download (~210 MB).
- [ ] Commit and `git push`.
