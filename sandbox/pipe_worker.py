"""Serve the existing ASGI endpoints over the broker's private standard streams."""
import asyncio
import json
import os
import sys

if os.environ.get("AIMRAN_PIPE") != "1":
    raise SystemExit("Start this worker through LabBox")

wire = sys.stdout.buffer
sys.stdout = sys.stderr

import httpx
from main import app


async def serve():
    transport = httpx.ASGITransport(app=app, raise_app_exceptions=False)
    async with httpx.AsyncClient(transport=transport, base_url="http://worker", trust_env=False) as client:
        for line in sys.stdin.buffer:
            req = json.loads(line)
            response = await client.request(
                req["method"], req["path"], content=req["body"].encode(),
                headers={"content-type": "application/json"},
            )
            try:
                response.json()
                body = response.text
            except ValueError:
                body = json.dumps({"detail": "Invalid engine response"})
            wire.write((json.dumps({"status": response.status_code, "body": body}) + "\n").encode())
            wire.flush()


asyncio.run(serve())

