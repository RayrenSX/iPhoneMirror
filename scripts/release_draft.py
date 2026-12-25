"""Bind a reviewed GitHub draft to its successful tag build, without rebuilding."""
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from datetime import datetime, timezone

from ci_scope import validate_manifest


def gh(*args, optional=False):
    result = subprocess.run(["gh", *args], stdout=subprocess.PIPE,
                            stderr=subprocess.PIPE if optional else None)
    if result.returncode:
        if optional and result.stderr.strip() == b"release not found":
            return None
        if result.stderr:
            print(result.stderr.decode("utf-8", errors="replace"), file=sys.stderr)
        result.check_returncode()
    return result.stdout.decode("utf-8")


def view(tag, optional=False):
    response = gh("release", "view", tag, "--json",
                  "databaseId,tagName,isDraft,isPrerelease,body,assets", optional=optional)
    return json.loads(response) if response is not None else None


def normalized(body):
    return body.replace("\r\n", "\n").rstrip()


def check_draft(draft, receipt, partial=False):
    entry = receipt["entry"]
    tag = entry["tag_name"]
    validate_manifest([], [entry], tag)
    if (type(receipt["release_id"]) is not int or receipt["release_id"] <= 0
            or draft["databaseId"] != receipt["release_id"] or draft["tagName"] != tag
            or not draft["isDraft"] or draft["isPrerelease"] != entry["prerelease"]):
        raise ValueError("Release identity, draft state or channel changed")
    expected = {a["name"]: a for a in entry["assets"]}
    for asset in draft["assets"]:
        item = expected.pop(asset["name"], None)
        if (not item or asset["state"] != "uploaded" or item["size"] != asset["size"]
                or item["digest"] != asset["digest"]):
            raise ValueError(f"Unexpected or modified attachment: {asset['name']}")
    if (expected and not partial) or normalized(draft["body"] or "") != normalized(receipt["notes"]):
        raise ValueError("Draft attachments or notes differ from the verified build")
    return list(expected)


def prepare(tag, temp):
    entry = json.loads((temp / "entry.json").read_bytes())
    validate_manifest([], [entry], tag)
    notes = Path(os.environ["RELEASE_NOTES"])
    source = os.environ["GITHUB_SHA"]
    draft = view(tag, optional=True)
    if draft is None:
        gh("release", "create", tag, "--draft", "--verify-tag", "--target", source,
           "--title", f"Mirract {tag}", "--notes-file", str(notes),
           f"--prerelease={str(entry['prerelease']).lower()}")
        draft = view(tag)
    receipt = dict(source=source, release_id=draft["databaseId"], entry=entry,
                   notes=notes.read_text(encoding="utf-8"))
    # Initialize an empty staging draft (possibly with the pinned GPU package).
    # Never replace existing notes or add files to a draft with different notes.
    if (not (draft["body"] or "").strip()
            and all(a["name"].startswith("Mirract-FrameGeneration-") for a in draft["assets"])):
        check_draft(dict(draft, body=receipt["notes"], isPrerelease=entry["prerelease"]),
                    receipt, partial=True)
        gh("api", "--method", "PATCH", f"repos/{{owner}}/{{repo}}/releases/{receipt['release_id']}",
           "-F", f"body=@{notes}", "-F", f"prerelease={str(entry['prerelease']).lower()}", "--silent")
        draft = view(tag)
    missing = check_draft(draft, receipt, partial=True)
    if missing:
        gh("release", "upload", tag, *(f"outputs/releases/{name}" for name in missing))
    check_draft(view(tag), receipt)
    directory = temp / "reviewed"
    directory.mkdir(exist_ok=True)
    (directory / "receipt.json").write_text(json.dumps(receipt), encoding="utf-8")


def verify_run(run, tag):
    if (run["path"] != ".github/workflows/release.yml" or run["event"] != "push"
            or run["head_branch"] != tag or run["conclusion"] != "success"
            or not re.fullmatch("[0-9a-f]{40}", run["head_sha"])):
        raise ValueError("Expected a successful release draft build for this tag")


def restore(tag, temp):
    run_id = os.environ["DRAFT_RUN_ID"]
    if not re.fullmatch(r"[1-9]\d*", run_id):
        raise ValueError("Invalid draft run ID")
    repo = os.environ["GITHUB_REPOSITORY"]
    run = json.loads(gh("api", f"repos/{repo}/actions/runs/{run_id}"))
    verify_run(run, tag)
    directory = temp / "reviewed"
    gh("run", "download", run_id, "--name", f"reviewed-{run['run_attempt']}", "--dir", str(directory))
    receipt = json.loads((directory / "receipt.json").read_bytes())
    source = run["head_sha"]
    if receipt["source"] != source or receipt["entry"]["tag_name"] != tag:
        raise ValueError("Receipt does not belong to the selected source and tag")
    actual = subprocess.check_output(["git", "rev-parse", "refs/tags/" + tag + "^{commit}"]).decode().strip()
    if actual != source:
        raise ValueError("The tag moved since the draft build")
    subprocess.run(["git", "merge-base", "--is-ancestor", source, "HEAD"], check=True)
    check_draft(view(tag), receipt)
    notes = temp / "verified-notes.md"
    notes.write_text(receipt["notes"], encoding="utf-8")
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        print(f"sha={source}\npath={notes}\nrelease_id={receipt['release_id']}", file=output)


def merge(tag, temp):
    receipt = json.loads((temp / "reviewed/receipt.json").read_bytes())
    path = Path("updates/releases.json")
    before = json.loads(path.read_bytes())
    entry = receipt["entry"]
    previous = next((r for r in before if r["tag_name"] == tag), None)
    # Keep the reviewed identity available to a later, independent Gitee retry.
    entry["source_sha"] = receipt["source"]
    entry["github_release_id"] = receipt["release_id"]
    if previous and any(key in previous and previous[key] != entry[key]
                        for key in ("source_sha", "github_release_id")):
        raise ValueError("The manifest already pins a different release for this tag")
    entry["published_at"] = (previous["published_at"] if previous else
                             datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"))
    after = [entry] + [r for r in before if r["tag_name"] != tag]
    validate_manifest(before, after, tag)
    path.write_text(json.dumps(after, indent=2, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")


if __name__ == "__main__":
    release_tag = os.environ["RELEASE_TAG"]
    if not re.fullmatch(r"v\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?", release_tag):
        raise ValueError("Invalid release tag")
    root = Path(os.environ["RUNNER_TEMP"])
    if sys.argv[1] == "prepare":
        prepare(release_tag, root)
    elif sys.argv[1] == "restore":
        restore(release_tag, root)
    elif sys.argv[1] == "merge":
        merge(release_tag, root)
    elif sys.argv[1] == "recheck":
        check_draft(view(release_tag), json.loads((root / "reviewed/receipt.json").read_bytes()))
    else:
        raise ValueError("Unknown release operation")
