"""Select cheap checks only when the complete Git diff proves they suffice."""
import json
import os
import re
import subprocess
from pathlib import Path


def git(*args):
    return subprocess.check_output(["git", *args], stderr=subprocess.DEVNULL)


def files_changed(base):
    raw = git("diff", "--no-renames", "--name-only", "-z", base, "HEAD")
    return [p.decode() for p in raw.split(b"\0") if p]


def validate_manifest(before, after, tag):
    if not re.fullmatch(r"v\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?", tag):
        raise ValueError("Invalid release tag")
    for data in (before, after):
        if not isinstance(data, list) or len({r["tag_name"] for r in data}) != len(data):
            raise ValueError("Expected an array with distinct release tags")
    if not after or after[0]["tag_name"] != tag or after[1:] != [r for r in before if r["tag_name"] != tag]:
        raise ValueError("Only the selected release may change")
    entry = after[0]
    if "source_sha" in entry or "github_release_id" in entry:
        if (not re.fullmatch("[0-9a-f]{40}", entry.get("source_sha", ""))
                or type(entry.get("github_release_id")) is not int or entry["github_release_id"] <= 0):
            raise ValueError("Invalid source or release identity")
    if entry["draft"] is not False or entry["prerelease"] is not ("-" in tag):
        raise ValueError("Incorrect release channel")
    if not entry["body"].strip() or not all(entry["localized_notes"][k].strip() for k in ("zh-CN", "zh-TW", "zh-HK", "ja-JP")):
        raise ValueError("Missing release notes")
    required = {f"Mirract-Setup-{tag}-x64.exe", f"Mirract-{tag}-win-x64.zip",
                f"Mirract-{tag}-win-x64-sbom.spdx.json", "SHA256SUMS.txt",
                f"Mirract-UxPlay-{tag}-win-x64.zip"}
    assets = entry["assets"]
    names = {a["name"] for a in assets}
    if len(assets) != 6 or len(names) != 6 or not required < names or not re.fullmatch(
            r"Mirract-FrameGeneration-v[0-9A-Za-z.-]+-x64\.zip", next(iter(names - required))):
        raise ValueError("Invalid asset list")
    for a in assets:
        url = f"https://github.com/RayrenSX/iPhoneMirror/releases/download/{tag}/{a['name']}"
        if a["browser_download_url"] != url or a["size"] <= 0 or not re.fullmatch(r"sha256:[0-9a-f]{64}", a["digest"]):
            raise ValueError(f"Invalid release metadata for {a['name']}")


def docs_only(paths):
    return bool(paths) and all(
        re.fullmatch(r"README(?:\.[\w-]+)?\.md|docs/.+\.md", path)
        and path != "docs/DRIVER_DEPENDENCIES.md" for path in paths)


def scope(event, payload):
    if event == "workflow_dispatch":
        tag = payload["inputs"].get("manifest_tag")
        if not tag:
            return "full"
        ref = os.environ["GITHUB_REF"]
        if not re.fullmatch(r"refs/heads/automation/release-manifest-" + re.escape(tag) + r"-\d+-\d+", ref):
            raise ValueError("Expected a temporary release manifest branch")
        if files_changed("HEAD^") != ["updates/releases.json"] or len(git("rev-list", "--parents", "-1", "HEAD").split()) != 2:
            raise ValueError("Manifest validation requires a single-parent, manifest-only commit")
        validate_manifest(json.loads(git("show", "HEAD^:updates/releases.json")),
                          json.loads(git("show", "HEAD:updates/releases.json")), tag)
        return "manifest"
    base = payload["pull_request"]["base"]["sha"] if event == "pull_request" else payload["before"]
    try:
        if re.fullmatch("[0-9a-f]{40}", base) and docs_only(files_changed(base)):
            return "docs"
    except (subprocess.CalledProcessError, UnicodeError):
        # A shallow checkout may lack the previous tip of a multi-commit push.
        pass
    return "full"


if __name__ == "__main__":
    event_data = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_bytes())
    selected = scope(os.environ["GITHUB_EVENT_NAME"], event_data)
    print(f"Validation scope: {selected}")
    if "GITHUB_STEP_SUMMARY" in os.environ:
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as summary:
            print(f"Validation scope: **{selected}**", file=summary)
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        print(f"scope={selected}", file=output)
