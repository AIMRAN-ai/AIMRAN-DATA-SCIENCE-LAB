"""Preview of the formats the lab can't read without the engine."""

import os
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from fastapi.testclient import TestClient
import pandas as pd

from main import app


class TablePreview(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        env = patch.dict(os.environ, AIMRAN_DATA_DIR=temp.name)
        env.start()
        self.addCleanup(env.stop)
        self.client = TestClient(app)
        self.addCleanup(self.client.close)
        self.frame = pd.DataFrame(
            {
                "day": pd.to_datetime(["2026-01-02", None, "2026-01-04"]),
                "n": [1, 2, 3],
                "city": ["Pune", None, "Delhi"],
            }
        )

    def preview(self, name, status=200, rows=2):
        r = self.client.post(
            "/api/tables/preview", json={"dataset_path": name, "rows": rows}
        )
        self.assertEqual(r.status_code, status, r.text)
        return r.json()

    def test_excel_and_parquet(self):
        self.frame.to_excel(self.root / "a.xlsx", index=False)
        self.frame.to_parquet(self.root / "a.parquet")
        for name in ("a.xlsx", "a.parquet"):
            info = self.preview(name)
            self.assertEqual(info["columns"], ["day", "n", "city"])
            self.assertEqual(
                info["rows"], [["2026-01-02T00:00:00", "1", "Pune"], ["", "2", ""]]
            )
            self.assertEqual(info["total_rows"], 3)

    def test_outside_and_damaged_files_are_refused(self):
        self.preview("../a.xlsx", status=403)
        self.preview("missing.xlsx", status=404)
        (self.root / "bad.xlsx").write_text("not a workbook")
        self.assertIn("Excel", self.preview("bad.xlsx", status=422)["detail"])


if __name__ == "__main__":
    unittest.main()
