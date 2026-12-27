"""Runs only inside the disposable installer AppContainer.

The parent supplies HTTPS responses and accepts file bytes, never paths to open
on behalf of this worker. No target interpreter or installed hook runs here.
"""
import hashlib
import json
import os
from pathlib import Path
import shutil
import sys
import tempfile

wire = sys.stdout.buffer
sys.stdout = sys.stderr


def send(op, **fields):
    wire.write(json.dumps(dict(op=op, **fields)).encode("ascii") + b"\n")
    wire.flush()


def fetch(request):
    if request.method != "GET" or "Range" in request.headers:
        raise RuntimeError("Only complete wheel and index downloads are permitted")
    send("get", url=request.url)
    response = json.loads(sys.stdin.buffer.readline(2048))
    data = tempfile.TemporaryFile()
    while True:
        size = int.from_bytes(read_exact(4), "little")
        if size == 0:
            break
        if size > 65536:
            raise ValueError("Invalid block length")
        data.write(read_exact(size))
    length = data.tell()
    data.seek(0)
    return data, length, response


def read_exact(size):
    data = sys.stdin.buffer.read(size)
    if len(data) != size:
        raise EOFError("Installer relay disconnected")
    return data


def install():
    if not sys.flags.isolated or not sys.flags.no_site:
        raise RuntimeError("Requires isolated Python with site disabled")
    # A Windows 0700 ACL omits the AppContainer SID. Inherit the private
    # container ACL on temp directories instead. No host ACL is modified.
    mkdir = os.mkdir

    def private_mkdir(path, mode=0o777, *, dir_fd=None):
        return mkdir(path, 0o777 if mode == 0o700 else mode, dir_fd=dir_fd)

    os.mkdir = private_mkdir
    bundled, = (Path(sys.base_prefix) / "Lib/ensurepip/_bundled").glob("pip-*.whl")
    sys.path.insert(0, str(bundled))
    from pip._internal.cli.main import main
    from pip._internal.network.session import PipSession
    from pip._vendor.requests.adapters import HTTPAdapter
    from pip._vendor.urllib3.response import HTTPResponse
    from pip._vendor.packaging.utils import parse_wheel_filename

    class Relay(HTTPAdapter):
        def send(self, request, **kwargs):
            data, length, reply = fetch(request)
            raw = HTTPResponse(body=data, preload_content=False, status=reply["status"],
                               headers={"Content-Type": reply["type"], "Content-Length": str(length)})
            return self.build_response(request, raw)

    original_init = PipSession.__init__

    def session_init(session, *args, **kwargs):
        original_init(session, *args, **kwargs)
        session.mount("https://", Relay())

    PipSession.__init__ = session_init
    inbox = Path.cwd()
    common = ["--isolated", "--no-input", "--no-cache-dir", "--disable-pip-version-check",
              "--only-binary=:all:", "--progress-bar", "off", "--retries", "0"]
    with tempfile.TemporaryDirectory() as tmp:
        work = Path(tmp)
        wheels = work / "wheels"
        wheels.mkdir()
        site = work / "site"
        os.devnull = str(work / "null")
        Path(os.devnull).touch()
        os.environ["PIP_CONFIG_FILE"] = os.devnull
        result = main(["download", *common, "--dest", str(wheels), "--find-links", str(inbox),
                       "--index-url", "https://pypi.org/simple/", "-r", str(inbox / "requirements.in")])
        if result:
            raise SystemExit(result)
        pins = []
        for wheel in sorted(wheels.iterdir()):
            name, version, _, _ = parse_wheel_filename(wheel.name)
            with wheel.open("rb") as stream:
                digest = hashlib.file_digest(stream, "sha256").hexdigest()
            pins.append(f"{name}=={version} --hash=sha256:{digest}")
        if not pins:
            raise RuntimeError("No wheels selected")
        lock = work / "requirements.lock"
        lock.write_text("\n".join(pins) + "\n", encoding="ascii")
        send("offline")
        result = main(["install", *common, "--no-compile", "--no-index", "--find-links", str(wheels),
                       "--target", str(site), "--require-hashes", "-r", str(lock)])
        if result:
            raise SystemExit(result)
        send("lock", pins=pins)
        for path in site.rglob("*"):
            if path.is_file():
                send("file", path=path.relative_to(site).as_posix(), size=path.stat().st_size)
                with path.open("rb") as source:
                    shutil.copyfileobj(source, wire, 65536)
        send("done")


if __name__ == "__main__":
    install()
