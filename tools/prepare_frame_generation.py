"""Fetch pinned upstream releases for the optional Windows x64 frame generation providers."""
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import urllib.request
import zipfile

ROOT = Path(__file__).resolve().parents[1]
CACHE = ROOT / "work"
DEST = ROOT / "src/App/native/FrameGeneration"
ORT = "microsoft.ml.onnxruntime.directml"
DML = "microsoft.ai.directml"
MODELS = "https://github.com/AmusementClub/vs-mlrt/releases/download/external-models/"


def fetch(url, digest):
    archive = CACHE / url.rsplit("/", 1)[1]
    if not archive.exists() or checksum(archive) != digest:
        with tempfile.TemporaryDirectory(dir=CACHE) as folder:
            tmp = Path(folder) / archive.name
            with urllib.request.urlopen(url, timeout=120) as response, tmp.open("wb") as f:
                shutil.copyfileobj(response, f)
            if checksum(tmp) != digest:
                raise ValueError(f"Checksum mismatch for {archive.name}")
            tmp.replace(archive)
    return archive


def checksum(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def nuget(name, version, digest, files):
    url = f"https://api.nuget.org/v3-flatcontainer/{name}/{version}/{name}.{version}.nupkg"
    with zipfile.ZipFile(fetch(url, digest)) as archive:
        for source, target in files.items():
            (DEST / target).write_bytes(archive.read(source))


def prepare_sdks():
    manifest = json.loads(Path(__file__).with_name("frame_sdk_hashes.json").read_text())
    for folder, sdk in manifest.items():
        for name, digest in sdk["files"].items():
            path = CACHE / folder / name
            if not path.is_file() or checksum(path) != digest:
                path.parent.mkdir(parents=True, exist_ok=True)
                suffix = f"{sdk['repository']}/{sdk['commit']}/{name}"
                data = urllib.request.urlopen("https://raw.githubusercontent.com/" + suffix, timeout=120).read()
                if data.startswith(b"version https://git-lfs"):
                    data = urllib.request.urlopen("https://media.githubusercontent.com/media/" + suffix, timeout=120).read()
                if hashlib.sha256(data).hexdigest() != digest:
                    raise ValueError(f"Checksum mismatch for {name}")
                path.write_bytes(data)
            if path.suffix == ".dll":
                shutil.copyfile(path, DEST / path.name)
    # Use only CUDA driver API headers. The runtime is supplied by the GPU driver.
    headers = fetch(
        "https://files.pythonhosted.org/packages/59/df/e7c3a360be4f7b93cee39271b792669baeb3846c58a4df6dfcf187a7ffab/"
        "nvidia_cuda_runtime_cu12-12.9.79-py3-none-win_amd64.whl",
        "8e018af8fa02363876860388bd10ccb89eb9ab8fb0aa749aaf58430a9f7c4891")
    with zipfile.ZipFile(headers) as archive:
        for header in ("cuda.h", "cudaD3D11.h"):
            name = "nvidia/cuda_runtime/include/" + header
            path = CACHE / "nvof-sdk" / name
            if not path.exists() or path.read_bytes() != archive.read(name):
                archive.extract(name, CACHE / "nvof-sdk")
    license_text = (CACHE / "nvof-sdk/nvOpticalFlowCommon.h").read_text().split("*/", 1)[0]
    (DEST / "NVOF-LICENSE.txt").write_text(license_text + "*/\n", encoding="utf-8")
    shutil.copyfile(CACHE / "dlss-sdk/LICENSE.txt", DEST / "DLSS-LICENSE.txt")
    shutil.copyfile(CACHE / "fsr-sdk/docs/license.md", DEST / "FSR-LICENSE.md")


def main():
    CACHE.mkdir(exist_ok=True)
    DEST.mkdir(exist_ok=True, parents=True)
    prepare_sdks()
    nuget(ORT, "1.24.4", "57e9f11b73437bef7a309496135d4c1f96b1a8e9ddba60013fa27bfc1d788681", {
        "runtimes/win-x64/native/onnxruntime.dll": "onnxruntime.dll",
        "runtimes/win-x64/native/onnxruntime_providers_shared.dll": "onnxruntime_providers_shared.dll",
        "LICENSE": "ORT-LICENSE.txt", "ThirdPartyNotices.txt": "ORT-NOTICES.txt"})
    nuget(DML, "1.15.4", "4e7cb7ddce8cf837a7a75dc029209b520ca0101470fcdf275c1f49736a3615b9", {
        "bin/x64-win/DirectML.dll": "DirectML.dll", "LICENSE.txt": "DirectML-LICENSE.txt",
        "ThirdPartyNotices.txt": "DirectML-NOTICES.txt"})
    for model, digest in (
        ("rife_v4.22_lite", "e7c3872fd217663911f0b89a5940bdc314f5a061fd5fa8639fd1674d31d2f1cf"),
        ("rife_v4.26", "dfdabd84a2a3db773f87604b8cc255e94a6a72f13550d910ccd3b4ee2606cd4f"),
    ):
        archive = fetch(MODELS + model + ".7z", digest)
        with tempfile.TemporaryDirectory(dir=CACHE) as tmp:
            member = f"rife_v2/{model}.onnx"
            subprocess.run(["tar.exe", "-xf", archive, "-C", tmp, member], check=True)
            (Path(tmp) / member).replace(DEST / Path(member).name)
    shutil.copyfile(ROOT / "third_party/onnxruntime/RIFE-LICENSE.txt", DEST / "RIFE-LICENSE.txt")
    print(f"RIFE DirectML components ready in {DEST}")


if __name__ == "__main__":
    main()
