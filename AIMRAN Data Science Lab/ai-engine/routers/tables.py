"""Read the start of a table for the lab, in formats it can't open itself."""

from fastapi import APIRouter
from pydantic import BaseModel, Field

from modeling import as_text, read_table
from routers.models import validation

router = APIRouter()


class PreviewRequest(BaseModel):
    dataset_path: str = Field(min_length=1)
    rows: int = Field(default=100, ge=0, le=50000)


class PreviewResult(BaseModel):
    columns: list[str]
    rows: list[list[str]]
    total_rows: int


@router.post("/preview", response_model=PreviewResult)
def preview(request: PreviewRequest):
    with validation():
        frame = read_table(request.dataset_path)
    return PreviewResult(
        columns=list(frame.columns),
        rows=as_text(frame.head(request.rows)).to_numpy().tolist(),
        total_rows=len(frame),
    )
