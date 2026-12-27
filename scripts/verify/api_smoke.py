"""Check the live API and its Celery worker after bounded cold-start retries."""

import json
import time
from urllib.request import urlopen


def get(path: str) -> dict:
    with urlopen("http://127.0.0.1:8000" + path, timeout=5) as response:
        return json.load(response)


def main() -> None:
    deadline = time.monotonic() + 120
    while True:
        try:
            health = get("/health")
            if health["status"] == "healthy":
                break
            reason = str(health)
        except OSError as exc:
            reason = str(exc)
        if time.monotonic() >= deadline:
            raise RuntimeError(f"API and worker did not become healthy: {reason}")
        time.sleep(2)
    root = get("/")
    if root["name"] != "Aimran Data Science Lab API" or root["health"] != "/health":
        raise RuntimeError(f"Unexpected API root: {root}")
    print("Health check OK", root["name"], root["version"])


if __name__ == "__main__":
    main()
