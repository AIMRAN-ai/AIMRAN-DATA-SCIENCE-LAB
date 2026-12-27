"""Aimran Data Science Lab Package"""

__version__ = "0.3.0"
__author__ = "Aimran Data Science Lab"

__all__ = [
    "config",
    "logger",
    "DataLoader",
    "DataPreprocessor",
    "ModelEvaluator",
]


def __getattr__(name):
    """Load legacy convenience exports only when they are requested.

    The v3.1 control plane and SQLite boot path are stdlib-only.  Eagerly
    importing the legacy ML helpers made ``import src.modes`` require pandas,
    numpy, and python-dotenv before the platform could even inspect its mode.
    """
    if name in {"config", "logger"}:
        from src.config import config, logger

        return config if name == "config" else logger
    if name in {"DataLoader", "DataPreprocessor", "ModelEvaluator"}:
        from src.utils import DataLoader, DataPreprocessor, ModelEvaluator

        return {
            "DataLoader": DataLoader,
            "DataPreprocessor": DataPreprocessor,
            "ModelEvaluator": ModelEvaluator,
        }[name]
    raise AttributeError(name)
