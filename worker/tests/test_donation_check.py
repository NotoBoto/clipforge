"""DON-6: the conclusion of tools/stage02/donation_check.py; here because CI runs the Python tests of this folder."""

import hashlib
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools" / "stage02"))
import donation_check


class DonationCheckTest(unittest.TestCase):
    def test_DON_6_a_short_list_is_never_passed(self):
        result = donation_check.judged([True] * 9, True)
        self.assertEqual(result, "not measured, fewer than 10 in the list")
        self.assertEqual(donation_check.verdict(True, result), "DON-6 NOT passed")

    def test_DON_6_part_2(self):
        for found, listed, known, passed in ((8, 10, True, True), (7, 10, True, False), (9, 10, False, False)):
            result = donation_check.judged([True] * found + [False] * (listed - found), known)
            self.assertEqual(result == "passed", passed, (found, listed, known))
        for listed in (0, 7, 10):
            self.assertIn("NOT passed", donation_check.judged([False] * listed, False))

    def test_DON_6_part_3_is_always_left(self):
        self.assertEqual(donation_check.verdict(False, "passed"), "DON-6 NOT passed")
        for first in (True, None):
            self.assertIn("not decided yet", donation_check.verdict(first, "passed"))

    def test_DON_6_another_list_is_refused(self):
        with tempfile.TemporaryDirectory() as folder:
            file = Path(folder, "listed.json")
            file.write_bytes(b'{"foreign": []}')
            with mock.patch.object(donation_check, "LISTED", file):
                self.assertRaises(SystemExit, donation_check.listed)
                known = hashlib.sha256(file.read_bytes()).hexdigest()
                with mock.patch.object(donation_check, "LISTED_SHA256", known):
                    self.assertEqual(donation_check.listed(), {"foreign": []})


if __name__ == "__main__":
    unittest.main()
