import os
import sys
import unittest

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
            {"watermark": "AUTO", "format": "SVG", "regions": [[0, 0, 1, 1]] * 100}, 10, 10)
        self.assertEqual((wm, fmt, len(regions)), ("auto", "svg", 64))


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

    def test_group_boxes_merges_close(self):
        self.assertEqual(len(bw.group_boxes([(0, 0, 10, 10), (15, 0, 10, 10), (200, 200, 5, 5)], pad=4, gap=8)), 2)


if __name__ == "__main__":
    unittest.main()
