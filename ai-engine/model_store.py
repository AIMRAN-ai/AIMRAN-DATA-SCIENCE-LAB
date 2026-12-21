"""Only artifacts created in the service's private model store can be opened."""

import os
from pathlib import Path
import re
from uuid import uuid4
from zipfile import BadZipFile

import sklearn
import skops.io as sio
from fastapi import HTTPException
from skops.io.exceptions import UntrustedTypesFoundException


def directory():
    return Path(
        os.getenv("AIMRAN_MODEL_DIR", Path.home() / ".aimran" / "models")
    ).resolve()


def save(bundle):
    root = directory()
    handle = uuid4().hex + ".skops"
    temp = root / (handle + ".tmp")
    try:
        root.mkdir(parents=True, exist_ok=True, mode=0o700)
        sio.dump(dict(bundle, sklearn_version=sklearn.__version__), temp)
        temp.replace(root / handle)
    except OSError as exc:
        raise HTTPException(500, "Could not write to the model store.") from exc
    finally:
        temp.unlink(missing_ok=True)
    return handle


def load(handle):
    if not re.fullmatch(r"[a-f0-9]{32}\.skops", handle):
        raise HTTPException(422, "Pass the model_path returned by training.")
    path = directory() / handle
    if path.is_symlink() or not path.is_file():
        raise HTTPException(404, "Model not found.")
    try:
        # The fitted imputers store NumPy dtype metadata. Keep this allowlist fixed.
        bundle = sio.load(path, trusted=["numpy.dtype"])
        if bundle["sklearn_version"] != sklearn.__version__:
            raise ValueError("Version mismatch")
        return bundle
    except (
        BadZipFile,
        OSError,
        KeyError,
        TypeError,
        ValueError,
        UntrustedTypesFoundException,
    ) as exc:
        raise HTTPException(409, "Incompatible or damaged model. Retrain it.") from exc
