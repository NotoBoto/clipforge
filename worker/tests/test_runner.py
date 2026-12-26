import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

WORKER = Path(__file__).resolve().parents[1]


class RunnerTest(unittest.TestCase):
    """RUN-4: the contract with the engine, through real processes."""

    def call(self, module: str, *args: str) -> subprocess.CompletedProcess:
        return subprocess.run(
            [sys.executable, "-X", "utf8", "-m", module, *args],
            check=False,
            cwd=WORKER,
            capture_output=True,
            text=True,
            encoding="utf-8",
        )

    def fake(self, **job) -> tuple[subprocess.CompletedProcess, Path]:
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        out, file = Path(folder.name, "out.txt"), Path(folder.name, "job.json")
        file.write_text(json.dumps({"out": str(out), **job}), encoding="utf-8")
        return self.call("tests.fake_worker", "fake", str(file)), out

    def test_work_reports_progress_and_writes_the_result(self):
        done, out = self.fake(do="work")
        self.assertEqual(done.returncode, 0, done.stderr)
        self.assertEqual(done.stdout.splitlines()[1:], [f'{{"done": {n}, "total": 3}}' for n in (1, 2, 3)])
        self.assertEqual(out.read_text(encoding="utf-8"), "готово")

    def test_failure_names_the_type_and_the_place_but_not_the_text(self):  # LOG-2
        done, _ = self.fake(do="fail")
        self.assertEqual(done.returncode, 1)
        self.assertRegex(done.stderr, r"ValueError at .*fake_worker\.py:\d+ run")
        self.assertNotIn("secret", done.stderr + done.stdout)

    def test_wrong_arguments(self):
        for args in ([], ["fake"], ["no-such-step", "job.json"]):
            self.assertEqual(self.call("clipforge_worker", *args).returncode, 2, args)


if __name__ == "__main__":
    unittest.main()
