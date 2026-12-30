"""Train, evaluate and predict with persisted scikit-learn pipelines."""

from contextlib import contextmanager
import time
from zipfile import BadZipFile

from fastapi import APIRouter, HTTPException
import numpy as np
import pandas as pd

import model_store
from modeling import features, fit, read_table, score, target_values
from schemas import (
    TrainRequest,
    TrainResult,
    EvalRequest,
    EvalResult,
    PredictRequest,
    PredictResult,
)

router = APIRouter()


@contextmanager
def validation():
    try:
        yield
    except (ValueError, TypeError, OverflowError, BadZipFile) as exc:
        raise HTTPException(422, str(exc)[:400]) from exc
    except OSError as exc:
        raise HTTPException(422, "Unable to read dataset.") from exc


@router.post("/train", response_model=TrainResult)
def train_model(request: TrainRequest):
    """Fit on the training fraction only. Return scores on the remaining rows."""
    start = time.monotonic()
    with validation():
        bundle, metrics, train_count, test_count = fit(request)
    handle = model_store.save(bundle)
    return TrainResult(
        model_path=handle,
        size_bytes=(model_store.directory() / handle).stat().st_size,
        metrics=metrics,
        training_duration_seconds=time.monotonic() - start,
        task=bundle["task"],
        target_column=bundle["target"],
        feature_columns=bundle["features"],
        train_sample_count=train_count,
        test_sample_count=test_count,
    )


@router.post("/evaluate", response_model=EvalResult)
def evaluate_model(request: EvalRequest):
    """Score a saved model on a separate labeled table, without refitting."""
    bundle = model_store.load(request.model_path)
    with validation():
        frame = read_table(request.test_dataset_path)
        target = bundle["target"]
        y = target_values(frame, target, bundle["task"])
        x = features(frame.drop(columns=target), bundle)
        return EvalResult(metrics=score(bundle, x, y), test_sample_count=len(y))


@router.post("/predict", response_model=PredictResult)
def predict(request: PredictRequest):
    """Predict in input order, returning class probabilities for classifiers."""
    bundle = model_store.load(request.model_path)
    with validation():
        expected = set(bundle["features"])
        for index, row in enumerate(request.input_data):
            if set(row) != expected:
                raise ValueError(
                    f"Row {index} must supply exactly {bundle['features']}. Use null for missing values."
                )
        pipeline = bundle["pipeline"]
        x = features(pd.DataFrame(request.input_data), bundle)
        result = pipeline.predict(x)
        if bundle["task"] == "regression":
            if not np.isfinite(result).all():
                raise ValueError("Prediction out of range.")
            return PredictResult(predictions=result.tolist())
        probs = pipeline.predict_proba(x)
        if not np.isfinite(probs).all():
            raise ValueError("Probability out of range.")
        return PredictResult(
            predictions=result.tolist(),
            classes=pipeline.classes_.tolist(),
            class_probabilities=probs.tolist(),
            probabilities=(
                probs[:, 1] if probs.shape[1] == 2 else probs.max(axis=1)
            ).tolist(),
        )
