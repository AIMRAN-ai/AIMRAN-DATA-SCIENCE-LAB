"""Read the start of a table for the lab, in formats it can't open itself."""

from fastapi import APIRouter
import pandas as pd
from pydantic import BaseModel, Field

from modeling import read_table
from routers.models import validation

router = APIRouter()


class PreviewRequest(BaseModel):
    dataset_path: str = Field(min_length=1)
    rows: int = Field(default=100, ge=0, le=50000)


class PreviewResult(BaseModel):
    columns: list[str]
    rows: list[list[str]]
    total_rows: int


def text(value):
    if pd.api.types.is_scalar(value) and pd.isna(value):
        return ""
    return value.isoformat() if hasattr(value, "isoformat") else str(value)


@router.post("/preview", response_model=PreviewResult)
def preview(request: PreviewRequest):
    with validation():
        frame = read_table(request.dataset_path)
    head = frame.head(request.rows)
    return PreviewResult(
        columns=list(frame.columns),
        rows=[[text(v) for v in row] for row in head.itertuples(index=False)],
        total_rows=len(frame),
    )
