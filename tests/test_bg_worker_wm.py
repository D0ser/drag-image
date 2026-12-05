import os
import re
import sys
import tempfile
import unittest
from unittest import mock

import numpy as np
from PIL import Image

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "native-host"))
import bg_worker as bw


class ParseJobOptionsTest(unittest.TestCase):
    def test_defaults(self):
        self.assertEqual(bw.parse_job_options({}, 100, 80), ("off", [], "png"))

    def test_clips_and_drops_regions(self):
        req = {"regions": [[-10, -10, 30, 30], [90, 70, 50, 50], [5, 5, 0, 10], "x", [1, 2]]}
        _, regions, _ = bw.parse_job_options(req, 100, 80)
        self.assertEqual(regions, [(0, 0, 20, 20), (90, 70, 10, 10)])

    def test_invalid_values(self):
        with self.assertRaises(ValueError):
            bw.parse_job_options({"watermark": "magic"}, 10, 10)
        with self.assertRaises(ValueError):
            bw.parse_job_options({"format": "jpg"}, 10, 10)

    def test_case_insensitive_and_cap(self):
        wm, regions, fmt = bw.parse_job_options(
            {"watermark": "AUTO", "format": "SVG", "regions": [[0, 0, 1, 1]] * 5000}, 10, 10)
        self.assertEqual((wm, fmt, len(regions)), ("auto", "svg", bw.WM_MAX_REGIONS))

    def test_infinity_digit_string_and_cap_after_filter(self):
        req = {"regions": [[float("inf"), 0, 5, 5], "1234"] + [[0, 0, 0, 0]] * 70 + [[1, 1, 2, 2]]}
        _, regions, _ = bw.parse_job_options(req, 10, 10)
        self.assertEqual(regions, [(1, 1, 2, 2)])


def fake_fill(rgb, mask):  # pinta de rojo lo enmascarado
    out = rgb.copy()
    out[mask > 0] = (255, 0, 0)
    return out


class InpaintRegionsTest(unittest.TestCase):
    def test_only_mask_changes_and_alpha_kept(self):
        img = Image.new("RGBA", (300, 200), (10, 20, 30, 128))
        out = bw.inpaint_regions(img, [(250, 150, 50, 50)], fake_fill)
        a, b = np.asarray(img), np.asarray(out)
        self.assertEqual(out.mode, "RGBA")
        self.assertEqual(out.size, img.size)
        self.assertTrue((a[:140, :240] == b[:140, :240]).all())
        self.assertEqual(tuple(b[175, 275, :3]), (255, 0, 0))
        self.assertTrue((b[..., 3] == 128).all())

    def test_large_image_crop_is_bounded(self):
        seen = []
        bw.inpaint_regions(Image.new("RGB", (4000, 3000)), [(10, 10, 1500, 80)],
                           lambda r, m: (seen.append(r.shape), r)[1])
        self.assertTrue(seen and all(s == (512, 512, 3) for s in seen))

    def test_small_image_and_edge_box(self):
        img = Image.new("RGB", (100, 60), (1, 2, 3))
        out = bw.inpaint_regions(img, [(0, 0, 20, 10), (80, 50, 20, 10)], fake_fill)
        b = np.asarray(out)
        self.assertEqual(out.size, (100, 60))
        self.assertGreater(b[5, 10, 0], 200)  # caja fina: el difuminado interior no llega al 100 %
        self.assertGreater(b[55, 90, 0], 200)
        self.assertEqual(tuple(b[30, 50]), (1, 2, 3))

    def test_pixels_outside_box_identical_even_if_fn_changes_everything(self):
        rng = np.random.default_rng(0)
        img = Image.fromarray(rng.integers(0, 255, (200, 300, 4), dtype=np.uint8), "RGBA")
        out = bw.inpaint_regions(img, [(100, 80, 40, 30)], lambda r, m: 255 - r)
        a, b = np.asarray(img).copy(), np.asarray(out).copy()
        a[80:110, 100:140] = b[80:110, 100:140] = 0
        self.assertTrue((a == b).all())

    def test_thin_box_survives_downscale(self):
        seen = []
        bw.inpaint_regions(Image.new("RGB", (3000, 3000)), [(100, 1000, 1500, 3)],
                           lambda r, m: (seen.append(int((m > 0).sum())), r)[1])
        self.assertTrue(seen and seen[0] > 0)

    def test_brush_stroke_of_many_dabs_is_one_group(self):
        # trazo diagonal de pincel: 300 cuadrados solapados -> un solo grupo, y rapido
        dabs = [(100 + 3 * i, 100 + 2 * i, 12, 12) for i in range(300)]
        calls = []
        out = bw.inpaint_regions(Image.new("RGB", (1200, 800), (1, 2, 3)), dabs,
                                 lambda r, m: (calls.append(1), fake_fill(r, m))[1])
        b = np.asarray(out)
        self.assertEqual(len(calls), 1)
        self.assertGreater(b[106, 106, 0], 200)
        self.assertEqual(tuple(b[700, 100]), (1, 2, 3))

    def test_window_only_inpaints_its_own_group(self):
        masks = []
        bw.inpaint_regions(Image.new("RGB", (1000, 100)), [(10, 40, 400, 20), (700, 40, 20, 20)],
                           lambda r, m: (masks.append(m.copy()), r)[1])
        # la ventana del primer grupo (x 0-832) contiene la caja de x=700 (col ~431 en 512) pero no debe tocarla
        self.assertEqual(int(masks[0][:, 425:450].sum()), 0)

    def test_group_boxes_merges_close(self):
        self.assertEqual(len(bw.group_boxes([(0, 0, 10, 10), (15, 0, 10, 10), (200, 200, 5, 5)], pad=4, gap=8)), 2)


class RemoveWatermarkTest(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()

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

    def test_manual_regions_padded_and_engine(self):
        seen = {}
        def fake_inpaint(img, boxes, fn, on_group=None):
            seen["boxes"] = boxes
            return img
        with mock.patch.object(bw, "ensure_wm_models", return_value=True), \
             mock.patch.object(bw, "get_lama_fn", return_value=None), \
             mock.patch.object(bw, "inpaint_regions", side_effect=fake_inpaint):
            _, eng = bw.remove_watermark(Image.new("RGB", (100, 100)), "off", [(2, 50, 10, 10)], {}, "j")
        self.assertEqual(eng, "wm:manual")
        self.assertEqual(seen["boxes"], [(0, 42, 20, 26)])

    def test_auto_groups_capped_largest_kept_manual_always(self):
        calls, events = [], []
        detected = [(40 + (i % 6) * 400, 40 + (i // 6) * 400, 20 + i, 20) for i in range(30)]
        manual = [(2950, 2950, 10, 10)]
        with mock.patch.object(bw, "ensure_wm_models", return_value=True), \
             mock.patch.object(bw, "_wm_session", return_value=None), \
             mock.patch.object(bw, "detect_text_boxes", return_value=detected), \
             mock.patch.object(bw, "get_lama_fn", return_value=lambda r, m: (calls.append(1), r)[1]), \
             mock.patch.object(bw, "emit", side_effect=events.append):
            _, eng = bw.remove_watermark(Image.new("RGB", (3000, 3000)), "auto", manual, {}, "j")
        self.assertEqual(eng, "wm:auto+manual")
        self.assertEqual(len(calls), 9)  # 8 grupos automaticos + 1 manual
        pcts = [e["pct"] for e in events if e.get("stage") == "watermark"]
        self.assertEqual(len(pcts), 9)
        self.assertEqual(pcts, sorted(pcts)); self.assertTrue(10 <= pcts[0] and pcts[-1] < 20)
        kept = bw._largest_groups([bw._pad_box(b, 3000, 3000) for b in detected])
        self.assertEqual(sorted(b[2] for b in kept), [20 + 16 + i for i in range(22, 30)])

    def test_model_error_includes_reason(self):
        with mock.patch.object(bw.os.path, "exists", return_value=False), \
             mock.patch.object(bw, "_download_atomic", side_effect=OSError("sin red")), \
             mock.patch.object(bw, "emit"):
            with self.assertRaisesRegex(RuntimeError, "^Modelo de marca de agua no disponible: .*sin red"):
                bw.remove_watermark(Image.new("RGB", (64, 64)), "auto", [], {}, "j")

    def test_detect_text_boxes_scales_back(self):
        class FakeDet:
            def get_inputs(self):
                return [mock.Mock(name="x")]
            def run(self, _, feed):
                (x,) = feed.values()
                _, _, h, w = x.shape
                self.shape = (h, w)
                p = np.zeros((1, 1, h, w), np.float32)
                p[0, 0, 100:120, 200:400] = 0.9  # texto
                p[0, 0, 300:303, 10:50] = 0.9    # ruido bajo 8 px
                return [p]
        det = FakeDet()
        boxes = bw.detect_text_boxes(Image.new("RGB", (1920, 1080)), det)
        self.assertEqual(det.shape, (544, 960))
        self.assertEqual(len(boxes), 1)
        x, y, w, h = boxes[0]
        # nucleo ~(400, 198, 400, 40) expandido por el unclip d = 400*40*1.5/880 ~ 27
        self.assertAlmostEqual(x, 373, delta=3); self.assertAlmostEqual(y, 171, delta=3)
        self.assertAlmostEqual(w, 454, delta=4); self.assertAlmostEqual(h, 94, delta=4)


class DownloadAtomicTest(unittest.TestCase):
    def test_stalled_download_raises_and_leaves_no_file(self):
        import socket
        class Stalled:
            def __init__(self):
                self.n = 0
            def __enter__(self):
                return self
            def __exit__(self, *a):
                return False
            def read(self, *a):
                self.n += 1
                if self.n == 1:
                    return b"partial"
                raise socket.timeout("timed out")
        d = tempfile.mkdtemp()
        dst = os.path.join(d, "m", "model.onnx")
        with mock.patch.object(bw.urllib.request, "urlopen", return_value=Stalled()) as uo:
            with self.assertRaises(socket.timeout):
                bw._download_atomic("https://example.invalid/m", dst)
        self.assertEqual(uo.call_args.kwargs.get("timeout"), 60)
        self.assertEqual(os.listdir(os.path.dirname(dst)), [])

    def test_success_writes_atomically(self):
        import io
        d = tempfile.mkdtemp()
        dst = os.path.join(d, "x.bin")
        with mock.patch.object(bw.urllib.request, "urlopen", return_value=io.BytesIO(b"data")):
            bw._download_atomic("https://example.invalid/x", dst)
        self.assertEqual(open(dst, "rb").read(), b"data")
        self.assertEqual(os.listdir(d), ["x.bin"])


class EmitProgressTest(unittest.TestCase):
    def test_progress_never_goes_backwards(self):
        import io, json
        buf = io.StringIO()
        with mock.patch.object(bw, "_proto_out", buf):
            for pct in (10, 10, 8, 12, 30):
                bw.emit({"event": "progress", "id": "p", "stage": "s", "pct": pct})
            bw.emit({"event": "done", "id": "p", "ok": True})
            bw.emit({"event": "progress", "id": "p", "stage": "s", "pct": 5})
        got = [json.loads(l).get("pct") for l in buf.getvalue().splitlines()]
        self.assertEqual(got, [10, 10, 10, 12, 30, None, 5])


class SaveSvgTest(unittest.TestCase):
    def test_writes_svg_with_paths(self):
        with tempfile.TemporaryDirectory() as d:
            p = os.path.join(d, "a.svg")
            img = Image.new("RGBA", (32, 32), (0, 0, 0, 0))
            img.paste((255, 0, 0, 255), (4, 4, 28, 28))
            bw.save_svg(img, p)
            txt = open(p, encoding="utf-8").read()
            self.assertTrue(txt.lstrip().startswith(("<?xml", "<svg")))
            self.assertIn("<path", txt)
            self.assertEqual(os.listdir(d), ["a.svg"])

    def _root(self, size):
        with tempfile.TemporaryDirectory() as d:
            p = os.path.join(d, "a.svg")
            img = Image.new("RGBA", size, (0, 0, 255, 255))
            img.paste((255, 0, 0, 255), (size[0] // 4, size[1] // 4, size[0] // 2, size[1] // 2))
            bw.save_svg(img, p)
            return re.search(r"<svg\b[^>]*>", open(p, encoding="utf-8").read()).group(0)

    def test_large_image_downscaled_keeps_original_size(self):
        root = self._root((3000, 2000))
        self.assertIn('width="3000" height="2000"', root)
        self.assertIn('viewBox="0 0 1024 683"', root)

    def test_small_image_not_upscaled(self):
        root = self._root((32, 32))
        self.assertIn('width="32" height="32"', root)
        self.assertIn('viewBox="0 0 32 32"', root)

    def test_missing_vtracer(self):
        with mock.patch.object(bw, "vtracer", None):
            with self.assertRaisesRegex(RuntimeError, "Vectorizador SVG no disponible"):
                bw.save_svg(Image.new("RGB", (4, 4)), "/nonexistent/x.svg")


if __name__ == "__main__":
    unittest.main()
