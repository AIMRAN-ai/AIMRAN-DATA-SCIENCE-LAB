import os
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from fastapi.testclient import TestClient
import pandas as pd

from main import app


class CleaningTests(unittest.TestCase):
    def setUp(self):
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        env = patch.dict(os.environ, {"AIMRAN_DATA_DIR": folder.name})
        env.start()
        self.addCleanup(env.stop)
        self.client = TestClient(app)

    def apply(self, text, *steps, source="in.csv", output="out.csv", status=200):
        if text is not None:
            (self.root / source).write_text(text, encoding="utf-8", newline="")
        reply = self.client.post(
            "/api/cleaning/apply",
            json={
                "dataset_path": str(self.root / source),
                "output_path": str(self.root / output),
                "steps": [
                    {"operation": name, "columns": columns, "options": options}
                    for name, columns, options in steps
                ],
            },
        )
        self.assertEqual(reply.status_code, status, reply.text)
        return reply.json()

    def clean(self, text, name, columns=None, **options):
        """Run one step and return the cleaned text with that step's outcome."""
        result = self.apply(text, (name, columns, options))
        path = self.root / "out.csv"
        after = path.read_text(encoding="utf-8") if path.exists() else None
        return after, result["steps"][0]

    def test_untouched_cells_keep_their_exact_text(self):
        after, step = self.clean(
            "zip,price,ok\n00123,1.10,TRUE\n00124,,FALSE\n", "impute_median", ["price"]
        )
        self.assertEqual(after, "zip,price,ok\n00123,1.10,TRUE\n00124,1.1,FALSE\n")
        self.assertEqual(step["cells_changed"], 1)
        self.assertEqual(step["details"], ["price: 1 gap filled with 1.1"])

    def test_original_file_is_untouched(self):
        text = "a,b\n1,\n2,3\n"
        self.clean(text, "drop_missing_rows")
        self.assertEqual((self.root / "in.csv").read_text(), text)

    def test_drop_missing_rows(self):
        text = "a,b,c\n1,2,3\n1,,3\n,NA,3\n"
        after, step = self.clean(text, "drop_missing_rows")
        self.assertEqual((after, step["rows_removed"]), ("a,b,c\n1,2,3\n", 2))
        (self.root / "out.csv").unlink()
        after, step = self.clean(text, "drop_missing_rows", threshold=0.5)
        self.assertEqual((after, step["rows_removed"]), ("a,b,c\n1,2,3\n1,,3\n", 1))
        (self.root / "out.csv").unlink()
        after, step = self.clean(text, "drop_missing_rows", ["a"])
        self.assertEqual(step["rows_removed"], 1)

    def test_drop_missing_columns(self):
        after, step = self.clean("a,b,c\n1,,3\n1,,\n1,2,3\n", "drop_missing_columns")
        self.assertEqual((after, step["columns_removed"]), ("a,c\n1,3\n1,\n1,3\n", ["b"]))

    def test_drop_columns(self):
        after, step = self.clean("a,b,c\n1,2,3\n", "drop_columns", ["b"])
        self.assertEqual((after, step["columns_removed"]), ("a,c\n1,3\n", ["b"]))

    def test_impute_without_columns_fills_those_that_fit(self):
        after, step = self.clean("n,city\n1,Pune\n,\n5,Pune\n", "impute_mean")
        self.assertEqual(after, "n,city\n1,Pune\n3,\n5,Pune\n")

    def test_impute_mode_constant_and_neighbours(self):
        text = "x,city\n1,Pune\n2,\n3,Delhi\n4,Pune\n"
        for name, options, filled in (
            ("impute_mode", {}, "Pune"),
            ("impute_constant", {"value": "?"}, "?"),
            ("impute_forward_fill", {}, "Pune"),
            ("impute_backward_fill", {}, "Delhi"),
        ):
            with self.subTest(name):
                after, _ = self.clean(text, name, ["city"], **options)
                self.assertEqual(after.splitlines()[2], f"2,{filled}")
                (self.root / "out.csv").unlink()

    def test_mean_of_text_is_refused(self):
        reply = self.apply(
            "x,city\n1,Pune\n2,\n", ("impute_mean", ["city"], {}), status=422
        )
        self.assertIn("city holds text", reply["detail"])

    def test_remove_and_cap_outliers(self):
        rows = "".join(f"{i % 5},x\n" for i in range(20))
        after, step = self.clean("n,b\n" + rows + "500,x\n", "remove_outliers")
        self.assertEqual((after, step["rows_removed"]), ("n,b\n" + rows, 1))
        (self.root / "out.csv").unlink()
        after, step = self.clean("n,b\n" + rows + "500,x\n", "cap_outliers", ["n"])
        self.assertEqual((after.splitlines()[-1], step["cells_changed"]), ("6,x", 1))

    def test_text_steps(self):
        text = "city,b\nPune,1\n Pune ,2\npune,3\nNew   Delhi,4\n"
        for name, options, expected in (
            ("trim_whitespace", {}, ["Pune", "Pune", "pune", "New   Delhi"]),
            ("normalize_whitespace", {}, ["Pune", "Pune", "pune", "New Delhi"]),
            ("normalize_case", {"style": "upper"}, ["PUNE", " PUNE ", "PUNE", "NEW   DELHI"]),
            ("normalize_case", {}, ["Pune", " Pune ", "Pune", "New   Delhi"]),
        ):
            with self.subTest(name=name, **options):
                after, _ = self.clean(text, name, ["city"], **options)
                self.assertEqual([line[:-2] for line in after.splitlines()[1:]], expected)
                (self.root / "out.csv").unlink()

    def test_text_steps_show_what_became_of_the_values(self):
        table = "city,b\n pune ,1\nPune,2\nPune,3\nDELHI,4\nDelhi,5\nusa,6\nUSA,7\nx,8\n"
        self.assertEqual(self.clean(table, "trim_whitespace")[1]["details"], ["city: 1 value changed, such as ' pune ' to 'pune'"])
        (self.root / "out.csv").unlink()
        after, step = self.clean(table, "normalize_case")
        # As often one way as the other: Delhi is a name, and nothing says which of USA and usa is meant.
        self.assertEqual([line.split(",")[0] for line in after.splitlines()[1:]], [" Pune ", "Pune", "Pune", "Delhi", "Delhi", "USA", "USA", "x"])
        self.assertEqual(step["details"], ["city: 3 values changed, such as ' pune ' to ' Pune ', 'DELHI' to 'Delhi', 'usa' to 'USA'"])

    def test_only_a_few_changed_values_are_shown_and_not_in_full(self):
        rows = "".join(f"{'long ' * 20}{n},{n}\n" for n in range(9))
        details = self.clean("a,b\n" + rows, "normalize_case", ["a"], style="upper")[1]["details"][0]
        self.assertTrue(details.startswith("a: 9 values changed, such as 'long long"))
        self.assertEqual((details.count(" to "), len(details) < 400), (3, True))

    def test_parse_numbers(self):
        after, step = self.clean(
            'price,b\n"$1,200.50",1\n₹ 300,2\nn/k,3\n(45),4\n12%,5\n', "parse_numbers", ["price"]
        )
        self.assertEqual(after, "price,b\n1200.50,1\n300,2\n,3\n-45,4\n0.12,5\n")
        self.assertEqual(step["details"], ["price: 1 value wasn't a number and is now empty, such as 'n/k'"])
        (self.root / "out.csv").unlink()
        after, _ = self.clean('price,b\n"1.200,50 €",1\n', "parse_numbers", ["price"], decimal=",")
        self.assertEqual(after, "price,b\n1200.50,1\n")

    def test_parse_numbers_finds_columns_that_are_nearly_all_amounts(self):
        after, _ = self.clean("price,city\n$5,Pune\n$6,Goa\n", "parse_numbers")
        self.assertEqual(after, "price,city\n5,Pune\n6,Goa\n")

    def test_only_real_numbers_and_currencies_are_parsed(self):
        values = {"USD 5": "5", "ABC123": "", "+-5": "", "\u22125": "-5", "5.": "5", ".5": "0.5"}
        text = "price,b\n" + "".join(f"{v},1\n" for v in values)
        after, _ = self.clean(text, "parse_numbers", ["price"])
        self.assertEqual([line[:-2] for line in after.splitlines()[1:]], list(values.values()))

    def test_dates_with_and_without_time_zones(self):
        text = "day,b\n2024-01-01T05:00:00+01:00,1\n2024-01-02,2\n"
        after, _ = self.clean(text, "normalize_date_time", ["day"])
        self.assertEqual(after, "day,b\n2024-01-01 05:00:00+01:00,1\n2024-01-02,2\n")

    def test_normalize_dates(self):
        text = "day,b\n03/04/2024,1\n2024-05-06 07:08,2\nsoon,3\n"
        after, step = self.clean(text, "normalize_date_time", ["day"])
        self.assertEqual(after, "day,b\n2024-03-04,1\n2024-05-06 07:08:00,2\nsoon,3\n")
        self.assertIn("1 value isn't a date", step["details"][0])
        (self.root / "out.csv").unlink()
        after, _ = self.clean(text, "normalize_date_time", ["day"], day_first=True)
        self.assertEqual(after.splitlines()[1], "2024-04-03,1")
        self.assertEqual(after.splitlines()[2], "2024-05-06 07:08:00,2")

    def test_a_day_over_12_settles_how_the_other_dates_are_read(self):
        for dates, asked, read in (
            (("03/04/2024", "25/12/2024"), False, ("2024-04-03", "2024-12-25")),
            (("03/04/2024", "12/25/2024"), True, ("2024-03-04", "2024-12-25")),
            (("3.4.24", "13.4.24"), False, ("2024-04-03", "2024-04-13")),
        ):
            text = "day,b\n" + "".join(f"{d},1\n" for d in dates)
            after, _ = self.clean(text, "normalize_date_time", ["day"], day_first=asked)
            self.assertEqual(after, "day,b\n" + "".join(f"{d},1\n" for d in read))
            (self.root / "out.csv").unlink()

    def test_says_how_dates_that_fit_both_ways_were_read(self):
        both = "day,b\n05/05/2024,1\n03/04/2024,1\n"
        for more, asked, says in (
            ("", False, "day: '03/04/2024' was read with the month first"),
            ("", True, "day: '03/04/2024' was read with the day first"),
            ("25/12/2024,1\n", False, "day first, as other dates in this column are written"),
            ("25/12/2024,1\n12/25/2024,1\n", False, "month first. This column has dates written both ways"),
        ):
            _, step = self.clean(both + more, "normalize_date_time", ["day"], day_first=asked)
            self.assertEqual(len(step["details"]), 1)
            self.assertIn(says, step["details"][0])
            (self.root / "out.csv").unlink()
        _, step = self.clean("day,b\n05/05/2024,1\n2024-03-04,1\n", "normalize_date_time", ["day"])
        self.assertEqual(step["details"], [])

    def test_remove_duplicates(self):
        after, step = self.clean("a,b\n1,x\n1,x\n1,y\n", "remove_duplicates")
        self.assertEqual((after, step["rows_removed"]), ("a,b\n1,x\n1,y\n", 1))
        (self.root / "out.csv").unlink()
        after, _ = self.clean("a,b\n1,x\n1,x\n1,y\n", "remove_duplicates", ["a"], keep="last")
        self.assertEqual(after, "a,b\n1,y\n")

    def test_replace_values(self):
        after, step = self.clean(
            "sex,b\nM,1\nF,2\nMM,3\n", "replace_values", ["sex"], find="M", replace_with="male"
        )
        self.assertEqual((after, step["cells_changed"]), ("sex,b\nmale,1\nF,2\nMM,3\n", 1))

    def test_steps_run_in_order_and_are_totalled(self):
        result = self.apply(
            "n,b\n1,x\n1,x\n,y\n",
            ("remove_duplicates", None, {}),
            ("impute_constant", ["n"], {"value": 0}),
        )
        self.assertEqual((self.root / "out.csv").read_text(), "n,b\n1,x\n0,y\n")
        self.assertEqual((result["rows_before"], result["rows_after"]), (3, 2))
        self.assertTrue(result["changed"])

    def test_nothing_to_change_writes_nothing(self):
        result = self.apply("a,b\n1,2\n", ("remove_duplicates", None, {}))
        self.assertFalse(result["changed"])
        self.assertFalse((self.root / "out.csv").exists())

    def test_other_formats_are_saved_as_csv(self):
        pd.DataFrame({"n": [1, 1], "day": pd.to_datetime(["2024-01-02"] * 2)}).to_parquet(
            self.root / "in.parquet"
        )
        self.apply(None, ("remove_duplicates", None, {}), source="in.parquet")
        self.assertEqual(
            (self.root / "out.csv").read_text(), "n,day\n1,2024-01-02T00:00:00\n"
        )

    def test_refuses_existing_output_and_paths_outside(self):
        (self.root / "out.csv").write_text("keep me")
        self.apply("a,b\n1,\n", ("impute_constant", None, {"value": 1}), status=409)
        self.assertEqual((self.root / "out.csv").read_text(), "keep me")
        step = ("impute_constant", None, {"value": 1})
        self.apply("a,b\n1,\n", step, output="../out.csv", status=403)
        self.apply("a,b\n1,\n", step, output="out.py", status=422)

    def test_mistakes_are_explained(self):
        for step, words in (
            (("impute_mode", ["town"], {}), "There is no column called 'town'. The columns are: a, b."),
            (("impute_magic", None, {}), "impute_magic"),
            (("drop_columns", None, {}), "Name the columns"),
            (("remove_duplicates", None, {"kep": "last"}), "kep"),
            (("remove_duplicates", None, {"keep": "middle"}), "keep"),
            (("drop_missing_rows", None, {"threshold": 3}), "threshold"),
            (("impute_constant", ["b"], {}), "value"),
            (("drop_columns", ["a"], {}), "at least two columns"),
        ):
            with self.subTest(step[0]):
                reply = self.apply("a,b\n1,2\n,2\n", step, status=422)
                self.assertIn(words, reply["detail"])
        reply = self.apply("a,b\n,\n,\n", ("drop_missing_rows", None, {}), status=422)
        self.assertIn("every row", reply["detail"])

    def test_older_endpoints_stay_in_the_folder(self):
        outside = self.root.parent / "outside.csv"
        for path in ("profiling/profile", "profiling/outliers", "cleaning/recommend"):
            with self.subTest(path):
                reply = self.client.post("/api/" + path, json={"dataset_path": str(outside)})
                self.assertEqual(reply.status_code, 403)


if __name__ == "__main__":
    unittest.main()
