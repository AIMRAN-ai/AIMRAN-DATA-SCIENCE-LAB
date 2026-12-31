"""
AIMRAN Data Science Lab — Python AI Engine
FastAPI application that serves as the ML computation backend.
"""

import os

from fastapi import FastAPI
from contextlib import asynccontextmanager
from routers import experiments, models, profiling, cleaning, code_execution, tables, visualization

# Managed services must not evaluate arbitrary code or mutate the running environment.
MANAGED = os.environ.get("AIMRAN_MANAGED") == "1" or os.environ.get("AIMRAN_PIPE") == "1"


@asynccontextmanager
async def lifespan(app: FastAPI):
    """Startup / shutdown lifecycle."""
    print("AIMRAN Python AI Engine starting...")
    yield
    print("AIMRAN Python AI Engine shutting down.")


app = FastAPI(
    title="AIMRAN AI Engine",
    version="0.1.0",
    lifespan=lifespan,
)

# ── Health ────────────────────────────────────────────────────────────────────
@app.get("/health")
async def health():
    return {"status": "healthy", "engine": "python-ai", "version": "0.1.0", "managed": MANAGED}


# ── Routers ───────────────────────────────────────────────────────────────────
@app.get("/api/runtime/probe")
async def runtime_probe():
    """Bounded computation with no user-supplied code, files, paths or arguments."""
    import numpy as np
    import pandas as pd

    values = pd.Series([1, 2, 3], dtype="int64")
    return {"engine": "python", "sum_squares": int(np.dot(values, values))}


app.include_router(experiments.router, prefix="/api/experiments", tags=["experiments"])
app.include_router(models.router, prefix="/api/models", tags=["models"])
app.include_router(tables.router, prefix="/api/tables", tags=["tables"])
app.include_router(profiling.router, prefix="/api/profiling", tags=["profiling"])
app.include_router(cleaning.router, prefix="/api/cleaning", tags=["cleaning"])
if MANAGED:
    app.get("/api/code/packages")(code_execution.list_packages)
else:
    app.include_router(code_execution.router, prefix="/api/code", tags=["code-execution"])
app.include_router(visualization.router, prefix="/api/visualization", tags=["visualization"])


if __name__ == "__main__":
    import argparse


    import uvicorn

    # Port precedence (consistent across all AIMRAN engines):
    # CLI --port > AIMRAN_ENGINE_PORT env > default 8100.
    default_port = int(os.environ.get("AIMRAN_ENGINE_PORT", "8100"))
    parser = argparse.ArgumentParser(description="AIMRAN Python AI Engine")
    parser.add_argument(
        "--port",
        type=int,
        default=default_port,
        help="TCP port to listen on (overrides AIMRAN_ENGINE_PORT; default 8100).",
    )
    cli_args = parser.parse_args()

    # Pass the ASGI app object (not the "main:app" import string) with reload
    # disabled: the string form exists only to support uvicorn's auto-reloader,
    # which spawns a re-importing subprocess we do not want in production.
    uvicorn.run(app, host="127.0.0.1", port=cli_args.port, reload=False)
