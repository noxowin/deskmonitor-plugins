"""Build the separate, Windows x64 Huawei Share transport archive."""

import argparse
import hashlib
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
from urllib.request import urlopen
from zipfile import ZIP_DEFLATED, ZipFile
from transport_patches import patch_sources


NEKODROP = "https://raw.githubusercontent.com/zheznanohana/nekodrop/b8173a9ac5766c9a1c46d295ccb93404c7dcbef2"
ANDROP = "https://raw.githubusercontent.com/TakeruF/androp/e16323d9adfc14af0683b5e8f602a14760516e45"
PYTHON = "https://www.python.org/ftp/python/3.12.10/python-3.12.10-embed-amd64.zip"
PYTHON_SHA256 = "4acbed6dd1c744b0376e3b1cf57ce906f9dc9e95e68824584c8099a63025a3c3"


def download(url):
    with urlopen(url, timeout=30) as response:
        return response.read()


def copy_source(url, destination):
    destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_bytes(download(url))


def stage_runtime(root, work, wheels):
    archive = work / "python.zip"
    archive.write_bytes(download(PYTHON))
    if hashlib.sha256(archive.read_bytes()).hexdigest() != PYTHON_SHA256:
        raise RuntimeError("The embeddable Python checksum does not match.")
    with ZipFile(archive) as package:
        package.extractall(root / "python")

    python = root / "python" / "python.exe"
    bridge = root / "huaweishare"
    sources = bridge / "androp" / "Sources"
    for name in ("huaweishare-bridge.py", "win_compat.py"):
        copy_source(f"{NEKODROP}/installer/huaweishare/{name}", bridge / name)
    for name in ("engine.py", "motion_photos.py", "network_routes.py", "received_files.py"):
        copy_source(f"{NEKODROP}/installer/huaweishare/shims/{name}", sources / name)
    for name in ("huawei_runtime.py", "huawei_tcp.py"):
        copy_source(f"{ANDROP}/Sources/{name}", sources / name)
    for name in ("transfer-probe", "receive-probe", "receive-channels", "auth-probe", "file-batch"):
        file = f"huawei-{name}.py"
        copy_source(f"{ANDROP}/scripts/{file}", bridge / "androp" / "scripts" / file)
    copy_source(f"{ANDROP}/LICENSE", bridge / "LICENSE")
    copy_source(f"{ANDROP}/NOTICE.en.md", bridge / "NOTICE.anDrop.md")
    (bridge / "SOURCE.txt").write_text(
        "Separate Huawei Share worker, used over stdin/stdout.\n"
        f"Windows bridge and shims (GPL-3.0-only): {NEKODROP}/installer/huaweishare/\n"
        f"Huawei runtime and probes (GPL-3.0-only): {ANDROP}/\n"
        "DeskMonitor applies Windows source streaming, file identity and progress fixes in transport_patches.py.\n",
        encoding="utf-8",
    )
    patch_sources(bridge)

    lockfile = Path(__file__).with_name("backend-requirements.txt")
    wheel_source = ["--no-index", "--find-links", str(wheels)] if wheels else []
    subprocess.run([
        sys.executable, "-m", "pip", "install", "--disable-pip-version-check", "--no-compile",
        "--only-binary=:all:", "--platform", "win_amd64", "--implementation", "cp",
        "--python-version", "3.12", "--abi", "cp312", "--require-hashes", *wheel_source,
        "--target", str(root / "pydeps"), "-r", str(lockfile),
    ], check=True)

    subprocess.run([python, "-I", "-X", "utf8", bridge / "huaweishare-bridge.py", "--selftest"], check=True)
    send = subprocess.run(
        [python, "-I", "-X", "utf8", sources / "engine.py", "--huawei-send", "--help"],
        check=True, stdout=subprocess.PIPE,
    )
    if b"--send-file" not in send.stdout:
        raise RuntimeError("The Huawei Share sender did not start.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=lambda path: Path(path).resolve())
    parser.add_argument("--wheels", type=lambda path: Path(path).resolve())
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=args.output.parent) as temporary:
        work = Path(temporary)
        root = work / "huawei-share-runtime"
        stage_runtime(root, work, args.wheels)
        pending = work / "huawei-share-runtime.zip"
        with ZipFile(pending, "w", compression=ZIP_DEFLATED) as package:
            for asset in sorted(root.rglob("*")):
                if asset.is_file() and "__pycache__" not in asset.parts:
                    package.write(asset, asset.relative_to(work))
        pending.replace(args.output)
    print(args.output)


if __name__ == "__main__":
    main()
