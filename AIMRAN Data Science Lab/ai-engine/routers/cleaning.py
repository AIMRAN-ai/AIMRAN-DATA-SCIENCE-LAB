"""Clean a table into a new file, and suggest what to clean."""

import numpy as np
from fastapi import APIRouter, HTTPException

import cleaning_ops
from modeling import data_path, read_table
from routers.models import validation
from schemas import (
    CleaningApplyRequest,
    CleaningApplyResult,
    CleaningRecommendRequest,
    CleaningRecommendation,
    RecommendedOperation,
)

router = APIRouter()


@router.post("/apply", response_model=CleaningApplyResult)
def apply_steps(request: CleaningApplyRequest):
    """Run the steps in order and save the result as a new CSV. The original is never changed."""
    with validation():
        output = data_path(request.output_path)
        if output.suffix.lower() != ".csv":
            raise ValueError("Save the cleaned table as a .csv file.")
        if output.exists():
            raise HTTPException(409, "The output file already exists.")
        frame = before = read_table(request.dataset_path, text=True)
        outcomes = []
        for step in request.steps:
            frame, outcome = cleaning_ops.run(
                frame, step.operation, step.columns, step.options
            )
            outcomes.append(outcome)
    changed = not frame.equals(before)
    if changed:
        save(frame, output)
    return CleaningApplyResult(
        changed=changed,
        rows_before=len(before),
        rows_after=len(frame),
        columns_before=before.shape[1],
        columns_after=frame.shape[1],
        steps=outcomes,
    )


def save(frame, path):
    try:
        with path.open("x", encoding="utf-8", newline="") as stream:
            frame.to_csv(stream, index=False, lineterminator="\n")
    except FileExistsError as exc:
        raise HTTPException(409, "The output file already exists.") from exc
    except OSError as exc:
        path.unlink(missing_ok=True)
        raise HTTPException(507, f"The cleaned table couldn't be saved: {exc.strerror}.") from exc


@router.post("/recommend", response_model=CleaningRecommendation)
def get_cleaning_recommendations(request: CleaningRecommendRequest):
    with validation():
        df = read_table(request.dataset_path)

    operations: list[RecommendedOperation] = []
    total_cells = df.shape[0] * df.shape[1]
    issues_found = 0

    for col in df.columns:
        series = df[col]
        null_pct = series.isnull().mean() * 100

        # Recommend imputation for high-null columns
        if null_pct > 5:
            issues_found += series.isnull().sum()
            if np.issubdtype(series.dtype, np.number):
                operations.append(RecommendedOperation(
                    operation_type="impute_mean",
                    target_column=col,
                    reason=f"{null_pct:.1f}% missing values in numeric column",
                    confidence=min(0.95, null_pct / 100 + 0.5),
                    parameters={"strategy": "mean"},
                ))
            else:
                operations.append(RecommendedOperation(
                    operation_type="impute_mode",
                    target_column=col,
                    reason=f"{null_pct:.1f}% missing values in categorical column",
                    confidence=min(0.90, null_pct / 100 + 0.4),
                    parameters={"strategy": "mode"},
                ))

        # Detect potential duplicates in string columns
        if series.dtype == "object":
            stripped = series.dropna().str.strip().str.lower()
            if stripped.nunique() < series.dropna().nunique():
                operations.append(RecommendedOperation(
                    operation_type="normalize_text",
                    target_column=col,
                    reason="Inconsistent casing/whitespace detected",
                    confidence=0.80,
                    parameters={"trim": True, "lowercase": True},
                ))

    estimated_improvement = (issues_found / total_cells * 100) if total_cells > 0 else 0

    return CleaningRecommendation(
        operations=operations,
        estimated_quality_improvement=round(min(estimated_improvement, 30.0), 2),
    )
