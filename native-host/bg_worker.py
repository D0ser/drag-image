import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.request
import zipfile

# Isolate protocol stdout BEFORE importing rembg/onnxruntime so third-party logs never corrupt JSON lines.
_proto_out = sys.stdout
if hasattr(_proto_out, "reconfigure"):
    try:
        _proto_out.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
if hasattr(sys.stdin, "reconfigure"):
    try:
        sys.stdin.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
sys.stdout = sys.stderr


_last_pct = {}


def emit(obj):
    # El progreso nunca retrocede dentro de un trabajo (las etapas de descarga/carga usan pct fijos bajos).
    if obj.get("event") == "progress":
        obj = {**obj, "pct": max(obj["pct"], _last_pct.get(obj["id"], 0))}
        _last_pct[obj["id"]] = obj["pct"]
    elif obj.get("event") == "done":
        _last_pct.pop(obj.get("id"), None)
    _proto_out.write(json.dumps(obj, ensure_ascii=False) + "\n")
    _proto_out.flush()


if "--check" in sys.argv[1:]:
    try:
        import importlib.util
        required = ("numpy", "onnxruntime", "PIL", "rembg", "scipy")
        missing = [m for m in required if importlib.util.find_spec(m) is None]
        if missing:
            emit({"ok": False, "missing": missing})
            sys.exit(1)
        emit({"ok": True})
        sys.exit(0)
    except Exception as exc:
        emit({"ok": False, "error": str(exc)})
        sys.exit(1)


# --- CONFIGURACION (identica a procesar_blanco.py) ---
MODELO = "isnet-general-use"  # Rapido y preciso (~2-3.5s/foto)
MODO = "auto"                 # "auto" (recomendado) | "estudio" | "recorte"

# Ajustes para Modo Estudio (conserva sombras, tapas translucidas, gotas y reflejos)
MARGEN_BLANCO = 1.5           # 1.0 = conserva gotas ultra tenues | 2.5-3.5 = limpia fondos grises con mas ruido JPEG
PROTEGER_COLOR_PRODUCTO = 0.65  # 0.0-1.0: conserva el color exacto dentro del producto sin crear bordes

# Ajustes de respaldo para Modo Recorte (solo fondos complejos: mesa, habitacion, colores, oscuros)
ALPHA_MIN = 85.0
ALPHA_MAX = 225.0
COMPRESION_PNG = 5            # PNG 100% sin perdida (5 = buen balance velocidad/peso)
MIN_OUTPUT_DPI = 150          # Evita que Photoshop escale 96ppp -> 150ppp al colocar en mesa de trabajo

# Configuracion de Photo Enhancer local (NCNN Vulkan GPU + fallback ONNX)
ENHANCE_MODELS = {
    "1x": ("1x-SuperScale_SPAN.onnx", 1),
    "2x": ("2xNomosUni_compact_otf_medium.onnx", 2),
    "4x": ("4xNomos8k_span_otf_weak_fp32_opset17.onnx", 4),
}
ENHANCE_BASE_URL = "https://huggingface.co/notaneimu/onnx-image-models/resolve/main/"
ENHANCE_CACHE_DIR = os.path.join(os.path.expanduser("~"), ".dragimage", "models")

UPSCAYL_DIR = os.path.join(os.path.expanduser("~"), ".dragimage", "ncnn")
UPSCAYL_EXE = os.path.join(UPSCAYL_DIR, "upscayl-bin.exe" if sys.platform == "win32" else "upscayl-bin")
UPSCAYL_MODELS_DIR = os.path.join(UPSCAYL_DIR, "models")
UPSCAYL_ZIP_URLS = {
    "win32": "https://github.com/upscayl/upscayl-ncnn/releases/download/20251207-174704/upscayl-bin-20251207-174704-windows.zip",
    "darwin": "https://github.com/upscayl/upscayl-ncnn/releases/download/20251207-174704/upscayl-bin-20251207-174704-macos.zip",
    "linux": "https://github.com/upscayl/upscayl-ncnn/releases/download/20251207-174704/upscayl-bin-20251207-174704-linux.zip",
}
UPSCAYL_MODEL_NAME = "high-fidelity-4x"
UPSCAYL_MODEL_BASE_URL = "https://raw.githubusercontent.com/upscayl/upscayl/main/resources/models/"

WM_MODELS_DIR = os.path.join(os.path.expanduser("~"), ".dragimage", "models")
WM_LAMA_URL = "https://huggingface.co/Carve/LaMa-ONNX/resolve/main/lama_fp32.onnx"
WM_DET_URL = "https://huggingface.co/monkt/paddleocr-onnx/resolve/main/detection/v3/det.onnx"
WM_LAMA_PATH = os.path.join(WM_MODELS_DIR, "lama_fp32.onnx")
WM_DET_PATH = os.path.join(WM_MODELS_DIR, "paddleocr_det_v3.onnx")
WM_MAX_AUTO_GROUPS = 8  # ~2 s por grupo en CPU: sin tope, una foto con mucho texto tardaria minutos
WM_MAX_REGIONS = 4000  # los trazos de pincel llegan como muchos cuadrados pequeños
WM_PAD = 8  # el borde difuminado de inpaint_regions (~50 %) cae sobre el fondo, no sobre la marca


def get_upscayl_platform_key():
    if sys.platform == "win32":
        return "win32"
    if sys.platform == "darwin":
        return "darwin"
    if sys.platform.startswith("linux"):
        return "linux"
    return None

MAX_OUTPUT_SIDE = 6144
TILE_SIZE = 192
TILE_PAD = 16
# ---------------------

os.environ["ORT_LOGGING_LEVEL"] = "3"
hilos_cpu = max(1, (os.cpu_count() or 4) - 2)
os.environ["OMP_NUM_THREADS"] = str(hilos_cpu)

import numpy as np
import onnxruntime as ort
from PIL import Image, ImageFilter, ImageOps
from rembg import new_session, remove
try:
    import vtracer
except ImportError:
    vtracer = None
from scipy.ndimage import gaussian_filter, binary_dilation, binary_fill_holes, find_objects, label as nd_label

_cached_gpu_id = None


def bajar_prioridad_windows():
    if os.name == "nt":
        try:
            import ctypes
            BELOW_NORMAL_PRIORITY_CLASS = 0x00004000
            handle = ctypes.windll.kernel32.GetCurrentProcess()
            ctypes.windll.kernel32.SetPriorityClass(handle, BELOW_NORMAL_PRIORITY_CLASS)
        except Exception:
            pass


def box_filter(img: np.ndarray, r: int) -> np.ndarray:
    if r <= 0:
        return img.astype(np.float32)
    h, w = img.shape
    p = np.pad(img, ((r, r), (r, r)), mode="edge")
    s = np.zeros((h + 2 * r + 1, w + 2 * r + 1), dtype=np.float64)
    s[1:, 1:] = p.cumsum(axis=0).cumsum(axis=1)
    win = 2 * r + 1
    out = s[win:, win:] - s[:-win, win:] - s[win:, :-win] + s[:-win, :-win]
    return (out / (win * win)).astype(np.float32)


def rellenar_huecos_interiores(mascara_raw: np.ndarray, rgb_f: np.ndarray) -> np.ndarray:
    """Rellena solo rendijas especulares angostas sobre superficies claras/translucidas."""
    h, w = mascara_raw.shape
    fg = mascara_raw >= 110.0
    fg_area = int(np.count_nonzero(fg))
    if fg_area == 0:
        return mascara_raw

    filled = binary_fill_holes(fg)
    huecos = filled & (~fg)
    if not np.any(huecos):
        return mascara_raw

    labeled, num_features = nd_label(huecos)
    if num_features == 0:
        return mascara_raw

    max_hole_area = max(180, int(0.004 * fg_area))
    max_thickness = max(16, int(0.03 * min(h, w)))
    counts = np.bincount(labeled.ravel())
    slices = find_objects(labeled)

    out = mascara_raw.copy()
    lum = None

    for idx in range(1, num_features + 1):
        area = int(counts[idx])
        if area == 0 or area > max_hole_area:
            continue
        sl = slices[idx - 1]
        if sl is None:
            continue
        ys, xs = sl
        bh = ys.stop - ys.start
        bw = xs.stop - xs.start
        if min(bh, bw) > max_thickness:
            continue

        y0 = max(0, ys.start - 4)
        y1 = min(h, ys.stop + 4)
        x0 = max(0, xs.start - 4)
        x1 = min(w, xs.stop + 4)

        comp_crop = labeled[y0:y1, x0:x1] == idx
        fg_crop = fg[y0:y1, x0:x1]
        ring = binary_dilation(comp_crop, iterations=3) & fg_crop
        if not np.any(ring):
            continue

        if lum is None:
            lum = 0.299 * rgb_f[:, :, 0] + 0.587 * rgb_f[:, :, 1] + 0.114 * rgb_f[:, :, 2]

        if float(np.median(lum[y0:y1, x0:x1][ring])) >= 180.0:
            out[y0:y1, x0:x1][comp_crop] = 255.0

    return out


def _download_atomic(url: str, dst_path: str):
    os.makedirs(os.path.dirname(dst_path), exist_ok=True)
    tmp_dl = dst_path + ".part"
    try:
        # timeout por lectura: una descarga atascada falla en vez de colgar el worker o el instalador
        with urllib.request.urlopen(url, timeout=60) as resp, open(tmp_dl, "wb") as f:
            shutil.copyfileobj(resp, f)
        os.replace(tmp_dl, dst_path)
    finally:
        if os.path.exists(tmp_dl):
            try:
                os.remove(tmp_dl)
            except Exception:
                pass


def ensure_upscayl_ready(job_id: str) -> bool:
    plat = get_upscayl_platform_key()
    zip_url = UPSCAYL_ZIP_URLS.get(plat)
    if not zip_url:
        return False

    need_exe = not os.path.exists(UPSCAYL_EXE)
    param_path = os.path.join(UPSCAYL_MODELS_DIR, UPSCAYL_MODEL_NAME + ".param")
    bin_path = os.path.join(UPSCAYL_MODELS_DIR, UPSCAYL_MODEL_NAME + ".bin")
    need_model = (not os.path.exists(param_path)) or (not os.path.exists(bin_path))

    if not need_exe and not need_model:
        return True

    try:
        emit({"event": "progress", "id": job_id, "stage": "downloading_model", "pct": 8})
        if need_exe:
            os.makedirs(UPSCAYL_DIR, exist_ok=True)
            zip_path = os.path.join(UPSCAYL_DIR, "upscayl-bin.zip")
            _download_atomic(zip_url, zip_path)
            try:
                with zipfile.ZipFile(zip_path) as zf:
                    for member in zf.namelist():
                        base = os.path.basename(member)
                        if not base:
                            continue
                        low = base.lower()
                        is_bin = (
                            (plat == "win32" and low.endswith((".exe", ".dll")))
                            or (plat != "win32" and (base == "upscayl-bin" or ".so" in low or low.endswith(".dylib")))
                        )
                        if is_bin:
                            target = os.path.join(UPSCAYL_DIR, base)
                            tmp_bin = target + ".part"
                            with open(tmp_bin, "wb") as out_f:
                                out_f.write(zf.read(member))
                            os.replace(tmp_bin, target)
                            if plat != "win32":
                                os.chmod(target, 0o755)
            finally:
                if os.path.exists(zip_path):
                    try:
                        os.remove(zip_path)
                    except Exception:
                        pass

        if not os.path.exists(param_path):
            _download_atomic(UPSCAYL_MODEL_BASE_URL + UPSCAYL_MODEL_NAME + ".param", param_path)
        if not os.path.exists(bin_path):
            _download_atomic(UPSCAYL_MODEL_BASE_URL + UPSCAYL_MODEL_NAME + ".bin", bin_path)

        return os.path.exists(UPSCAYL_EXE) and os.path.exists(param_path) and os.path.exists(bin_path)
    except Exception:
        return False


def detect_best_vulkan_gpu() -> str:
    global _cached_gpu_id
    if _cached_gpu_id is not None:
        return _cached_gpu_id

    if sys.platform == "darwin":
        _cached_gpu_id = "auto"
        return _cached_gpu_id

    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0x08000000) if os.name == "nt" else 0
    tmp_dir = tempfile.mkdtemp(prefix="dragimg_gpu_")
    try:
        probe_in = os.path.join(tmp_dir, "p.png")
        probe_out = os.path.join(tmp_dir, "o.png")
        Image.new("RGB", (16, 16), (128, 128, 128)).save(probe_in, "PNG")
        proc = subprocess.run(
            [
                UPSCAYL_EXE,
                "-i", probe_in,
                "-o", probe_out,
                "-m", UPSCAYL_MODELS_DIR,
                "-n", UPSCAYL_MODEL_NAME,
                "-s", "4",
                "-t", "32",
                "-v",
            ],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            creationflags=flags,
            timeout=20,
        )
        gpus = []
        for line in (proc.stderr or "").splitlines():
            m = re.match(r"^\[(\d+)\s+([^\]]+)\]", line.strip())
            if m:
                gpus.append((m.group(1), m.group(2).lower()))

        for gid, gname in gpus:
            if any(tok in gname for tok in ("nvidia", "geforce", "rtx", "gtx", "quadro", "radeon", "amd")):
                _cached_gpu_id = gid
                return _cached_gpu_id
        _cached_gpu_id = "auto"
    except Exception:
        _cached_gpu_id = "auto"
    finally:
        shutil.rmtree(tmp_dir, ignore_errors=True)
    return _cached_gpu_id


def enhance_with_upscayl_ncnn(
    rgb_u8: np.ndarray,
    target_scale: int,
    target_size: tuple,
    job_id: str,
    pct_start: int,
    pct_end: int,
) -> Image.Image:
    if not ensure_upscayl_ready(job_id):
        raise RuntimeError("upscayl-ncnn no disponible")

    gpu_id = detect_best_vulkan_gpu()
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0x08000000) if os.name == "nt" else 0
    tmp_dir = tempfile.mkdtemp(prefix="dragimg_ncnn_")
    try:
        tmp_in = os.path.join(tmp_dir, "in.png")
        tmp_out = os.path.join(tmp_dir, "out.png")
        Image.fromarray(rgb_u8, mode="RGB").save(tmp_in, "PNG", compress_level=1)

        cmd = [
            UPSCAYL_EXE,
            "-i", tmp_in,
            "-o", tmp_out,
            "-m", UPSCAYL_MODELS_DIR,
            "-n", UPSCAYL_MODEL_NAME,
            "-z", "4",
            "-s", str(target_scale),
            "-t", "0",
            "-f", "png",
        ]
        if gpu_id != "auto":
            cmd.extend(["-g", gpu_id])

        emit({"event": "progress", "id": job_id, "stage": "enhance", "pct": pct_start})
        proc = subprocess.Popen(
            cmd,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            errors="replace",
            creationflags=flags,
        )

        last_pct = pct_start
        stderr_lines = []
        if proc.stderr is not None:
            for raw_line in proc.stderr:
                sline = raw_line.strip()
                if not sline:
                    continue
                stderr_lines.append(sline)
                m = re.match(r"^(\d+(?:\.\d+)?)%?$", sline)
                if m:
                    val = min(100.0, max(0.0, float(m.group(1))))
                    cur_pct = pct_start + int(((pct_end - pct_start) * val) / 100.0)
                    if cur_pct - last_pct >= 4 or val >= 99.9:
                        last_pct = cur_pct
                        emit({"event": "progress", "id": job_id, "stage": "enhance", "pct": cur_pct})

        rc = proc.wait()
        if rc != 0 or not os.path.exists(tmp_out):
            tail = " | ".join(stderr_lines[-4:]) if stderr_lines else f"exit={rc}"
            raise RuntimeError(f"upscayl-ncnn fallo: {tail}")

        with Image.open(tmp_out) as raw_out:
            out_img = raw_out.convert("RGB")
        if out_img.size != target_size:
            out_img = out_img.resize(target_size, Image.Resampling.LANCZOS)
        return out_img
    finally:
        shutil.rmtree(tmp_dir, ignore_errors=True)


def get_enhancer_session(scale_key: str, cache_dict: dict, job_id: str):
    if scale_key in cache_dict:
        return cache_dict[scale_key]

    filename, scale = ENHANCE_MODELS[scale_key]
    os.makedirs(ENHANCE_CACHE_DIR, exist_ok=True)
    model_path = os.path.join(ENHANCE_CACHE_DIR, filename)

    if not os.path.exists(model_path):
        emit({"event": "progress", "id": job_id, "stage": "downloading_model", "pct": 8})
        _download_atomic(ENHANCE_BASE_URL + filename, model_path)

    emit({"event": "progress", "id": job_id, "stage": "loading_enhancer", "pct": 12})
    opts = ort.SessionOptions()
    opts.intra_op_num_threads = hilos_cpu
    opts.log_severity_level = 3
    sess = ort.InferenceSession(model_path, sess_options=opts, providers=["CPUExecutionProvider"])
    cache_dict[scale_key] = (sess, scale)
    return sess, scale


def enhance_rgb_tiled(
    rgb_u8: np.ndarray,
    session,
    scale: int,
    job_id: str,
    pct_start: int,
    pct_end: int,
) -> np.ndarray:
    h, w, _ = rgb_u8.shape
    padded = np.pad(rgb_u8, ((TILE_PAD, TILE_PAD), (TILE_PAD, TILE_PAD), (0, 0)), mode="reflect")
    out = np.empty((h * scale, w * scale, 3), dtype=np.uint8)

    inp_name = session.get_inputs()[0].name
    out_name = session.get_outputs()[0].name

    ys = list(range(0, h, TILE_SIZE))
    xs = list(range(0, w, TILE_SIZE))
    total_tiles = max(1, len(ys) * len(xs))
    done_tiles = 0
    last_pct = -1
    pad_out = TILE_PAD * scale

    for y0 in ys:
        y1 = min(h, y0 + TILE_SIZE)
        th = (y1 - y0) * scale
        for x0 in xs:
            x1 = min(w, x0 + TILE_SIZE)
            tw = (x1 - x0) * scale

            tile = padded[y0 : y1 + 2 * TILE_PAD, x0 : x1 + 2 * TILE_PAD]
            inp_tensor = np.ascontiguousarray(tile.astype(np.float32).transpose(2, 0, 1)[None, ...] / 255.0)
            y = session.run([out_name], {inp_name: inp_tensor})[0][0]
            y_u8 = (np.clip(y, 0.0, 1.0).transpose(1, 2, 0) * 255.0 + 0.5).astype(np.uint8)
            out[y0 * scale : y1 * scale, x0 * scale : x1 * scale] = y_u8[
                pad_out : pad_out + th, pad_out : pad_out + tw
            ]

            done_tiles += 1
            cur_pct = pct_start + int(((pct_end - pct_start) * done_tiles) / total_tiles)
            if cur_pct - last_pct >= 4 or done_tiles == total_tiles:
                last_pct = cur_pct
                emit({"event": "progress", "id": job_id, "stage": "enhance", "pct": cur_pct})

    return out


def enhance_pil_image(
    img_rgba: Image.Image,
    enhance_mode: str,
    sr_sessions: dict,
    job_id: str,
    pct_start: int,
    pct_end: int,
):
    w, h = img_rgba.size
    req_scale = ENHANCE_MODELS[enhance_mode][1]

    target_w = w * req_scale
    target_h = h * req_scale
    if max(target_w, target_h) > MAX_OUTPUT_SIDE:
        fit = MAX_OUTPUT_SIDE / float(max(target_w, target_h))
        target_w = max(1, int(round(target_w * fit)))
        target_h = max(1, int(round(target_h * fit)))

    alpha_ch = img_rgba.getchannel("A")
    alpha_arr = np.asarray(alpha_ch, dtype=np.uint8)
    has_alpha = bool(alpha_arr.min() < 255)

    rgb_u8 = np.asarray(img_rgba.convert("RGB"), dtype=np.uint8).copy()
    if has_alpha and np.any(alpha_arr > 0) and np.any(alpha_arr == 0):
        fg_mask = (alpha_arr > 0).astype(np.float32)
        den = box_filter(fg_mask, r=4)
        bleed = (alpha_arr == 0) & (den > 0.02)
        if np.any(bleed):
            rgb_f = rgb_u8.astype(np.float32)
            for c in range(3):
                num = box_filter(rgb_f[:, :, c] * fg_mask, r=4)
                rgb_u8[bleed, c] = np.clip(num[bleed] / den[bleed], 0.0, 255.0).astype(np.uint8)

    out_img = None
    enh_engine = enhance_mode
    if enhance_mode in ("2x", "4x"):
        try:
            out_img = enhance_with_upscayl_ncnn(
                rgb_u8,
                req_scale,
                (target_w, target_h),
                job_id,
                pct_start,
                pct_end,
            )
            enh_engine = f"hifi_{enhance_mode}"
        except Exception:
            out_img = None

    if out_img is None:
        sess, scale = get_enhancer_session(enhance_mode, sr_sessions, job_id)
        out_rgb = enhance_rgb_tiled(rgb_u8, sess, scale, job_id, pct_start, pct_end)
        out_img = Image.fromarray(out_rgb, mode="RGB")
        if out_img.size != (target_w, target_h):
            out_img = out_img.resize((target_w, target_h), Image.Resampling.LANCZOS)
        enh_engine = f"onnx_{enhance_mode}"

    if has_alpha:
        alpha_resized = alpha_ch.resize(out_img.size, Image.Resampling.LANCZOS)
        out_rgba = out_img.convert("RGBA")
        out_rgba.putalpha(alpha_resized)
        return out_rgba, enh_engine

    return out_img.convert("RGBA"), enh_engine


def estimar_plano_estudio(rgb_f: np.ndarray, mascara_raw: np.ndarray, forzar: bool = False):
    h, w, _ = rgb_f.shape
    step = max(1, min(h, w) // 250)
    rgb_s = rgb_f[::step, ::step]
    mask_s = mascara_raw[::step, ::step]
    hs, ws = mask_s.shape

    bg_cand = mask_s < 15.0
    n_bg = int(np.count_nonzero(bg_cand))
    if n_bg < 80:
        return None

    min_rgb_s = np.min(rgb_s, axis=2)
    non_white = bg_cand & (min_rgb_s < 254.0)
    n_nw = int(np.count_nonzero(non_white))

    if n_nw < max(40, int(0.08 * n_bg)):
        return np.full((h, w, 3), 255.0, dtype=np.float32)

    lum_s = 0.299 * rgb_s[:, :, 0] + 0.587 * rgb_s[:, :, 1] + 0.114 * rgb_s[:, :, 2]
    lum_nw = lum_s[non_white]

    claros = lum_nw >= 180.0
    if not forzar and (np.mean(claros) < 0.65):
        return None

    lum_eval = lum_nw[claros] if np.count_nonzero(claros) >= 40 else lum_nw
    bins = np.arange(160.0, 256.0, 2.0)
    hist, edges = np.histogram(lum_eval, bins=bins)
    if hist.max() == 0:
        return None
    idx_max = int(np.argmax(hist))
    lum_mode = 0.5 * (edges[idx_max] + edges[idx_max + 1])

    inliers = non_white & (np.abs(lum_s - lum_mode) <= 16.0)
    n_in = int(np.count_nonzero(inliers))
    if n_in < 40:
        return None

    med_rgb = np.median(rgb_s[inliers], axis=0).astype(np.float32)
    mad_lum = float(np.median(np.abs(lum_s[inliers] - lum_mode)))
    frac_uniforme = float(np.mean(np.abs(lum_nw - lum_mode) <= 38.0))
    saturacion = float(np.max(med_rgb) - np.min(med_rgb))

    if not forzar:
        if lum_mode < 190.0 or saturacion > 26.0 or frac_uniforme < 0.70 or mad_lum > 7.5:
            return None

    ys, xs = np.where(inliers)
    xn = (xs.astype(np.float64) / max(1, ws - 1)) * 2.0 - 1.0
    yn = (ys.astype(np.float64) / max(1, hs - 1)) * 2.0 - 1.0
    A = np.column_stack([xn, yn, np.ones_like(xn)])
    vals = rgb_s[inliers].astype(np.float64)

    coefs, _, _, _ = np.linalg.lstsq(A, vals, rcond=None)
    res = vals - (A @ coefs)
    max_res = np.max(np.abs(res), axis=1)
    mad_res = float(np.median(max_res))
    keep = max_res <= max(3.5, 2.5 * mad_res)

    if np.count_nonzero(keep) >= 30:
        coefs, _, _, _ = np.linalg.lstsq(A[keep], vals[keep], rcond=None)
        res_final = vals[keep] - (A[keep] @ coefs)
        mad_final = float(np.median(np.abs(res_final)))
    else:
        mad_final = mad_res

    x_full = np.linspace(-1.0, 1.0, w, dtype=np.float32)
    y_full = np.linspace(-1.0, 1.0, h, dtype=np.float32)
    b_map = np.empty((h, w, 3), dtype=np.float32)

    margen = float(np.clip(MARGEN_BLANCO + 1.5 * mad_final, 1.2, 4.5))
    for c in range(3):
        a_c, b_c, c_c = coefs[:, c]
        plano = a_c * x_full[None, :] + b_c * y_full[:, None] + c_c
        plano = np.clip(plano, med_rgb[c] - 14.0, min(255.0, med_rgb[c] + 14.0))
        b_map[:, :, c] = np.maximum(plano - margen, 175.0)

    return b_map


def procesar_modo_estudio(
    rgb_f: np.ndarray,
    mascara_raw: np.ndarray,
    b_eff: np.ndarray,
    transparente: bool = False,
) -> Image.Image:
    h, w, _ = rgb_f.shape

    # 1. Normalizacion fotometrica continua (identica al resultado blanco actual)
    img_norm = np.clip(rgb_f * (255.0 / b_eff), 0.0, 255.0)

    # 2. Proteccion suave del color interior del producto
    if PROTEGER_COLOR_PRODUCTO > 0.0:
        r_erode = max(4, min(h, w) // 160)
        r_feath = max(6, min(h, w) // 100)
        fg_solido = (mascara_raw >= 230.0).astype(np.float32)

        nucleo = (box_filter(fg_solido, r_erode) >= 0.999).astype(np.float32)
        peso = box_filter(box_filter(nucleo, r_feath), r_feath) * float(PROTEGER_COLOR_PRODUCTO)
        w3 = peso[:, :, None]
        comp = np.clip(rgb_f * w3 + img_norm * (1.0 - w3), 0.0, 255.0)
    else:
        comp = img_norm

    if not transparente:
        return Image.fromarray(comp.astype(np.uint8), mode="RGB")

    # 3. Descomposicion exacta a RGBA: objeto opaco + sombra/gotas semitransparentes sin linea blanca
    alpha_obj = box_filter(np.clip((mascara_raw - 110.0) / 115.0, 0.0, 1.0), 1)
    alpha_min = 1.0 - (np.min(comp, axis=2) / 255.0)
    alpha = np.maximum(alpha_obj, alpha_min)
    alpha = np.where(alpha < 0.015, 0.0, np.clip(alpha, 0.0, 1.0))

    a3 = alpha[:, :, None]
    denom = np.maximum(a3, 1e-4)
    fg = np.where(a3 > 0.0, np.clip((comp - 255.0 * (1.0 - a3)) / denom, 0.0, 255.0), 0.0)

    rgba = np.dstack([fg.astype(np.uint8), np.clip(alpha * 255.0, 0.0, 255.0).astype(np.uint8)])
    return Image.fromarray(rgba, mode="RGBA")


def procesar_modo_recorte(
    rgb_f: np.ndarray,
    mascara_raw: np.ndarray,
    transparente: bool = False,
) -> Image.Image:
    m = np.clip((mascara_raw - ALPHA_MIN) / max(1.0, (ALPHA_MAX - ALPHA_MIN)), 0.0, 1.0)
    m_img = Image.fromarray((m * 255.0).astype(np.uint8), mode="L")
    m_img = m_img.filter(ImageFilter.MinFilter(3)).filter(ImageFilter.GaussianBlur(0.5))
    alpha = np.asarray(m_img, dtype=np.float32) / 255.0

    core_u8 = m_img.filter(ImageFilter.MinFilter(3))
    core = (np.asarray(core_u8, dtype=np.float32) / 255.0) >= 0.96
    borde = (alpha > 0.0) & (~core)

    rgb_limpio = rgb_f.copy()
    if np.any(borde) and np.any(core):
        peso = core.astype(np.float32)
        den = box_filter(peso, r=3)
        valido = borde & (den > 0.05)
        if np.any(valido):
            for c in range(3):
                num = box_filter(rgb_f[:, :, c] * peso, r=3)
                rgb_limpio[valido, c] = np.clip(num[valido] / den[valido], 0.0, 255.0)

    if transparente:
        alpha_clean = np.where(alpha < 0.015, 0.0, alpha)
        rgb_out = np.where(alpha_clean[:, :, None] > 0.0, rgb_limpio, 0.0)
        rgba = np.dstack([
            np.clip(rgb_out, 0.0, 255.0).astype(np.uint8),
            np.clip(alpha_clean * 255.0, 0.0, 255.0).astype(np.uint8),
        ])
        return Image.fromarray(rgba, mode="RGBA")

    a3 = alpha[:, :, None]
    comp = rgb_limpio * a3 + 255.0 * (1.0 - a3)
    return Image.fromarray(np.clip(comp, 0.0, 255.0).astype(np.uint8), mode="RGB")


def resolve_output_dpi(raw_info: dict):
    dpi = raw_info.get("dpi") if isinstance(raw_info, dict) else None
    if isinstance(dpi, (tuple, list)) and len(dpi) >= 2:
        try:
            dx = max(MIN_OUTPUT_DPI, int(round(float(dpi[0]))))
            dy = max(MIN_OUTPUT_DPI, int(round(float(dpi[1]))))
            return (dx, dy)
        except Exception:
            pass
    return (MIN_OUTPUT_DPI, MIN_OUTPUT_DPI)


def save_atomic_png(resultado: Image.Image, output_path: str, dpi=(MIN_OUTPUT_DPI, MIN_OUTPUT_DPI)):
    out_dir = os.path.dirname(output_path)
    if out_dir:
        os.makedirs(out_dir, exist_ok=True)
    tmp_path = output_path + ".tmp.png"
    resultado.save(tmp_path, "PNG", compress_level=COMPRESION_PNG, dpi=dpi)
    os.replace(tmp_path, output_path)


SVG_MAX_SIDE = 1024


def save_svg(img: Image.Image, svg_path: str):
    if vtracer is None:
        raise RuntimeError("Vectorizador SVG no disponible (vtracer)")
    rgba = img.convert("RGBA")
    ow, oh = rgba.size
    # vectorizar a <=1024 px de lado largo (3000x2000 tarda ~52 s); el SVG se muestra al tamano original
    scale = min(1.0, SVG_MAX_SIDE / max(ow, oh))
    if scale < 1.0:
        rgba = rgba.resize((max(1, round(ow * scale)), max(1, round(oh * scale))), Image.LANCZOS)
    cfg = vtracer.Config(mode="spline", filter_speckle=4)
    svg = vtracer.convert_pixels(rgba.tobytes(), rgba.width, rgba.height, cfg)
    svg = re.sub(r'(<svg\b[^>]*?) width="\d+" height="\d+"',
                 lambda m: f'{m.group(1)} width="{ow}" height="{oh}" viewBox="0 0 {rgba.width} {rgba.height}"',
                 svg, count=1)
    tmp_path = svg_path + ".tmp"
    with open(tmp_path, "w", encoding="utf-8") as f:
        f.write(svg)
    os.replace(tmp_path, svg_path)


def group_boxes(boxes, pad: int, gap: int):
    """Expande cada (x, y, w, h) por pad y fusiona las que quedan a menos de gap entre si."""
    gs = [[x - pad, y - pad, x + w + pad, y + h + pad] for x, y, w, h in boxes]
    merged = True
    while merged:
        merged = False
        for i in range(len(gs)):
            for j in range(i + 1, len(gs)):
                a, b = gs[i], gs[j]
                if a[0] - gap < b[2] and b[0] - gap < a[2] and a[1] - gap < b[3] and b[1] - gap < a[3]:
                    gs[i] = [min(a[0], b[0]), min(a[1], b[1]), max(a[2], b[2]), max(a[3], b[3])]
                    del gs[j]
                    merged = True
                    break
            if merged:
                break
    return [(x0, y0, x1 - x0, y1 - y0) for x0, y0, x1, y1 in gs]


def inpaint_regions(img, boxes, inpaint_fn, on_group=None):
    """Rellena las cajas (x, y, w, h) trabajando en recortes de 512x512; fuera de la mascara nada cambia."""
    W, H = img.size
    arr = np.array(img.convert("RGBA"))
    mask = np.zeros((H, W), dtype=bool)
    for x, y, w, h in boxes:
        mask[max(y, 0):max(y + h, 0), max(x, 0):max(x + w, 0)] = True
    # Una caja por zona conectada: miles de cuadrados de pincel se agrupan sin el coste cuadratico de group_boxes.
    lab, _ = nd_label(mask)
    comps = [(s[1].start, s[0].start, s[1].stop - s[1].start, s[0].stop - s[0].start) for s in find_objects(lab) if s]
    groups = group_boxes(comps, pad=8, gap=32)
    for i, (gx, gy, gw, gh) in enumerate(groups):
        if on_group:
            on_group(i, len(groups))
        side = max(2 * max(gw, gh), 512)
        ww, wh = min(side, W), min(side, H)
        x0 = min(max(gx + gw // 2 - ww // 2, 0), W - ww)
        y0 = min(max(gy + gh // 2 - wh // 2, 0), H - wh)
        # Solo la mascara de este grupo: otra caja dentro de la ventana se rellenaria de nuevo pegada al borde.
        m = np.zeros((wh, ww), dtype=bool)
        sy, sx = slice(max(gy - y0, 0), max(gy + gh - y0, 0)), slice(max(gx - x0, 0), max(gx + gw - x0, 0))
        m[sy, sx] = mask[y0:y0 + wh, x0:x0 + ww][sy, sx]
        if not m.any():
            continue
        rgb = arr[y0:y0 + wh, x0:x0 + ww, :3]
        rgb512 = np.asarray(Image.fromarray(rgb).resize((512, 512), Image.BILINEAR))
        # BOX en float: cualquier pixel cubierto sobrevive al reducir (NEAREST borraria lineas finas).
        m512 = (np.asarray(Image.fromarray(m.astype(np.float32)).resize((512, 512), Image.BOX)) > 0).astype(np.uint8) * 255
        res = inpaint_fn(rgb512, m512)
        res = np.asarray(Image.fromarray(np.ascontiguousarray(res)).resize((ww, wh), Image.BICUBIC))
        # Difuminado de 3 px solo hacia dentro de la mascara: fuera, cada pixel queda identico.
        a = (gaussian_filter(m.astype(np.float32), 3) * m)[..., None]
        mixed = np.rint(rgb * (1 - a) + res * a).astype(np.uint8)
        arr[y0:y0 + wh, x0:x0 + ww, :3] = np.where(m[..., None], mixed, rgb)
    out = Image.fromarray(arr)
    return out if img.mode == "RGBA" else out.convert(img.mode)


def parse_job_options(req: dict, img_w: int, img_h: int):
    """Valida watermark/regions/format de la peticion; regions como (x, y, w, h) recortadas a la imagen."""
    watermark = str(req.get("watermark") or "off").lower()
    if watermark not in ("off", "auto"):
        raise ValueError(f"Marca de agua invalida: {watermark}")
    fmt = str(req.get("format") or "png").lower()
    if fmt not in ("png", "svg"):
        raise ValueError(f"Formato invalido: {fmt}")
    regions = []
    raw = req.get("regions")
    for r in raw if isinstance(raw, list) else []:
        if not isinstance(r, (list, tuple)):
            continue
        try:
            x, y, w, h = (int(v) for v in r)
        except (TypeError, ValueError, OverflowError):
            continue
        x0, y0 = max(x, 0), max(y, 0)
        x1, y1 = min(x + w, img_w), min(y + h, img_h)
        if x1 > x0 and y1 > y0:
            regions.append((x0, y0, x1 - x0, y1 - y0))
    return watermark, regions[:WM_MAX_REGIONS], fmt


def ensure_wm_models(job_id: str) -> bool:
    try:
        for url, path in ((WM_DET_URL, WM_DET_PATH), (WM_LAMA_URL, WM_LAMA_PATH)):
            if not os.path.exists(path):
                emit({"event": "progress", "id": job_id, "stage": "wm_download", "pct": 10})
                _download_atomic(url, path)
        return True
    except Exception as exc:
        raise RuntimeError(f"Modelo de marca de agua no disponible: {exc}") from exc


def _wm_session(cache: dict, key: str, path: str):
    if key not in cache:
        opts = ort.SessionOptions()
        opts.intra_op_num_threads = hilos_cpu
        opts.log_severity_level = 3
        cache[key] = ort.InferenceSession(path, sess_options=opts, providers=["CPUExecutionProvider"])
    return cache[key]


def get_lama_fn(cache: dict):
    sess = _wm_session(cache, "wm_lama", WM_LAMA_PATH)

    def lama(rgb512, mask512):
        image = (rgb512.astype(np.float32) / 255.0).transpose(2, 0, 1)[None]
        mask = (mask512 > 0).astype(np.float32)[None, None]
        out = sess.run(None, {"image": image, "mask": mask})[0][0].transpose(1, 2, 0)
        return np.clip(np.rint(out), 0, 255).astype(np.uint8)  # Carve ya devuelve 0-255 (verificado)

    return lama


def detect_text_boxes(img: Image.Image, det_session) -> list:
    """Cajas (x, y, w, h) de texto con el detector DB de PaddleOCR, en coordenadas de img."""
    W, H = img.size
    k = min(1.0, 960 / max(W, H))
    w32, h32 = (max(32, int(round(v * k / 32)) * 32) for v in (W, H))
    x = np.asarray(img.convert("RGB").resize((w32, h32), Image.BILINEAR), dtype=np.float32) / 255.0
    x = ((x - (0.485, 0.456, 0.406)) / (0.229, 0.224, 0.225)).astype(np.float32).transpose(2, 0, 1)[None]
    prob = det_session.run(None, {det_session.get_inputs()[0].name: x})[0][0, 0]
    sx, sy = W / w32, H / h32
    boxes = []
    for sl in find_objects(nd_label(prob > 0.3)[0]):
        y0, y1 = int(sl[0].start * sy), int(np.ceil(sl[0].stop * sy))
        x0, x1 = int(sl[1].start * sx), int(np.ceil(sl[1].stop * sx))
        w, h = x1 - x0, y1 - y0
        if h >= 8:
            # DB predice el nucleo encogido del texto: se expande como el "unclip" de PaddleOCR (ratio 1.5).
            d = int(round(w * h * 1.5 / (2 * (w + h))))
            boxes.append((max(x0 - d, 0), max(y0 - d, 0), min(x1 + d, W) - max(x0 - d, 0), min(y1 + d, H) - max(y0 - d, 0)))
    return boxes


def _pad_box(b, W, H):
    x, y, w, h = b
    x0, y0 = max(x - WM_PAD, 0), max(y - WM_PAD, 0)
    return (x0, y0, min(x + w + WM_PAD, W) - x0, min(y + h + WM_PAD, H) - y0)


def _largest_groups(boxes, limit=WM_MAX_AUTO_GROUPS):
    """Deja solo las cajas de los `limit` grupos (como los de inpaint_regions) de mayor area."""
    groups = sorted(group_boxes(boxes, pad=8, gap=32), key=lambda g: g[2] * g[3], reverse=True)[:limit]
    inside = lambda b, g: g[0] <= b[0] and g[1] <= b[1] and b[0] + b[2] <= g[0] + g[2] and b[1] + b[3] <= g[1] + g[3]
    return [b for b in boxes if any(inside(b, g) for g in groups)]


def remove_watermark(img, watermark: str, regions: list, cache: dict, job_id: str):
    if watermark != "auto" and not regions:
        return img, ""
    if not ensure_wm_models(job_id):
        raise RuntimeError("Modelo de marca de agua no disponible: revisa tu conexion a internet")
    W, H = img.size
    boxes = [_pad_box(b, W, H) for b in regions]
    if watermark == "auto":
        boxes += _largest_groups([_pad_box(b, W, H) for b in detect_text_boxes(img, _wm_session(cache, "wm_det", WM_DET_PATH))])
    parts = [n for n, on in (("auto", watermark == "auto"), ("manual", bool(regions))) if on]
    engine = "wm:" + "+".join(parts)
    if not boxes:
        return img, "wm:none"

    def on_group(i, n):
        emit({"event": "progress", "id": job_id, "stage": "watermark", "pct": 10 + 10 * i // n})

    return inpaint_regions(img, boxes, get_lama_fn(cache), on_group), engine


def load_input(path):
    with Image.open(path) as raw:
        out_dpi = resolve_output_dpi(raw.info)
        img = ImageOps.exif_transpose(raw).convert("RGBA")
    return img, out_dpi


def run_worker():
    bajar_prioridad_windows()
    rembg_session = None
    sr_sessions = {}
    wm_cache = {}
    emit({"event": "ready", "model": MODELO})

    for raw_line in sys.stdin:
        line = raw_line.strip()
        if not line:
            continue

        try:
            req = json.loads(line)
        except Exception as exc:
            emit({"event": "done", "id": "", "ok": False, "error": f"JSON invalido: {exc}"})
            continue

        cmd = req.get("cmd", "")
        if cmd == "ping":
            emit({"event": "pong"})
            continue
        if cmd == "quit":
            emit({"event": "bye"})
            break

        job_id = str(req.get("id", ""))
        input_path = str(req.get("input", ""))
        output_path = str(req.get("output", ""))
        mode = str(req.get("mode", "original")).strip().lower()
        enhance = str(req.get("enhance", "off")).strip().lower()

        if mode not in ("original", "white", "transparent"):
            emit({"event": "done", "id": job_id, "ok": False, "error": f"Modo invalido: {mode}"})
            continue
        if enhance not in ("off", "1x", "2x", "4x"):
            emit({"event": "done", "id": job_id, "ok": False, "error": f"Mejora invalida: {enhance}"})
            continue

        t0 = time.time()
        try:
            img, out_dpi = load_input(input_path)
            watermark, regions, fmt = parse_job_options(req, *img.size)
            if watermark != "off" or regions:
                emit({"event": "progress", "id": job_id, "stage": "watermark", "pct": 10})
            img, wm_engine = remove_watermark(img, watermark, regions, wm_cache, job_id)

            has_input_alpha = bool(np.asarray(img.getchannel("A"), dtype=np.uint8).min() < 255)

            enh_engine = ""
            if enhance != "off":
                pct_end = 65 if mode != "original" else 92
                img, enh_engine = enhance_pil_image(img, enhance, sr_sessions, job_id, pct_start=20, pct_end=pct_end)

            if mode in ("white", "transparent"):
                if rembg_session is None:
                    emit({
                        "event": "progress",
                        "id": job_id,
                        "stage": "loading_model",
                        "pct": 15 if enhance == "off" else 66,
                    })
                    rembg_session = new_session(MODELO)

                emit({
                    "event": "progress",
                    "id": job_id,
                    "stage": "mask",
                    "pct": 30 if enhance == "off" else 72,
                })

                rgb_f = np.asarray(img.convert("RGB"), dtype=np.float32)
                m_img = remove(img, session=rembg_session, only_mask=True).convert("L")
                if m_img.size != img.size:
                    m_img = m_img.resize(img.size, Image.Resampling.LANCZOS)
                mascara_raw = rellenar_huecos_interiores(np.asarray(m_img, dtype=np.float32), rgb_f)

                emit({
                    "event": "progress",
                    "id": job_id,
                    "stage": "compose",
                    "pct": 75 if enhance == "off" else 90,
                })

                b_eff = None
                if MODO in ("auto", "estudio"):
                    b_eff = estimar_plano_estudio(rgb_f, mascara_raw, forzar=(MODO == "estudio"))

                transparente = mode == "transparent"
                if b_eff is not None:
                    resultado = procesar_modo_estudio(rgb_f, mascara_raw, b_eff, transparente=transparente)
                    bg_engine = "estudio"
                else:
                    resultado = procesar_modo_recorte(rgb_f, mascara_raw, transparente=transparente)
                    bg_engine = "recorte"

                engine = f"{bg_engine}+{enh_engine}" if enhance != "off" else bg_engine
            else:
                resultado = img if has_input_alpha else img.convert("RGB")
                engine = enh_engine if enhance != "off" else "original"

            if wm_engine:
                engine = f"{wm_engine}+{engine}"
            extra = {}
            if fmt == "svg":
                png_path = os.path.splitext(output_path)[0] + ".png"
                save_atomic_png(resultado, png_path, dpi=out_dpi)
                save_svg(resultado, output_path)
                extra["preview"] = png_path
            else:
                save_atomic_png(resultado, output_path, dpi=out_dpi)
            emit({
                "event": "done",
                "id": job_id,
                "ok": True,
                "output": output_path,
                **extra,
                "engine": engine,
                "elapsed": round(time.time() - t0, 2),
            })
        except Exception as exc:
            emit({"event": "done", "id": job_id, "ok": False, "error": str(exc)})


def warmup_models():
    ok = True
    try:
        new_session(MODELO)
    except Exception as exc:
        ok = False
        emit({"event": "warmup", "component": "rembg", "ok": False, "error": str(exc)})
    try:
        upscayl_ok = ensure_upscayl_ready("warmup")
        if not upscayl_ok:
            ok = False
    except Exception as exc:
        ok = False
        emit({"event": "warmup", "component": "upscayl", "ok": False, "error": str(exc)})
    try:
        ensure_wm_models("warmup")
    except Exception as exc:
        ok = False
        emit({"event": "warmup", "component": "watermark", "ok": False, "error": str(exc)})
    emit({"event": "warmup_done", "ok": ok})
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    if "--warmup" in sys.argv[1:]:
        warmup_models()
    else:
        run_worker()
