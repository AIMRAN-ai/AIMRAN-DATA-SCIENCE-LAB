"""Run the Iris example end to end and export its fitted inference parameters."""

import json
import os
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch

from fastapi.testclient import TestClient
import numpy as np
import sklearn
from sklearn.datasets import load_iris
from sklearn.model_selection import train_test_split

from main import app
import model_store


def run():
    data = load_iris(as_frame=True)
    table = data.data.copy()
    table.columns = ["sepal_length", "sepal_width", "petal_length", "petal_width"]
    table["species"] = data.target_names[data.target]
    dev, external = train_test_split(
        table, test_size=30, random_state=42, stratify=table.species
    )
    root = Path(os.environ["AIMRAN_DATA_DIR"])
    dev.to_csv(root / "flowers.csv", index=False)
    external.to_csv(root / "external.csv", index=False)
    with TestClient(app) as client:

        def post(route, **payload):
            response = client.post("/api/models/" + route, json=payload)
            response.raise_for_status()
            return response.json()

        trained = post(
            "train",
            dataset_path="flowers.csv",
            algorithm="logistic_regression",
            framework="scikit-learn",
            target_column="species",
            train_test_split=0.8,
            random_state=42,
        )
        handle = trained["model_path"]
        evaluated = post(
            "evaluate", model_path=handle, test_dataset_path="external.csv"
        )
        rows = external.drop(columns="species")
        pred = post("predict", model_path=handle, input_data=rows.to_dict("records"))
    pipe = model_store.load(handle)["pipeline"]
    scaler = pipe[0].named_transformers_["numeric"][-1]
    classifier = pipe[-1]
    # Verify the exported coefficients, normalization and class order independently.
    z = (rows.to_numpy() - scaler.mean_) / scaler.scale_
    logits = z @ classifier.coef_.T + classifier.intercept_
    weights = np.exp(logits - logits.max(axis=1, keepdims=True))
    np.testing.assert_allclose(
        weights / weights.sum(axis=1, keepdims=True),
        pred["class_probabilities"],
        atol=1e-12,
    )
    return {
        "version": sklearn.__version__,
        "classes": pred["classes"],
        "features": trained["feature_columns"],
        "means": scaler.mean_.tolist(),
        "scales": scaler.scale_.tolist(),
        "coefficients": classifier.coef_.tolist(),
        "intercept": classifier.intercept_.tolist(),
        "fitCount": trained["train_sample_count"],
        "validationCount": trained["test_sample_count"],
        "validation": trained["metrics"],
        "external": evaluated["metrics"],
        "samples": [
            {"values": list(x), "actual": y, "prediction": p, "probabilities": prob}
            for x, y, p, prob in zip(
                rows.to_numpy(),
                external.species,
                pred["predictions"],
                pred["class_probabilities"],
                strict=True,
            )
        ],
    }


if __name__ == "__main__":
    with (
        TemporaryDirectory() as temp,
        patch.dict(os.environ, AIMRAN_DATA_DIR=temp, AIMRAN_MODEL_DIR=temp),
    ):
        result = run()
    Path("iris-model.json").write_text(
        json.dumps(result, indent=2, allow_nan=False) + "\n", encoding="utf-8"
    )
    print("Validation", result["validation"], "External test", result["external"])
