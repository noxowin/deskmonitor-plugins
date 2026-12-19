"""Build the immutable Windows x64 Python runtime for LocalSend.

The bridge is deliberately not part of this archive: MSBuild embeds bridge.py
directly, so a transport code change does not require repacking Python.
"""
import argparse
from pathlib import Path, PurePosixPath
import shutil
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED

HERE = Path(__file__).resolve().parent
PREFIX = "huawei-share-runtime/"
ROOT = "localsend-runtime/"
ALLOWED_DEPS = ("cryptography", "cffi", "_cffi_backend", "pycparser")


def zip_entry(name):
    item = ZipInfo(ROOT + name)
    item.compress_type = ZIP_DEFLATED
    return item


def build(source, output):
    output.parent.mkdir(exist_ok=True, parents=True)
    if source.resolve() == output.resolve():
        raise ValueError("runtime input and output must differ")
    temp = output.with_suffix(".tmp")
    try:
        with ZipFile(source) as original, ZipFile(temp, "w", ZIP_DEFLATED, compresslevel=6) as runtime:
            written = set()
            for item in sorted(original.infolist(), key=lambda entry: entry.filename):
                if not item.filename.startswith(PREFIX) or item.is_dir():
                    continue
                name = item.filename[len(PREFIX):]
                path = PurePosixPath(name)
                if path.is_absolute() or ".." in path.parts or "\\" in name or ":" in name:
                    raise ValueError("invalid runtime entry")
                if path.parts[0] == "pydeps":
                    if len(path.parts) < 2 or not path.parts[1].startswith(ALLOWED_DEPS):
                        continue
                elif path.parts[0] != "python":
                    continue
                if name in written:
                    raise ValueError("duplicate runtime entry")
                written.add(name)
                if name == "python/python312._pth":
                    runtime.writestr(zip_entry(name), "python312.zip\n.\n..\\pydeps\n")
                else:
                    with original.open(item) as src, runtime.open(zip_entry(name), "w") as dst:
                        shutil.copyfileobj(src, dst)
            required = {"python/python.exe", "python/python312.zip", "python/python312._pth",
                        "python/LICENSE.txt", "pydeps/cryptography/__init__.py"}
            if not required <= written or not any(
                    n.startswith("pydeps/cryptography-") and "/licenses/" in n for n in written):
                raise ValueError("incomplete Python runtime or missing licenses")
        temp.replace(output)
    finally:
        temp.unlink(missing_ok=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--source", type=Path, default=HERE.parent / "huawei-share" / "vendor" / "huawei-share-runtime.zip")
    parser.add_argument("--output", type=Path, default=HERE / "vendor" / "localsend-runtime.zip")
    args = parser.parse_args()
    build(args.source, args.output)
