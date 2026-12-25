"""Mirror a published, verified release to Gitee. Never force-update a tag or branch."""
import base64
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request

from ci_scope import validate_manifest

GITEE = "https://gitee.com/RayrenSX/Mirract.git"
API = "https://gitee.com/api/v5/repos/RayrenSX/Mirract/releases"


def git(*args, **kwargs):
    return subprocess.check_output(["git", *args], **kwargs).decode().strip()


def request(url, method="GET", fields=None):
    data = urllib.parse.urlencode(fields).encode() if fields else None
    req = urllib.request.Request(url, data=data, method=method)
    try:
        with urllib.request.urlopen(req, timeout=30) as response:
            return json.load(response)
    except urllib.error.HTTPError as error:
        if method == "GET" and error.code == 404:
            return None
        raise


def release_body(entry):
    lines = [entry["localized_notes"]["zh-CN"], "", "## 下载", ""]
    for asset in entry["assets"]:
        lines.append(f"- [{asset['name']}]({asset['browser_download_url']})"
                     f" ({asset['size']:,} bytes) `{asset['digest']}`")
    return "\n".join(lines)


def mirror_commit(main, mirror):
    base = git("merge-base", main, mirror)
    changes = git("diff", "--no-renames", "--name-only", base, mirror).splitlines()
    if set(changes) - {"README.md"}:
        # Earlier mirrors replayed commits with different IDs. Accept only
        # an exact historical source tree apart from the localized homepage.
        for candidate in git("rev-list", "--first-parent", f"{base}..{main}").splitlines():
            if not git("diff", "--name-only", candidate, mirror, "--", ".", ":(exclude)README.md"):
                break
        else:
            raise ValueError("Gitee contains unmerged changes. Reconcile them before retrying.")
    if git("rev-parse", f"{main}:README.md") != git("rev-parse", f"{main}:README.en.md"):
        raise ValueError("GitHub must use the English README")
    chinese = git("rev-parse", f"{main}:README.zh-CN.md")
    # Only the temporary index changes. The runner checkout remains on GitHub main.
    index = Path(os.environ["RUNNER_TEMP"]) / "gitee-release.index"
    env = dict(os.environ, GIT_INDEX_FILE=str(index))
    git("read-tree", main, env=env)
    git("update-index", "--cacheinfo", f"100644,{chinese},README.md", env=env)
    tree = git("write-tree", env=env)
    if git("rev-parse", f"{mirror}^{{tree}}") == tree and base == main:
        return mirror
    parents = ["-p", mirror] if main == mirror else ["-p", mirror, "-p", main]
    return git("-c", "user.name=github-actions[bot]", "-c", "user.email=41898282+github-actions[bot]@users.noreply.github.com",
               "commit-tree", tree, *parents, "-m", "Sync release and retain the Chinese README")


def sync(tag):
    token = os.environ.pop("GITEE_TOKEN", "")
    if not token:
        raise ValueError("Configure GITEE_TOKEN, then retry only the Gitee job")
    if not re.fullmatch(r"v\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?", tag):
        raise ValueError("Invalid release tag")
    main = git("rev-parse", "HEAD")
    ref = "refs/tags/" + tag
    sha = git("rev-parse", ref + "^{commit}")
    git("merge-base", "--is-ancestor", sha, main)
    entry = next(r for r in json.loads(Path("updates/releases.json").read_bytes()) if r["tag_name"] == tag)
    validate_manifest([], [entry], tag)
    public = request(f"https://api.github.com/repos/RayrenSX/iPhoneMirror/releases/tags/{tag}")
    if (not public or public["tag_name"] != tag or public["draft"]
            or public["prerelease"] != entry["prerelease"]
            or ("source_sha" in entry and (entry["source_sha"] != sha
                or entry["github_release_id"] != public["id"]))
            or sorted((a["browser_download_url"], a["size"], a["digest"]) for a in public["assets"])
            != sorted((a["browser_download_url"], a["size"], a["digest"]) for a in entry["assets"])):
        raise ValueError("GitHub release and manifest disagree")
    git("fetch", "--no-tags", GITEE, "refs/heads/main")
    mirror = git("rev-parse", "FETCH_HEAD")
    target = mirror_commit(main, mirror)
    existing = git("ls-remote", GITEE, ref)
    if existing and existing.split()[0] != git("rev-parse", ref):
        raise ValueError("Gitee already has a different source tag")
    url = f"{API}/tags/{tag}"
    current = request(url)
    if current is not None and current["target_commitish"] != sha:
        raise ValueError("Existing Gitee release targets another source")
    auth = base64.b64encode(f"RayrenSX:{token}".encode()).decode()
    env = dict(os.environ, GIT_CONFIG_COUNT="1", GIT_CONFIG_KEY_0="http.https://gitee.com/.extraheader",
               GIT_CONFIG_VALUE_0="Authorization: Basic " + auth, GIT_TERMINAL_PROMPT="0")
    git("push", GITEE, f"{target}:refs/heads/main", f"{ref}:{ref}", env=env)
    if (git("ls-remote", GITEE, ref).split()[0] != git("rev-parse", ref)
            or git("ls-remote", GITEE, "refs/heads/main").split()[0] != target):
        raise ValueError("Gitee tag or main verification failed")
    body = release_body(entry)
    fields = dict(access_token=token, name=public["name"], tag_name=tag, target_commitish=sha,
                  prerelease=str(entry["prerelease"]).lower(), body=body)
    if current:
        request(f"{API}/{current['id']}", "PATCH", fields)
    else:
        request(API, "POST", fields)
    result = request(url)
    if (not result or result["tag_name"] != tag or result["target_commitish"] != sha
            or result["prerelease"] != entry["prerelease"] or result["name"] != public["name"]
            or result["body"].replace("\r\n", "\n").strip() != body.replace("\r\n", "\n").strip()):
        raise ValueError("Gitee release or download links differ from the verified release")
    print(f"Verified Gitee main, Chinese README, tag and release at https://gitee.com/RayrenSX/Mirract/releases/tag/{tag}")


if __name__ == "__main__":
    sync(sys.argv[1])
