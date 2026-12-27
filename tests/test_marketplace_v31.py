"""Federated marketplace cache and source selection tests."""

from __future__ import annotations

from pathlib import Path

from src.extensions.marketplace import MarketplaceItem, MarketplaceService


def test_marketplace_registers_multiple_sources_offline(tmp_path: Path) -> None:
    service = MarketplaceService(tmp_path / "aimran.db")
    sources = service.sources()

    ids = {source.id for source in sources}
    assert {"aimran", "mcp", "open-vsx", "pypi", "conda", "crates", "nuget", "huggingface"} <= ids
    assert all(source.last_sync is None for source in sources)


def test_marketplace_search_uses_cached_records_without_network(tmp_path: Path) -> None:
    service = MarketplaceService(tmp_path / "aimran.db")
    source = next(source for source in service.sources() if source.id == "pypi")
    item = MarketplaceItem(
        source_id=source.id,
        item_id="pandas",
        version="2.3.0",
        name="pandas",
        description="Data analysis library",
        category="tool",
        item_kind="python-package",
        publisher="PyData",
        source_url="https://pypi.org/project/pandas/",
        download_url=None,
        icon_url=None,
        license="BSD-3-Clause",
        trust="external",
        installable=False,
        tags=("python", "package"),
        metadata={"source": "test"},
    )
    service._store_items(source, [item])

    result = service.search("pandas", source_ids=["pypi"], refresh=False)
    assert result["offline"] is True
    assert result["results"][0]["name"] == "pandas"
    assert result["results"][0]["installable"] is False


def test_source_can_be_disabled_without_deleting_cache(tmp_path: Path) -> None:
    service = MarketplaceService(tmp_path / "aimran.db")
    disabled = service.set_source_enabled("crates", False)
    assert disabled.enabled is False
    assert all(source["id"] != "crates" for source in service.search("", refresh=False)["sources"])


def test_source_normalizers_keep_external_items_metadata_only(tmp_path: Path) -> None:
    service = MarketplaceService(tmp_path / "aimran.db")
    huggingface = next(source for source in service.sources() if source.id == "huggingface")
    items = service._normalize(
        huggingface,
        [{"id": "sentence-transformers/all-MiniLM-L6-v2", "pipeline_tag": "sentence-similarity"}],
        10,
    )
    assert items[0].item_kind == "model"
    assert items[0].installable is False

    mcp = next(source for source in service.sources() if source.id == "mcp")
    items = service._normalize(
        mcp, {"servers": [{"server": {"name": "demo/server", "version": "1.0.0"}}]}, 10
    )
    assert items[0].item_kind == "mcp-server"
    assert items[0].installable is False
