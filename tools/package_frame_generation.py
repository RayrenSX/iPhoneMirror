"""Build the standalone frame bundle and pin its contents for the next app build."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import shutil
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "src/App/native/FrameGeneration"
BASE = """DirectML.dll DirectML-LICENSE.txt DirectML-NOTICES.txt
onnxruntime.dll onnxruntime_providers_shared.dll ORT-LICENSE.txt ORT-NOTICES.txt
rife_v4.22_lite.onnx rife_v4.26.onnx RIFE-LICENSE.txt
Mirract.Dlss.dll nvngx_dlssg.dll DLSS-LICENSE.txt Mirract.NvidiaFlow.dll NVOF-LICENSE.txt
Mirract.Fsr.dll amd_fidelityfx_loader_dx12.dll amd_fidelityfx_framegeneration_dx12.dll
FSR-LICENSE.md""".split()


def sha256(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--version", required=True)
    parser.add_argument("--release", required=True, help="Application release tag hosting the ZIP")
    parser.add_argument("--output", type=Path, default=ROOT / "outputs/iPhoneMirror-main/Components")
    args = parser.parse_args()
    if not re.fullmatch(r"\d+\.\d+\.\d+(-[a-zA-Z0-9]+)?", args.version):
        parser.error("Invalid component version")
    files = {name: SOURCE / name for name in BASE}
    name = f"Mirract-FrameGeneration-v{args.version}-x64.zip"
    tag = args.release
    if not re.fullmatch(r"v[0-9]+[.][0-9]+[.][0-9]+(-[a-zA-Z0-9]+)?", tag):
        parser.error("Invalid application release tag")
    args.output.mkdir(parents=True, exist_ok=True)
    target = args.output / name
    manifest = ROOT / "config/frame-components.json"
    with tempfile.TemporaryDirectory(dir=args.output) as directory:
        archive = Path(directory) / name
        entries = []
        with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_DEFLATED) as z:
            for relative, path in sorted(files.items()):
                if path.is_symlink() or not path.stat().st_size:
                    raise ValueError(relative)
                entry = zipfile.ZipInfo(relative)
                entry.compress_type = zipfile.ZIP_DEFLATED
                with path.open("rb") as src, z.open(entry, "w") as dst:
                    shutil.copyfileobj(src, dst)
                entries.append(dict(Path=relative, Size=path.stat().st_size, Sha256=sha256(path)))
        descriptor = dict(Schema=1, Version=args.version, Release=tag, Name=name,
                          Url=f"https://github.com/RayrenSX/iPhoneMirror/releases/download/{tag}/{name}",
                          Size=archive.stat().st_size, Sha256=sha256(archive), Files=entries)
        if manifest.exists():
            prior = json.loads(manifest.read_text(encoding="utf-8"))
            if prior["Version"] == args.version and prior != descriptor:
                parser.error("Changed component files require a new component version")
        archive.replace(target)
        manifest.write_text(json.dumps(descriptor, indent=2) + "\n", encoding="utf-8")
        print(target, descriptor["Size"], descriptor["Sha256"])


if __name__ == "__main__":
    main()
