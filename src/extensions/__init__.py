"""Managed extension control plane for Aimran Data Science Lab v3.1."""

from src.extensions.catalog import CatalogEntry, ExtensionCatalog
from src.extensions.manifest import ExtensionManifest, ManifestValidationError
from src.extensions.marketplace import MarketplaceItem, MarketplaceService, MarketplaceSource
from src.extensions.registry import ExtensionRegistry
from src.extensions.state_store import ExtensionStateStore

__all__ = [
    "CatalogEntry",
    "ExtensionCatalog",
    "ExtensionManifest",
    "ExtensionRegistry",
    "ExtensionStateStore",
    "ManifestValidationError",
    "MarketplaceItem",
    "MarketplaceService",
    "MarketplaceSource",
]
