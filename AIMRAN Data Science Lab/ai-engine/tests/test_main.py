import importlib
import os
import unittest
from unittest.mock import patch

from fastapi.testclient import TestClient

import main


class EditionTests(unittest.TestCase):
    """The engine reads its edition once, at the start, so each test starts it again."""

    def start(self, **environment):
        kept = {k: v for k, v in os.environ.items() if k not in ("AIMRAN_MANAGED", "AIMRAN_PIPE")}
        with patch.dict(os.environ, kept | environment, clear=True):
            client = TestClient(importlib.reload(main).app)
        self.addCleanup(importlib.reload, main)
        self.addCleanup(client.close)
        return client

    def test_the_packaged_edition_says_that_it_runs_no_scripts(self):
        for name in ("AIMRAN_MANAGED", "AIMRAN_PIPE"):
            client = self.start(**{name: "1"})
            self.assertIs(client.get("/health").json()["managed"], True)
            self.assertEqual(client.post("/api/code/execute", json={"code": "print(1)"}).status_code, 404)

    def test_the_other_edition_runs_them(self):
        client = self.start()
        self.assertIs(client.get("/health").json()["managed"], False)
        self.assertEqual(client.post("/api/code/execute", json={"code": "print(1)"}).status_code, 200)


if __name__ == "__main__":
    unittest.main()
