"""End-to-end HTTP contract tests, including persistence and invalid requests."""

import os
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from fastapi.testclient import TestClient
import numpy as np
import pandas as pd
from sklearn.datasets import load_iris
from sklearn.model_selection import train_test_split

from main import app
import model_store


class ModelAPI(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        env = patch.dict(
            os.environ,
            AIMRAN_DATA_DIR=temp.name,
            AIMRAN_MODEL_DIR=str(self.root / "store"),
        )
        env.start()
        self.addCleanup(env.stop)
        self.client = TestClient(app)
        self.addCleanup(self.client.close)
        self.linear = pd.DataFrame(
            {"x": range(50), "y": [3 * x - 7 for x in range(50)]}
        )
        self.linear.to_csv(self.root / "linear.csv", index=False)
        self.train = {
            "dataset_path": "linear.csv",
            "framework": "scikit-learn",
            "algorithm": "LinearRegression",
        }

    def post(self, endpoint, payload, status=200):
        r = self.client.post("/api/models/" + endpoint, json=payload)
        self.assertEqual(r.status_code, status, r.text)
        return r.json()

    def test_linear_regression_independent_evaluation(self):
        info = self.post("train", self.train)
        self.assertEqual(
            (info["train_sample_count"], info["test_sample_count"]), (40, 10)
        )
        self.assertGreater(info["training_duration_seconds"], 0)
        self.assertLess(info["metrics"]["rmse"], 1e-9)
        model = {"model_path": info["model_path"]}
        # Deliberately offset both targets. Refitting on these would score zero error.
        (self.root / "test.csv").write_text("y,x\n31,12\n34,13\n")
        result = self.post("evaluate", {**model, "test_dataset_path": "test.csv"})
        self.assertEqual(result["test_sample_count"], 2)
        self.assertAlmostEqual(result["metrics"]["mae"], 2)
        self.assertAlmostEqual(result["metrics"]["mse"], 4)
        self.assertAlmostEqual(result["metrics"]["rmse"], 2)
        self.assertAlmostEqual(result["metrics"]["r2"], 1 - 8 / 4.5)
        result = self.post("predict", {**model, "input_data": [{"x": 55}, {"x": -2}]})
        np.testing.assert_allclose(result["predictions"], [158, -13])
        self.assertIsNone(result["probabilities"])

    def test_preprocessing_uses_only_training_rows(self):
        self.linear.loc[2, "x"] = np.nan
        self.linear.to_csv(self.root / "linear.csv", index=False)
        info = self.post(
            "train", {**self.train, "random_state": 7, "train_test_split": 0.6}
        )
        self.assertEqual(info["train_sample_count"], 30)
        pipe = model_store.load(info["model_path"])["pipeline"]
        imputer = pipe[0].named_transformers_["numeric"][0]
        train, _ = train_test_split(self.linear, train_size=0.6, random_state=7)
        self.assertEqual(imputer.statistics_[0], train.x.median())
        self.assertNotEqual(imputer.statistics_[0], self.linear.x.median())

    def test_binary_mixed_data_and_reordered_fields(self):
        data = pd.DataFrame(
            {"flag": ["left", "right"] * 30, "age": range(60), "side": ["L", "R"] * 30}
        )
        data.loc[4, "age"] = np.nan
        data.loc[3, "side"] = None
        data.to_csv(self.root / "mixed.csv", index=False)
        info = self.post(
            "train",
            {
                "framework": "sklearn",
                "algorithm": "logistic_regression",
                "dataset_path": "mixed.csv",
                "target_column": "flag",
                "hyperparameters": {"C": 2},
            },
        )
        self.assertEqual(info["feature_columns"], ["age", "side"])
        self.assertGreater(info["metrics"]["f1_score"], 0.65)
        result = self.post(
            "predict",
            {
                "model_path": info["model_path"],
                "input_data": [
                    {"side": "R", "age": None},
                    {"age": 22, "side": "L"},
                    {"age": 27, "side": "unknown"},
                ],
            },
        )
        self.assertEqual(result["predictions"][:2], ["right", "left"])
        self.assertEqual(result["classes"], ["left", "right"])
        np.testing.assert_allclose(
            result["probabilities"], np.array(result["class_probabilities"])[:, 1]
        )

    def test_multiclass_probabilities_and_metrics(self):
        iris = load_iris(as_frame=True)
        dev, independent = train_test_split(
            iris.frame, test_size=30, random_state=42, stratify=iris.target
        )
        dev.to_csv(self.root / "dev.csv", index=False)
        independent.to_csv(self.root / "eval.csv", index=False)
        x = independent.drop(columns="target").to_dict("records")
        for name in ("DecisionTreeClassifier", "RandomForest", "LogisticRegression"):
            with self.subTest(name=name):
                params = {"n_estimators": 12} if name == "RandomForest" else {}
                info = self.post(
                    "train",
                    {
                        "algorithm": name,
                        "dataset_path": "dev.csv",
                        "hyperparameters": params,
                    },
                )
                model = {"model_path": info["model_path"]}
                assessment = self.post(
                    "evaluate", {**model, "test_dataset_path": "eval.csv"}
                )
                pred = self.post("predict", {**model, "input_data": x})
                self.assertEqual(pred["classes"], [0, 1, 2])
                probs = np.array(pred["class_probabilities"])
                self.assertEqual(probs.shape, (30, 3))
                np.testing.assert_allclose(probs.sum(axis=1), 1)
                np.testing.assert_allclose(probs.max(axis=1), pred["probabilities"])
                np.testing.assert_array_equal(probs.argmax(axis=1), pred["predictions"])
                acc = (independent.target.to_numpy() == pred["predictions"]).mean()
                self.assertAlmostEqual(acc, assessment["metrics"]["accuracy"])
                self.assertGreater(acc, 0.8)

    def test_integer_regression_and_determinism(self):
        for name in ("RandomForestRegressor", "decision_tree", "Ridge"):
            with self.subTest(name=name):
                req = {
                    **self.train,
                    "algorithm": name,
                    "task": "regression",
                    "random_state": 21,
                }
                if name.startswith("Random"):
                    req["hyperparameters"] = {"n_estimators": 8, "max_depth": 6}
                a, b = self.post("train", req), self.post("train", req)
                self.assertNotEqual(a["model_path"], b["model_path"])
                self.assertEqual(a["metrics"], b["metrics"])
                self.assertGreater(a["metrics"]["r2"], 0.9)
                self.post(
                    "predict", {"model_path": a["model_path"], "input_data": [{"x": 5}]}
                )

    def test_tree_models_tell_amounts_from_categories(self):
        targets = {
            "sales": ("regression", [100 + 3 * i for i in range(60)]),
            "age": ("regression", [20 + i % 30 for i in range(60)]),
            "price": ("regression", [1.25 * i for i in range(60)]),
            "bought": ("classification", [i // 30 for i in range(60)]),
            "stars": ("classification", [1 + i // 12 for i in range(60)]),
            "city": ("classification", ["Delhi" if i < 30 else "Pune" for i in range(60)]),
        }
        for target, (task, values) in targets.items():
            with self.subTest(target=target):
                pd.DataFrame({"x": range(60), target: values}).to_csv(
                    self.root / "kinds.csv", index=False
                )
                for algorithm in ("random_forest", "decision_tree"):
                    info = self.post(
                        "train",
                        {
                            **self.train,
                            "dataset_path": "kinds.csv",
                            "algorithm": algorithm,
                            "target_column": target,
                        },
                    )
                    self.assertEqual(info["task"], task)

    def test_ten_rows_of_whole_numbers_are_amounts(self):
        (self.root / "orders.csv").write_text(
            "day,orders\n" + "".join(f"{d},{180 + 11 * d}\n" for d in range(1, 11))
        )
        info = self.post(
            "train",
            {**self.train, "dataset_path": "orders.csv", "algorithm": "decision_tree"},
        )
        self.assertEqual(info["task"], "regression")

    def test_a_column_of_names_says_what_is_missing(self):
        pd.DataFrame({"x": range(6), "name": list("abcdef")}).to_csv(
            self.root / "names.csv", index=False
        )
        answer = self.post(
            "train",
            {**self.train, "dataset_path": "names.csv", "algorithm": "random_forest"},
            422,
        )
        self.assertIn("'name' needs at least two different values", answer["detail"])

    def test_other_table_formats(self):
        for ext in ("xlsx", "json", "parquet", "tsv"):
            with self.subTest(ext=ext):
                path = self.root / ("linear." + ext)
                if ext == "xlsx":
                    self.linear.to_excel(path, index=False)
                elif ext == "json":
                    self.linear.to_json(path, orient="records")
                elif ext == "parquet":
                    self.linear.to_parquet(path, index=False)
                else:
                    self.linear.to_csv(path, sep="\t", index=False)
                info = self.post("train", {**self.train, "dataset_path": path.name})
                self.assertLess(info["metrics"]["mae"], 1e-9)

    def test_unknown_models_and_corruption(self):
        for handle, status in (
            ("../abc.skops", 422),
            ("a" * 32 + ".skops", 404),
            ("/tmp/untrusted.pkl", 422),
        ):
            self.post(
                "predict", {"model_path": handle, "input_data": [{"x": 1}]}, status
            )
        handle = self.post("train", self.train)["model_path"]
        (self.root / "store" / handle).write_bytes(b"broken")
        self.post(
            "evaluate", {"model_path": handle, "test_dataset_path": "linear.csv"}, 409
        )

    def test_strict_inference_schema(self):
        model = {"model_path": self.post("train", self.train)["model_path"]}
        for rows in (
            [],
            [{}],
            [{"x": "oops"}],
            [{"x": 1}, {"y": 2}],
            [{"x": 1, "y": 2}],
            [{"x": []}],
        ):
            self.post("predict", {**model, "input_data": rows}, 422)
        (self.root / "bad.csv").write_text("x,z\n1,2\n")
        self.post("evaluate", {**model, "test_dataset_path": "bad.csv"}, 422)

    def test_invalid_training_requests(self):
        for key, value in (
            ("algorithm", "unknown"),
            ("framework", "torch"),
            ("task", "classification"),
            ("train_test_split", 1),
            ("train_test_split", 0),
            ("random_state", -1),
            ("target_column", "missing"),
            ("hyperparameters", {"fit_intercept": "no"}),
            ("hyperparameters", {"unknown": 5}),
        ):
            with self.subTest(key=key):
                self.post("train", {**self.train, key: value}, 422)
        self.post("train", {**self.train, "dataset_path": "missing.csv"}, 404)
        self.post("train", {**self.train, "dataset_path": "../outside.csv"}, 403)
        for contents in ("", "x,x\n1,2\n", "x,y\n1,\n2,3\n", "x,y\n1,1\n2,1\n"):
            (self.root / "bad.csv").write_text(contents)
            self.post(
                "train",
                {"algorithm": "logistic_regression", "dataset_path": "bad.csv"},
                422,
            )


if __name__ == "__main__":
    unittest.main()
