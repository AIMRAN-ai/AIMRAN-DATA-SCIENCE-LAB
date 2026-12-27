"""
Cloud artifact sync for the Aimran sync engine (Pillar B, Phase 2).

:class:`ArtifactSync` uploads and downloads model artifacts between the local
filesystem and a cloud object store (S3, GCS, or Azure Blob Storage).  All
cloud SDKs are imported lazily so this module can be imported without any
cloud library installed.
"""

from __future__ import annotations

import hashlib
import logging
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import TYPE_CHECKING

from src.sync.models import ArtifactManifestEntry, SyncManifest, SyncResult

if TYPE_CHECKING:
    from src.aimran_config import CloudSyncConfig

logger = logging.getLogger(__name__)

# Default manifest filename written inside the artifacts directory.
_DEFAULT_MANIFEST_NAME = ".sync_manifest.json"


class ArtifactSync:
    """
    Pushes and pulls model artifacts between the local filesystem and cloud storage.

    Supported providers:

    - **Amazon S3** — requires ``boto3``
    - **Google Cloud Storage** — requires ``google-cloud-storage``
    - **Azure Blob Storage** — requires ``azure-storage-blob``

    All cloud SDKs are imported lazily: :class:`ArtifactSync` can be instantiated
    even when no cloud SDK is installed.  Public methods return ``False`` / empty
    results gracefully when the SDK or credentials are missing.

    Content-addressed uploads: uses SHA-256 to skip uploads when the remote
    already has an identical file (hash stored as object metadata).

    Args:
        config: A :class:`~src.aimran_config.CloudSyncConfig` instance.
    """

    def __init__(self, config: CloudSyncConfig) -> None:
        self._config = config

    # ------------------------------------------------------------------
    # Public interface
    # ------------------------------------------------------------------

    @property
    def available(self) -> bool:
        """Return ``True`` if the configured cloud-provider SDK is importable."""
        provider = (self._config.provider or "").lower()
        if provider == "s3":
            return self._get_s3_client() is not None
        if provider in ("gcs", "google_cloud_storage", "google"):
            return self._get_gcs_client() is not None
        if provider in ("azure_blob", "azure"):
            return self._get_azure_client() is not None
        logger.debug("available: unknown provider %r.", self._config.provider)
        return False

    def push_artifact(
        self,
        local_path: str | Path,
        remote_key: str | None = None,
    ) -> bool:
        """
        Upload a local file to cloud storage.

        Uses SHA-256 content-addressing: if the remote already has an object
        with the same hash (stored as metadata), the upload is skipped.

        Args:
            local_path:  Path to the local file.
            remote_key:  Remote object key/path.  Defaults to the filename.

        Returns:
            ``True`` on success (including skip), ``False`` on failure.
        """
        if not self._config.enabled:
            logger.debug("push_artifact: cloud sync disabled.")
            return False

        p = Path(local_path)
        if not p.is_file():
            logger.warning("push_artifact: local path %s does not exist or is not a file.", p)
            return False

        key = remote_key or p.name
        try:
            file_hash = self._sha256_file(p)
        except Exception as exc:  # noqa: BLE001
            logger.warning("push_artifact: failed to hash %s: %s", p, exc)
            return False

        provider = (self._config.provider or "").lower()
        try:
            if provider == "s3":
                return self._push_s3(p, key, file_hash)
            if provider in ("gcs", "google_cloud_storage", "google"):
                return self._push_gcs(p, key, file_hash)
            if provider in ("azure_blob", "azure"):
                return self._push_azure(p, key, file_hash)
        except Exception as exc:  # noqa: BLE001
            logger.warning("push_artifact: unhandled error for provider %r: %s", provider, exc)
            return False

        logger.warning("push_artifact: unknown provider %r.", self._config.provider)
        return False

    def pull_artifact(
        self,
        remote_key: str,
        local_path: str | Path,
    ) -> bool:
        """
        Download a remote object to a local path.

        Creates parent directories as needed.  Does not overwrite the local file
        if its SHA-256 matches the remote metadata hash.

        Args:
            remote_key: Remote object key.
            local_path: Destination path on the local filesystem.

        Returns:
            ``True`` on success (including skip), ``False`` on failure.
        """
        if not self._config.enabled:
            logger.debug("pull_artifact: cloud sync disabled.")
            return False

        p = Path(local_path)
        provider = (self._config.provider or "").lower()
        try:
            if provider == "s3":
                return self._pull_s3(remote_key, p)
            if provider in ("gcs", "google_cloud_storage", "google"):
                return self._pull_gcs(remote_key, p)
            if provider in ("azure_blob", "azure"):
                return self._pull_azure(remote_key, p)
        except Exception as exc:  # noqa: BLE001
            logger.warning("pull_artifact: unhandled error for provider %r: %s", provider, exc)
            return False

        logger.warning("pull_artifact: unknown provider %r.", self._config.provider)
        return False

    def list_remote(self, prefix: str = "") -> list[dict]:
        """
        List objects in the configured bucket with an optional prefix.

        Returns:
            List of dicts: ``[{"key": str, "size": int, "last_modified": str}]``.
            Returns an empty list if the provider SDK is unavailable or an error occurs.
        """
        if not self._config.enabled:
            return []
        provider = (self._config.provider or "").lower()
        try:
            if provider == "s3":
                return self._list_s3(prefix)
            if provider in ("gcs", "google_cloud_storage", "google"):
                return self._list_gcs(prefix)
            if provider in ("azure_blob", "azure"):
                return self._list_azure(prefix)
        except Exception as exc:  # noqa: BLE001
            logger.warning("list_remote: error for provider %r: %s", provider, exc)
        return []

    def sync_artifacts_dir(
        self,
        local_dir: str | Path,
        remote_prefix: str = "artifacts/",
        manifest_path: str | Path | None = None,
    ) -> SyncResult:
        """
        Push all files in *local_dir* to *remote_prefix*, updating the manifest.

        Files already synced (SHA-256 match in manifest) are skipped.
        The manifest is saved after each successful upload so partial progress is preserved.

        Args:
            local_dir:      Local directory to walk.
            remote_prefix:  Prefix prepended to each object key in the remote bucket.
            manifest_path:  Path to the JSON manifest file.  Defaults to
                            ``{local_dir}/.sync_manifest.json``.

        Returns:
            :class:`~src.sync.models.SyncResult` with ``pushed`` / ``skipped`` / ``errors`` counts.
        """
        t_start = time.monotonic()
        result = SyncResult()

        d = Path(local_dir)
        if not d.is_dir():
            logger.warning("sync_artifacts_dir: %s is not a directory.", d)
            result.errors += 1
            result.error_messages.append(f"{d} is not a directory.")
            result.duration_ms = _elapsed_ms(t_start)
            return result

        mf_path = Path(manifest_path) if manifest_path else d / _DEFAULT_MANIFEST_NAME
        manifest = SyncManifest.load(mf_path)

        for file_path in sorted(d.rglob("*")):
            if not file_path.is_file():
                continue
            # Skip the manifest itself.
            if file_path.resolve() == mf_path.resolve():
                continue

            try:
                file_hash = self._sha256_file(file_path)
            except Exception as exc:  # noqa: BLE001
                logger.warning("sync_artifacts_dir: cannot hash %s: %s", file_path, exc)
                result.errors += 1
                result.error_messages.append(f"Hash error for {file_path}: {exc}")
                continue

            rel = file_path.relative_to(d)
            remote_key = remote_prefix.rstrip("/") + "/" + rel.as_posix()

            # Check manifest for prior sync.
            existing = manifest.get(str(file_path))
            if existing and existing.sha256 == file_hash and existing.sync_status == "synced":
                logger.debug("sync_artifacts_dir: skipping %s (already synced).", file_path)
                result.skipped += 1
                continue

            # Upload.
            ok = self.push_artifact(file_path, remote_key=remote_key)
            if ok:
                entry = ArtifactManifestEntry(
                    local_path=str(file_path),
                    remote_key=remote_key,
                    sha256=file_hash,
                    size_bytes=file_path.stat().st_size,
                    last_synced_at=datetime.now(timezone.utc).isoformat(),
                    sync_status="synced",
                )
                manifest.upsert(entry)
                manifest.save(mf_path)
                result.pushed += 1
            else:
                result.errors += 1
                result.error_messages.append(f"Upload failed for {file_path} -> {remote_key}")

        result.duration_ms = _elapsed_ms(t_start)
        logger.info("sync_artifacts_dir: %s", result.summary())
        return result

    # ------------------------------------------------------------------
    # Private helpers — hashing
    # ------------------------------------------------------------------

    def _sha256_file(self, path: str | Path) -> str:
        """Compute the SHA-256 hex digest of *path* using a streaming read."""
        h = hashlib.sha256()
        with open(path, "rb") as fh:
            for chunk in iter(lambda: fh.read(65536), b""):
                h.update(chunk)
        return h.hexdigest()

    # ------------------------------------------------------------------
    # Private helpers — lazy client factories
    # ------------------------------------------------------------------

    def _get_s3_client(self):
        """Lazily import ``boto3`` and return an S3 client, or ``None`` if unavailable."""
        try:
            import boto3  # type: ignore[import]

            return boto3.client("s3")
        except Exception as exc:  # noqa: BLE001
            logger.debug("_get_s3_client: boto3 unavailable: %s", exc)
            return None

    def _get_gcs_client(self):
        """Lazily import ``google.cloud.storage`` and return a GCS client, or ``None``."""
        try:
            from google.cloud import storage as gcs  # type: ignore[import]

            return gcs.Client()
        except Exception as exc:  # noqa: BLE001
            logger.debug("_get_gcs_client: google-cloud-storage unavailable: %s", exc)
            return None

    def _get_azure_client(self):
        """Lazily import ``azure.storage.blob`` and return a ``BlobServiceClient``, or ``None``."""
        try:
            from azure.storage.blob import BlobServiceClient  # type: ignore[import]

            conn_str = getattr(self._config, "connection_string", None) or ""
            if conn_str:
                return BlobServiceClient.from_connection_string(conn_str)
            account_url = getattr(self._config, "account_url", None) or ""
            if account_url:
                return BlobServiceClient(account_url=account_url)
            logger.debug("_get_azure_client: no connection_string or account_url configured.")
            return None
        except Exception as exc:  # noqa: BLE001
            logger.debug("_get_azure_client: azure-storage-blob unavailable: %s", exc)
            return None

    # ------------------------------------------------------------------
    # Private helpers — provider-specific push / pull / list
    # ------------------------------------------------------------------

    # ── S3 ─────────────────────────────────────────────────────────────────

    def _push_s3(self, local_path: Path, key: str, file_hash: str) -> bool:
        """Upload *local_path* to S3 under *key* if not already present with the same hash."""
        client = self._get_s3_client()
        if client is None:
            return False
        bucket = self._config.bucket
        try:
            # Check existing object metadata.
            try:
                head = client.head_object(Bucket=bucket, Key=key)
                remote_hash = (head.get("Metadata") or {}).get("sha256", "")
                if remote_hash == file_hash:
                    logger.debug("_push_s3: %s already up-to-date (sha256 match).", key)
                    return True
            except Exception:  # noqa: BLE001
                pass  # Object does not exist yet — proceed with upload.

            with open(local_path, "rb") as fh:
                data = fh.read()
            client.put_object(
                Bucket=bucket,
                Key=key,
                Body=data,
                Metadata={"sha256": file_hash},
            )
            logger.debug("_push_s3: uploaded %s -> s3://%s/%s.", local_path, bucket, key)
            return True
        except Exception as exc:  # noqa: BLE001
            logger.warning("_push_s3: upload failed for %s: %s", key, exc)
            return False

    def _pull_s3(self, remote_key: str, local_path: Path) -> bool:
        """Download *remote_key* from S3 to *local_path*, skipping if hashes match."""
        client = self._get_s3_client()
        if client is None:
            return False
        bucket = self._config.bucket
        try:
            if local_path.is_file():
                try:
                    head = client.head_object(Bucket=bucket, Key=remote_key)
                    remote_hash = (head.get("Metadata") or {}).get("sha256", "")
                    if remote_hash and remote_hash == self._sha256_file(local_path):
                        logger.debug("_pull_s3: %s already up-to-date.", local_path)
                        return True
                except Exception:  # noqa: BLE001
                    pass

            local_path.parent.mkdir(parents=True, exist_ok=True)
            client.download_file(bucket, remote_key, str(local_path))
            logger.debug("_pull_s3: downloaded s3://%s/%s -> %s.", bucket, remote_key, local_path)
            return True
        except Exception as exc:  # noqa: BLE001
            logger.warning("_pull_s3: download failed for %s: %s", remote_key, exc)
            return False

    def _list_s3(self, prefix: str) -> list[dict]:
        """List objects in the S3 bucket with *prefix*."""
        client = self._get_s3_client()
        if client is None:
            return []
        bucket = self._config.bucket
        results: list[dict] = []
        try:
            paginator = client.get_paginator("list_objects_v2")
            for page in paginator.paginate(Bucket=bucket, Prefix=prefix):
                for obj in page.get("Contents", []):
                    results.append(
                        {
                            "key": obj.get("Key", ""),
                            "size": int(obj.get("Size", 0)),
                            "last_modified": str(obj.get("LastModified", "")),
                        }
                    )
        except Exception as exc:  # noqa: BLE001
            logger.warning("_list_s3: listing failed: %s", exc)
        return results

    # ── GCS ────────────────────────────────────────────────────────────────

    def _push_gcs(self, local_path: Path, key: str, file_hash: str) -> bool:
        """Upload *local_path* to GCS under *key* if not already present with the same hash."""
        gcs_client = self._get_gcs_client()
        if gcs_client is None:
            return False
        try:
            bucket = gcs_client.bucket(self._config.bucket)
            blob = bucket.blob(key)

            try:
                blob.reload()
                remote_hash = (blob.metadata or {}).get("sha256", "")
                if remote_hash == file_hash:
                    logger.debug("_push_gcs: %s already up-to-date (sha256 match).", key)
                    return True
            except Exception:  # noqa: BLE001
                pass  # Blob does not exist yet.

            blob.metadata = {"sha256": file_hash}
            blob.upload_from_filename(str(local_path))
            logger.debug(
                "_push_gcs: uploaded %s -> gs://%s/%s.", local_path, self._config.bucket, key
            )
            return True
        except Exception as exc:  # noqa: BLE001
            logger.warning("_push_gcs: upload failed for %s: %s", key, exc)
            return False

    def _pull_gcs(self, remote_key: str, local_path: Path) -> bool:
        """Download *remote_key* from GCS to *local_path*, skipping if hashes match."""
        gcs_client = self._get_gcs_client()
        if gcs_client is None:
            return False
        try:
            bucket = gcs_client.bucket(self._config.bucket)
            blob = bucket.blob(remote_key)

            if local_path.is_file():
                try:
                    blob.reload()
                    remote_hash = (blob.metadata or {}).get("sha256", "")
                    if remote_hash and remote_hash == self._sha256_file(local_path):
                        logger.debug("_pull_gcs: %s already up-to-date.", local_path)
                        return True
                except Exception:  # noqa: BLE001
                    pass

            local_path.parent.mkdir(parents=True, exist_ok=True)
            blob.download_to_filename(str(local_path))
            logger.debug(
                "_pull_gcs: downloaded gs://%s/%s -> %s.",
                self._config.bucket,
                remote_key,
                local_path,
            )
            return True
        except Exception as exc:  # noqa: BLE001
            logger.warning("_pull_gcs: download failed for %s: %s", remote_key, exc)
            return False

    def _list_gcs(self, prefix: str) -> list[dict]:
        """List objects in the GCS bucket with *prefix*."""
        gcs_client = self._get_gcs_client()
        if gcs_client is None:
            return []
        results: list[dict] = []
        try:
            bucket = gcs_client.bucket(self._config.bucket)
            for blob in gcs_client.list_blobs(bucket, prefix=prefix):
                results.append(
                    {
                        "key": blob.name,
                        "size": int(blob.size or 0),
                        "last_modified": str(blob.updated or ""),
                    }
                )
        except Exception as exc:  # noqa: BLE001
            logger.warning("_list_gcs: listing failed: %s", exc)
        return results

    # ── Azure Blob ──────────────────────────────────────────────────────────

    def _push_azure(self, local_path: Path, key: str, file_hash: str) -> bool:
        """Upload *local_path* to Azure Blob Storage under *key* if hash differs."""
        service_client = self._get_azure_client()
        if service_client is None:
            return False
        try:
            blob_client = service_client.get_blob_client(container=self._config.bucket, blob=key)

            try:
                props = blob_client.get_blob_properties()
                remote_hash = (props.metadata or {}).get("sha256", "")
                if remote_hash == file_hash:
                    logger.debug("_push_azure: %s already up-to-date (sha256 match).", key)
                    return True
            except Exception:  # noqa: BLE001
                pass  # Blob does not exist yet.

            with open(local_path, "rb") as fh:
                data = fh.read()
            blob_client.upload_blob(data, metadata={"sha256": file_hash}, overwrite=True)
            logger.debug(
                "_push_azure: uploaded %s -> azure://%s/%s.",
                local_path,
                self._config.bucket,
                key,
            )
            return True
        except Exception as exc:  # noqa: BLE001
            logger.warning("_push_azure: upload failed for %s: %s", key, exc)
            return False

    def _pull_azure(self, remote_key: str, local_path: Path) -> bool:
        """Download *remote_key* from Azure Blob Storage to *local_path*."""
        service_client = self._get_azure_client()
        if service_client is None:
            return False
        try:
            blob_client = service_client.get_blob_client(
                container=self._config.bucket, blob=remote_key
            )

            if local_path.is_file():
                try:
                    props = blob_client.get_blob_properties()
                    remote_hash = (props.metadata or {}).get("sha256", "")
                    if remote_hash and remote_hash == self._sha256_file(local_path):
                        logger.debug("_pull_azure: %s already up-to-date.", local_path)
                        return True
                except Exception:  # noqa: BLE001
                    pass

            local_path.parent.mkdir(parents=True, exist_ok=True)
            stream = blob_client.download_blob()
            with open(local_path, "wb") as fh:
                stream.readinto(fh)
            logger.debug(
                "_pull_azure: downloaded azure://%s/%s -> %s.",
                self._config.bucket,
                remote_key,
                local_path,
            )
            return True
        except Exception as exc:  # noqa: BLE001
            logger.warning("_pull_azure: download failed for %s: %s", remote_key, exc)
            return False

    def _list_azure(self, prefix: str) -> list[dict]:
        """List blobs in the Azure container with *prefix*."""
        service_client = self._get_azure_client()
        if service_client is None:
            return []
        results: list[dict] = []
        try:
            container_client = service_client.get_container_client(self._config.bucket)
            for blob in container_client.list_blobs(name_starts_with=prefix or None):
                results.append(
                    {
                        "key": blob.name,
                        "size": int(blob.size or 0),
                        "last_modified": str(blob.last_modified or ""),
                    }
                )
        except Exception as exc:  # noqa: BLE001
            logger.warning("_list_azure: listing failed: %s", exc)
        return results


# ------------------------------------------------------------------
# Module-level helpers
# ------------------------------------------------------------------


def _elapsed_ms(t_start: float) -> float:
    """Return milliseconds elapsed since *t_start* (from :func:`time.monotonic`)."""
    return (time.monotonic() - t_start) * 1000.0
