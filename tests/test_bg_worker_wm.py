import os
import sys
import unittest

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


if __name__ == "__main__":
    unittest.main()
