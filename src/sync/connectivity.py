"""
Network connectivity detection for the Aimran sync engine (Pillar B, Phase 2).

Uses only Python stdlib so that the sync subsystem has zero extra dependencies.
"""

from __future__ import annotations

import logging
import socket
import urllib.error
import urllib.parse
import urllib.request

logger = logging.getLogger(__name__)


class ConnectivityDetector:
    """
    Probes network availability without blocking indefinitely.

    Uses a lightweight socket connect (port 443 or 80) rather than HTTP so
    it works even when no HTTP library is available.  Falls back to a HEAD
    request if a URL is provided.

    Attributes:
        probe_host: Hostname to ping (default ``"1.1.1.1"``, Cloudflare DNS).
        probe_port: TCP port to connect to (default ``443``).
        timeout:    Connect timeout in seconds (default ``2.0``).
    """

    def __init__(
        self,
        probe_host: str = "1.1.1.1",
        probe_port: int = 443,
        timeout: float = 2.0,
    ) -> None:
        self.probe_host = probe_host
        self.probe_port = probe_port
        self.timeout = timeout

    # ------------------------------------------------------------------
    # Public interface
    # ------------------------------------------------------------------

    def is_online(self) -> bool:
        """Return True if a TCP connection to ``probe_host:probe_port`` succeeds."""
        try:
            with socket.create_connection((self.probe_host, self.probe_port), timeout=self.timeout):
                logger.debug(
                    "Connectivity probe to %s:%d succeeded.", self.probe_host, self.probe_port
                )
                return True
        except Exception as exc:  # noqa: BLE001
            logger.debug(
                "Connectivity probe to %s:%d failed: %s", self.probe_host, self.probe_port, exc
            )
            return False

    def probe_url(self, url: str, timeout: float | None = None) -> bool:
        """
        Try an HTTP HEAD request to *url*.

        Returns ``False`` on any error (connection refused, timeout, bad URL, etc.).
        Uses stdlib ``urllib`` only — no third-party dependencies required.
        """
        effective_timeout = timeout if timeout is not None else self.timeout
        try:
            req = urllib.request.Request(url, method="HEAD")
            with urllib.request.urlopen(req, timeout=effective_timeout):
                logger.debug("URL probe to %s succeeded.", url)
                return True
        except Exception as exc:  # noqa: BLE001
            logger.debug("URL probe to %s failed: %s", url, exc)
            return False

    def probe_postgres(self, postgres_url: str) -> bool:
        """
        Try to connect to a PostgreSQL server derived from a connection URL.

        Parses ``postgresql://user:pass@host:port/db`` to extract host and port,
        then performs a plain TCP connect.  No actual database query is issued,
        so no DB driver is required.

        Returns ``False`` if the URL is malformed, the server is unreachable, or
        any other error occurs.
        """
        try:
            parsed = urllib.parse.urlparse(postgres_url)
            host = parsed.hostname
            port = parsed.port or 5432
            if not host:
                logger.debug("probe_postgres: could not parse host from URL.")
                return False
            with socket.create_connection((host, port), timeout=self.timeout):
                logger.debug("PostgreSQL TCP probe to %s:%d succeeded.", host, port)
                return True
        except Exception as exc:  # noqa: BLE001
            logger.debug("PostgreSQL TCP probe failed: %s", exc)
            return False
