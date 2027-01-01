"""Tabular supervised learning with a fitted, reusable feature pipeline."""

import csv
import os
from pathlib import Path
import re

import numpy as np
import pandas as pd
from fastapi import HTTPException
from sklearn.compose import ColumnTransformer
from sklearn.ensemble import RandomForestClassifier, RandomForestRegressor
from sklearn.impute import SimpleImputer
from sklearn.linear_model import LinearRegression, LogisticRegression, Ridge
from sklearn.metrics import (
    accuracy_score,
    f1_score,
    mean_absolute_error,
    mean_squared_error,
    r2_score,
)
from sklearn.model_selection import train_test_split
from sklearn.pipeline import make_pipeline
from sklearn.preprocessing import OneHotEncoder, StandardScaler
from sklearn.tree import DecisionTreeClassifier, DecisionTreeRegressor
from sklearn.utils.multiclass import type_of_target

from schemas import TrainRequest


def data_path(name):
    """The path of a file in the data folder. Anything outside it is refused."""
    root = Path(os.getenv("AIMRAN_DATA_DIR", ".")).resolve()
    if "://" in name:
        raise ValueError("Supply a local dataset path.")
    path = (root / name).resolve()
    if not path.is_relative_to(root):
        raise HTTPException(403, "Dataset must be under AIMRAN_DATA_DIR.")
    return path


def as_text(frame):
    """The table as a person would type it. Whole numbers don't gain a .0 because of a gap."""

    def cell(value):
        if pd.api.types.is_scalar(value) and pd.isna(value):
            return ""
        return value.isoformat() if hasattr(value, "isoformat") else str(value)

    def column(values):
        if pd.api.types.is_float_dtype(values):
            present = values[np.isfinite(values.astype(float))]
            if len(present) and (present % 1 == 0).all() and (abs(present) < 1e15).all():
                return values.map(lambda v: "" if pd.isna(v) else f"{v:.0f}")
        return values.map(cell)

    return pd.DataFrame({name: column(frame[name]) for name in frame}, dtype=object)


def read_table(name, text=False):
    """Read a dataset. With text, every cell is kept exactly as it is written."""
    path = data_path(name)
    if not path.is_file():
        raise HTTPException(404, "Dataset not found.")
    if path.stat().st_size > 64 * 1024**2:
        raise HTTPException(413, "Dataset exceeds 64 MiB.")
    ext = path.suffix.lower()
    if ext in (".csv", ".tsv"):
        sep = "," if ext == ".csv" else "\t"
        with path.open(encoding="utf-8-sig", newline="") as stream:
            header = next(csv.reader(stream, delimiter=sep), [])
        if (
            not header
            or any(not col.strip() for col in header)
            or len(set(header)) != len(header)
        ):
            raise ValueError("Use unique, nonempty column names.")
        frame = (
            pd.read_csv(path, sep=sep, dtype=str, keep_default_na=False).fillna("")
            if text
            else pd.read_csv(path, sep=sep)
        )
    elif ext == ".json":
        frame = pd.read_json(path, convert_dates=False)
    elif ext == ".parquet":
        frame = pd.read_parquet(path)
    elif ext == ".xlsx":
        frame = pd.read_excel(path)
    else:
        raise ValueError("Use a CSV, TSV, JSON, Parquet or XLSX dataset.")
    if frame.empty or frame.shape[1] < 2 or not frame.columns.is_unique:
        raise ValueError(
            "Provide a nonempty table with distinct feature and target columns."
        )
    if any(not isinstance(k, str) or not k.strip() for k in frame.columns):
        raise ValueError("Column names must be nonempty strings.")
    return as_text(frame) if text and ext not in (".csv", ".tsv") else frame


def normalize(value):
    return re.sub(r"[-_ ]", "", value.lower())


def names_groups(y):
    """Whether a column holds categories. Numbers only do when there are a few that repeat."""
    kinds = y.nunique()
    return (
        not pd.api.types.is_numeric_dtype(y)
        or kinds <= 2
        or (kinds <= 10 and 2 * kinds <= len(y) and (y % 1 == 0).all())
    )


def estimator(request, y, options):
    if normalize(request.framework) not in {"sklearn", "scikitlearn"}:
        raise ValueError("Supported framework: scikit-learn.")
    name = normalize(request.algorithm)
    if name not in {
        "linearregression",
        "logisticregression",
        "ridge",
        "randomforest",
        "decisiontree",
        "randomforestclassifier",
        "randomforestregressor",
        "decisiontreeclassifier",
        "decisiontreeregressor",
    }:
        raise ValueError("Unknown algorithm. See MODEL_API.md for supported names.")
    forced = {
        "linearregression": "regression",
        "ridge": "regression",
        "logisticregression": "classification",
    }.get(name)
    for suffix, kind in (("classifier", "classification"), ("regressor", "regression")):
        if name.endswith(suffix) and name.removesuffix(suffix) in {
            "randomforest",
            "decisiontree",
        }:
            forced, name = kind, name.removesuffix(suffix)
    if forced and request.task and request.task != forced:
        raise ValueError("Task conflicts with the chosen algorithm.")
    task = (
        forced
        or request.task
        or ("classification" if names_groups(y) else "regression")
    )
    classification = task == "classification"
    seed = request.random_state
    if name == "logisticregression":
        model = LogisticRegression(max_iter=1000, random_state=seed)
        limits = {"C": (1e-10, 1e8, float), "max_iter": (1, 10000, int)}
    elif name in ("ridge", "linearregression"):
        model = Ridge() if name == "ridge" else LinearRegression()
        limits = {"fit_intercept": (False, True, bool)}
        if name == "ridge":
            limits["alpha"] = (0, 1e8, float)
    else:
        limits = {
            "max_depth": (1, 128, int),
            "min_samples_leaf": (1, 100000, int),
            "min_samples_split": (2, 100000, int),
        }
        if name == "randomforest":
            limits["n_estimators"] = (1, 500, int)
            model = (
                RandomForestClassifier if classification else RandomForestRegressor
            )(n_jobs=1, random_state=seed)
        else:
            model = (
                DecisionTreeClassifier if classification else DecisionTreeRegressor
            )(random_state=seed)
    for key, value in options.items():
        if key not in limits:
            raise ValueError(f"Unsupported hyperparameter: {key}")
        low, high, kind = limits[key]
        if (
            not (type(value) is kind or (kind is float and type(value) is int))
            or not low <= value <= high
        ):
            raise ValueError(f"{key} must be {kind.__name__} between {low} and {high}.")
    return task, model.set_params(**options)


def features(frame, schema):
    expected = schema["features"]
    if set(frame.columns) != set(expected):
        raise ValueError(f"Expected exactly these features: {expected}")
    result = frame.loc[:, expected].copy()
    for key in expected:
        col = result[key]
        if key in schema["numeric"]:
            result[key] = pd.to_numeric(col, errors="raise").astype(float)
            if np.isinf(result[key]).any():
                raise ValueError(f"Infinite value in {key}.")
        else:
            result[key] = col.map(lambda v: np.nan if pd.isna(v) else str(v)).astype(
                object
            )
    return result


def target_values(frame, target, task):
    if target not in frame or frame[target].isna().any():
        raise ValueError(f"Missing target column or labels: {target}")
    y = frame[target]
    if task == "regression":
        y = pd.to_numeric(y, errors="raise").astype(float)
    if pd.api.types.is_numeric_dtype(y) and not np.isfinite(y).all():
        raise ValueError("Targets must be finite.")
    if task == "classification" and type_of_target(y) not in ("binary", "multiclass"):
        raise ValueError("Classification needs discrete class labels.")
    return y


def score(bundle, x, y):
    predictions = bundle["pipeline"].predict(x)
    if bundle["task"] == "classification":
        metrics = {
            "accuracy": accuracy_score(y, predictions),
            "f1_score": f1_score(y, predictions, average="weighted", zero_division=0),
        }
    else:
        mse = mean_squared_error(y, predictions)
        metrics = {
            "mae": mean_absolute_error(y, predictions),
            "mse": mse,
            "rmse": np.sqrt(mse),
        }
        if len(y) > 1 and y.nunique() > 1:
            metrics["r2"] = r2_score(y, predictions)
    if not np.isfinite(list(metrics.values())).all():
        raise ValueError("Non-finite score. Check the data scale.")
    return metrics


def fit(request: TrainRequest):
    frame = read_table(request.dataset_path)
    options = dict(request.hyperparameters or {})
    legacy_target = options.pop("target_column", None)
    if legacy_target is not None and (
        not isinstance(legacy_target, str)
        or not legacy_target
        or request.target_column not in (None, legacy_target)
    ):
        raise ValueError("Conflicting target columns.")
    target = request.target_column or legacy_target or frame.columns[-1]
    if not isinstance(target, str) or target not in frame:
        raise ValueError("Unknown target column.")
    seed = options.pop("random_state", request.random_state)
    if type(seed) is not int or not 0 <= seed < 2**32:
        raise ValueError("random_state must be a non-negative 32-bit integer.")
    request = request.model_copy(update={"random_state": seed})
    if frame[target].isna().any():
        raise ValueError("Remove rows with missing labels before training.")
    task, model = estimator(request, frame[target], options)
    y = target_values(frame, target, task)
    stratify = None
    if task == "classification":
        counts = y.value_counts()
        if len(counts) < 2 or counts.min() < 2:
            raise ValueError(
                f"To predict categories, '{target}' needs at least two different values, "
                "each in at least two rows."
            )
        stratify = y
    train, test, y_train, y_test = train_test_split(
        frame.drop(columns=target),
        y,
        train_size=request.train_test_split,
        random_state=seed,
        stratify=stratify,
    )
    if task == "classification" and (
        y_train.nunique() != len(counts) or y_test.nunique() != len(counts)
    ):
        raise ValueError(
            "Some classes are absent from one partition. Adjust the split or add examples."
        )
    if train.isna().all().any():
        raise ValueError("A training feature has no observed values.")
    numeric = train.select_dtypes(include="number").columns.tolist()
    categorical = [k for k in train if k not in numeric]
    transforms = []
    if numeric:
        transforms.append(
            (
                "numeric",
                make_pipeline(SimpleImputer(strategy="median"), StandardScaler()),
                numeric,
            )
        )
    if categorical:
        transforms.append(
            (
                "categorical",
                make_pipeline(
                    SimpleImputer(strategy="most_frequent"),
                    OneHotEncoder(handle_unknown="ignore", max_categories=256),
                ),
                categorical,
            )
        )
    pipeline = make_pipeline(ColumnTransformer(transforms), model)
    bundle = dict(
        pipeline=pipeline,
        numeric=numeric,
        features=train.columns.tolist(),
        target=target,
        task=task,
    )
    pipeline.fit(features(train, bundle), y_train)
    metrics = score(bundle, features(test, bundle), y_test)
    return bundle, metrics, len(train), len(test)
