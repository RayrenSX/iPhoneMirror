"""Verify a public frame package or a local ZIP against the pinned application manifest."""
import argparse
import hashlib
import json
from pathlib import Path
import tempfile
import urllib.request
import zipfile


def check(condition, message):
    if not condition:
        raise ValueError(message)


def verify(path, package):
    check(path.stat().st_size == package["Size"], "ZIP size mismatch")
    with path.open("rb") as f:
        check(hashlib.file_digest(f, "sha256").hexdigest() == package["Sha256"], "ZIP hash mismatch")
    with zipfile.ZipFile(path) as z:
        entries = {f["Path"]: f for f in package["Files"]}
        check(len(entries) == len(package["Files"]) == len(z.infolist()), "Unexpected entry count")
        for item in z.infolist():
            expected = entries.pop(item.filename)
            check(item.file_size == expected["Size"], item.filename)
            with z.open(item) as data:
                check(hashlib.file_digest(data, "sha256").hexdigest() == expected["Sha256"], item.filename)
    print(f"Verified {path.name}, {package['Size']} bytes, {len(package['Files'])} files")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("zip", nargs="?", type=Path, help="Omit to download from the public release")
    args = parser.parse_args()
    manifest = Path(__file__).resolve().parents[1] / "config/frame-components.json"
    package = json.loads(manifest.read_bytes())
    if args.zip:
        verify(args.zip, package)
    else:
        with tempfile.TemporaryDirectory() as folder:
            archive = Path(folder) / package["Name"]
            with urllib.request.urlopen(package["Url"], timeout=120) as response, archive.open("xb") as out:
                check(response.status == 200, "Unexpected HTTP status")
                while chunk := response.read(1024 * 1024):
                    check(out.tell() + len(chunk) <= package["Size"], "Unexpected response size")
                    out.write(chunk)
            verify(archive, package)
