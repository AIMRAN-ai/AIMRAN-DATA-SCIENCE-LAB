"""Charts must be right, and the code people are given must draw the same picture."""

import base64
import io
import os
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from fastapi.testclient import TestClient
import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt
import pandas as pd

from main import app


class ChartTests(unittest.TestCase):
    def setUp(self):
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        env = patch.dict(os.environ, {"AIMRAN_DATA_DIR": folder.name})
        env.start()
        self.addCleanup(env.stop)
        self.client = TestClient(app)
        self.frame = pd.DataFrame(
            {
                "day": ["2026-01-03", "2026-01-01", "2026-01-02", "2026-01-01"],
                "city": ["Pune", "Delhi", "Pune", "Goa"],
                'the "price"': [10.0, 20, 30, 40],
                "rooms": [1, 2, 3, None],
            }
        )
        self.frame.to_csv(self.root / "in.csv", index=False)

    def chart(self, kind, source="in.csv", status=200, **more):
        reply = self.client.post(
            "/api/visualization/generate",
            json={"dataset_path": str(self.root / source), "chart_type": kind, **more},
        )
        self.assertEqual(reply.status_code, status, reply.text)
        return reply.json()

    def axes(self, result):
        """Run the code that came with a chart, check it draws the same picture, and return its axes."""
        scope = {}
        picture = io.BytesIO()
        with matplotlib.rc_context(), patch.object(plt, "show"):
            matplotlib.rc_file_defaults()
            exec(result["python_code"], scope)
            scope["fig"].savefig(picture, format="png", dpi=100, bbox_inches="tight")
        plt.close(scope["fig"])
        self.assertEqual(picture.getvalue(), base64.b64decode(result["figure_base64"]))
        return scope["fig"].axes

    def test_the_code_draws_the_same_picture(self):
        price = 'the "price"'
        for kind, more in (
            ("scatter", {"x_column": price, "y_column": "rooms"}),
            ("line", {"x_column": "day", "y_column": price}),
            ("bar", {"x_column": "city", "y_column": price}),
            ("histogram", {"x_column": price, "options": {"bins": 5}}),
            ("box", {}),
            ("heatmap", {}),
            ("correlation", {"title": 'Say "hi"'}),
        ):
            with self.subTest(kind):
                self.axes(self.chart(kind, **more))

    def test_the_code_reads_every_format(self):
        self.frame.to_csv(self.root / "in.tsv", index=False, sep="\t")
        self.frame.to_json(self.root / "in.json", orient="records")
        self.frame.to_parquet(self.root / "in.parquet")
        self.frame.to_excel(self.root / "in.xlsx", index=False)
        for ext in ("tsv", "json", "parquet", "xlsx"):
            with self.subTest(ext):
                self.axes(self.chart("histogram", source="in." + ext, x_column="rooms"))

    def test_bars_combine_repeated_categories_and_say_how(self):
        price = 'the "price"'
        ax = self.axes(self.chart("bar", x_column="city", y_column=price))[0]
        self.assertEqual([p.get_height() for p in ax.patches], [20, 20, 40])
        self.assertEqual(ax.get_ylabel(), f"Average of {price}")
        ax = self.axes(
            self.chart(
                "bar", x_column="city", y_column=price, options={"aggregate": "sum"}
            )
        )[0]
        self.assertEqual([p.get_height() for p in ax.patches], [40, 20, 40])
        self.assertEqual(ax.get_ylabel(), f"Sum of {price}")
        ax = self.axes(
            self.chart("bar", x_column="city", options={"aggregate": "count"})
        )[0]
        self.assertEqual([p.get_height() for p in ax.patches], [2, 1, 1])

    def test_lines_run_in_date_order(self):
        ax = self.axes(self.chart("line", x_column="day", y_column="rooms"))[0]
        self.assertEqual(list(ax.lines[0].get_ydata()), [2, 3, 1])

    def test_no_correlation_has_a_neutral_colour(self):
        for kind in ("heatmap", "correlation"):
            limits = self.axes(self.chart(kind))[0].collections[0].get_clim()
            self.assertEqual(limits, (-1, 1))

    def test_each_box_has_its_own_scale(self):
        axes = self.axes(self.chart("box"))
        self.assertEqual(
            [a.get_xticklabels()[0].get_text() for a in axes], ['the "price"', "rooms"]
        )

    def test_large_values_have_separators_and_years_do_not(self):
        pd.DataFrame({"year": [2025, 2026], "sales": [20000, 40000]}).to_csv(
            self.root / "years.csv", index=False
        )
        ax = self.axes(
            self.chart("scatter", source="years.csv", x_column="year", y_column="sales")
        )[0]
        self.assertEqual(ax.yaxis.get_major_formatter()(20000), "20,000")
        ax = self.axes(
            self.chart("scatter", source="years.csv", x_column="sales", y_column="year")
        )[0]
        self.assertNotIn(",", ax.yaxis.get_major_formatter()(2026))

    def test_large_scatter_charts_are_sampled_and_say_so(self):
        pd.DataFrame({"a": range(30000), "b": range(30000)}).to_csv(
            self.root / "big.csv", index=False
        )
        result = self.chart("scatter", source="big.csv", x_column="a", y_column="b")
        self.assertIn("20,000 of 30,000 rows", self.axes(result)[0].get_title(loc="left"))

    def test_says_in_numbers_what_it_shows(self):
        pd.DataFrame(
            {
                "day": [f"2026-01-{n + 1:02}" for n in range(50)][:31] + [None] * 19,
                "n": range(50),
                "down": [-2 * n for n in range(50)],
                "same": 7,
                "city": ["Pune", "Goa"] * 25,
                "sold": [1234567.5 if n % 2 else n for n in range(50)],
            }
        ).to_csv(self.root / "in.csv", index=False)

        def says(kind, x=None, y=None, **more):
            return self.chart(kind, x_column=x, y_column=y, **more)["summary"]

        self.assertTrue(says("scatter", "n", "down").startswith("n and down: correlation -1.00 over 50 rows. "))
        self.assertTrue(says("scatter", "day", "n").startswith("day and n: correlation 1.00 over 31 rows. "))
        self.assertEqual(says("scatter", "n", "same"), "n and same: 50 rows. That is too little variety for a correlation.")
        self.assertEqual(says("bar", "city", "n"), "Average of n by city: Pune 24, Goa 25.")
        self.assertEqual(says("bar", "city", "sold", options={"aggregate": "max"}), "Highest of sold by city: Pune 48, Goa 1234568.")
        self.assertEqual(
            says("line", "n", "down"),
            "down by n: 50 points from 0 to 49. The first is 0, the last -98, the lowest -98 at 49 and the highest 0 at 0.",
        )
        spread = "n: 50 values from 0 to 49. Their average is 24.5, and a quarter are below 12.25, half below 24.5, three quarters below 36.75."
        self.assertEqual(says("histogram", "n"), spread)
        self.assertEqual(says("box", columns=["n"]), spread)
        self.assertTrue(says("heatmap", columns=["n", "down"]).startswith("n and down: correlation -1.00 over 50 rows. "))

    def test_names_the_strongest_links_first(self):
        n = pd.Series(range(60))
        table = pd.DataFrame({f"c{i}": n * (i % 3) + (n * (7 + i)) % 11 for i in range(9)})
        table.to_csv(self.root / "in.csv", index=False)
        lines = self.chart("correlation")["summary"].splitlines()
        self.assertEqual((len(lines), lines[0]), (21, "The 20 strongest of 36 pairs:"))
        strength = [abs(float(line.split("correlation ")[1].split(" over")[0])) for line in lines[1:]]
        self.assertEqual(strength, sorted(strength, reverse=True))
        self.assertEqual(sum("no straight-line link" in line for line in lines), 1)

    def test_mistakes_are_explained(self):
        pd.DataFrame({"id": range(100), "n": range(100)}).to_csv(
            self.root / "many.csv", index=False
        )
        for kind, more, words in (
            ("bar", {"x_column": "town", "y_column": "rooms"}, "no column called 'town'"),
            ("bar", {"y_column": "rooms"}, "x_column"),
            ("bar", {"x_column": "day", "y_column": "city"}, "city holds text"),
            ("scatter", {"x_column": "city", "y_column": "rooms"}, "city holds text"),
            ("histogram", {"x_column": "city"}, "city holds text"),
            ("histogram", {"x_column": "rooms", "options": {"bins": 0}}, "bins"),
            ("bar", {"x_column": "city", "y_column": "rooms", "options": {"aggregate": "x"}}, "aggregate"),
            ("bar", {"source": "many.csv", "x_column": "id", "y_column": "n"}, "100 different values"),
            ("pie", {}, "scatter, line, bar, histogram, box, heatmap, correlation"),
        ):
            with self.subTest(kind=kind, **more):
                self.assertIn(words, self.chart(kind, status=422, **more)["detail"])
        self.chart("box", source="../in.csv", status=403)


if __name__ == "__main__":
    unittest.main()
