"""Offline release/CI contracts. Never push, create tags, or publish releases."""
import copy
from contextlib import chdir
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "scripts"))
import ci_scope
import release_draft as release
import sync_gitee_release as gitee

TAG = "v1.8.6-pre3"
SOURCE = "a" * 40


class ReleaseWorkflowTests(unittest.TestCase):
    def setUp(self):
        data = json.loads((ROOT / "updates/releases.json").read_bytes())
        self.entry = next(r for r in data if r["tag_name"] == TAG)
        self.previous = next(r for r in data if r["tag_name"] == "v1.8.6-pre2")
        self.receipt = dict(source=SOURCE, entry=self.entry, release_id=7, notes="Release\nnotes\n")
        self.draft = dict(tagName=TAG, databaseId=7, isDraft=True, isPrerelease=True,
                          body="Release\r\nnotes", assets=[dict(a, state="uploaded") for a in self.entry["assets"]])
        self.run = dict(path=".github/workflows/release.yml", event="push", head_branch=TAG,
                        head_sha=SOURCE, conclusion="success", run_attempt=1)

    def test_large_installer_can_be_published(self):
        workflow = (ROOT / ".github/workflows/release.yml").read_text(encoding="utf-8")
        package = (ROOT / "scripts/package_release.ps1").read_text(encoding="utf-8")
        self.assertNotIn("MaximumInstallerBytes", workflow + package)
        self.assertNotIn("EnforceInstallerSizeLimit", workflow + package)
        self.assertIn("-RequireCoreDeviceDecoder", workflow)
        setup = next(a for a in self.entry["assets"] if a["name"].endswith(".exe"))
        setup["size"] = 250 * 1024 * 1024
        ci_scope.validate_manifest([], [self.entry], TAG)
        with self.assertRaisesRegex(ValueError, "Unexpected or modified attachment"):
            release.check_draft(self.draft, self.receipt)
        next(a for a in self.draft["assets"] if a["name"] == setup["name"])["size"] = setup["size"]
        self.assertEqual(release.check_draft(self.draft, self.receipt), [])

    def test_docs_require_complete_diff(self):
        self.assertTrue(ci_scope.docs_only(["README.zh-CN.md", "docs/en/DEVELOPMENT.md"]))
        for paths in ([], ["docs/DRIVER_DEPENDENCIES.md"], ["README.md", "src/main.cpp"],
                      ["docs/test.ps1"], ["updates/releases.json"], ["CHANGELOG.md"]):
            self.assertFalse(ci_scope.docs_only(paths))
        with patch.object(ci_scope, "git", side_effect=subprocess.CalledProcessError(1, "git")):
            self.assertEqual(ci_scope.scope("push", {"before": SOURCE}), "full")
        self.assertEqual(ci_scope.scope("workflow_dispatch", {"inputs": {}}), "full")

    def test_manifest_scope_requires_matching_branch_and_only_one_changed_file(self):
        payload = {"inputs": {"manifest_tag": TAG}}
        with patch.dict(os.environ, GITHUB_REF="refs/heads/main"), self.assertRaises(ValueError):
            ci_scope.scope("workflow_dispatch", payload)
        with patch.dict(os.environ, GITHUB_REF=f"refs/heads/automation/release-manifest-{TAG}-33-1"):
            with patch.object(ci_scope, "git", return_value=b"updates/releases.json\0build.ps1\0"), self.assertRaises(ValueError):
                ci_scope.scope("workflow_dispatch", payload)
            with patch.object(ci_scope, "git", side_effect=[
                    b"updates/releases.json\0", b"head parent", b"[]", json.dumps([self.entry]).encode()]):
                self.assertEqual(ci_scope.scope("workflow_dispatch", payload), "manifest")

    def test_manifest_protects_existing_versions_and_asset_identity(self):
        before = [self.previous]
        after = [self.entry, self.previous]
        ci_scope.validate_manifest(before, after, TAG)
        for broken in ([self.entry], after + before, [self.entry, dict(self.previous, body="changed")],
                       [dict(self.entry, prerelease=False), self.previous]):
            with self.assertRaises(ValueError):
                ci_scope.validate_manifest(before, broken, TAG)
        for field, value in (("size", 0), ("digest", "invalid"), ("browser_download_url", "https://example.org"),
                             ("name", "unknown.exe")):
            broken = copy.deepcopy(after)
            broken[0]["assets"][0][field] = value
            with self.assertRaises(ValueError):
                ci_scope.validate_manifest(before, broken, TAG)

    def test_draft_and_channel_must_match_receipt(self):
        release.check_draft(self.draft, self.receipt)
        for key, value in (("isDraft", False), ("isPrerelease", False), ("body", "changed"),
                           ("tagName", "v2.0.0"), ("databaseId", 42), ("assets", [])):
            with self.assertRaises(ValueError):
                release.check_draft(dict(self.draft, **{key: value}), self.receipt)

    def test_stable_release_channel(self):
        entry = json.loads(json.dumps(self.entry).replace(TAG, "v1.8.6"))
        entry["prerelease"] = False
        draft = dict(self.draft, tagName="v1.8.6", isPrerelease=False,
                     assets=[dict(a, state="uploaded") for a in entry["assets"]])
        release.check_draft(draft, dict(self.receipt, entry=entry))

    def test_no_overwrite_even_when_only_some_assets_exist(self):
        partial = dict(self.draft, assets=self.draft["assets"][:-1])
        self.assertEqual(release.check_draft(partial, self.receipt, partial=True),
                         [self.draft["assets"][-1]["name"]])
        for key, value in (("state", "new"), ("digest", "sha256:" + "0" * 64), ("size", 0)):
            changed = copy.deepcopy(partial)
            changed["assets"][0][key] = value
            with self.assertRaises(ValueError):
                release.check_draft(changed, self.receipt, partial=True)

    def test_only_missing_release_allows_creation(self):
        for error in (b"release not found\n", b"timeout", b"HTTP 403"):
            failure = subprocess.CompletedProcess(["gh"], 1, stdout=b"", stderr=error)
            with patch.object(subprocess, "run", return_value=failure), patch("builtins.print"):
                if error.startswith(b"release not found"):
                    self.assertIsNone(release.view(TAG, optional=True))
                else:
                    with self.assertRaises(subprocess.CalledProcessError):
                        release.view(TAG, optional=True)

    def test_changed_notes_stop_partial_upload_before_writing(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            notes = root / "notes.md"
            notes.write_text(self.receipt["notes"], encoding="utf-8")
            (root / "entry.json").write_text(json.dumps(self.entry), encoding="utf-8")
            for assets in ([], self.draft["assets"][:1], self.draft["assets"][:-1]):
                changed = dict(self.draft, body="manual change", assets=assets)
                with patch.dict(os.environ, GITHUB_SHA=SOURCE, RELEASE_NOTES=str(notes)), \
                        patch.object(release, "view", return_value=changed), patch.object(release, "gh") as client:
                    with self.assertRaises(ValueError):
                        release.prepare(TAG, root)
                    client.assert_not_called()

    def test_staged_gpu_is_verified_and_not_reuploaded(self):
        gpu = next(a for a in self.draft["assets"] if "FrameGeneration" in a["name"])
        staged = dict(self.draft, assets=[gpu])
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            notes = root / "notes.md"
            notes.write_text(self.receipt["notes"], encoding="utf-8")
            (root / "entry.json").write_text(json.dumps(self.entry), encoding="utf-8")
            with patch.dict(os.environ, GITHUB_SHA=SOURCE, RELEASE_NOTES=str(notes)), \
                    patch.object(release, "view", side_effect=[
                        dict(staged, body="", isPrerelease=False), staged, self.draft]), \
                    patch.object(release, "gh") as client:
                release.prepare(TAG, root)
                edit, upload = client.call_args_list
                self.assertIn("repos/{owner}/{repo}/releases/7", edit.args)
                self.assertIn("prerelease=true", edit.args)
                self.assertEqual(len(upload.args[3:]), 5)
                self.assertNotIn("outputs/releases/" + gpu["name"], upload.args)

    def test_wrong_build_cannot_publish(self):
        release.verify_run(self.run, TAG)
        for key, value in (("event", "pull_request"), ("head_branch", "main"),
                           ("path", ".github/workflows/windows-build.yml"), ("conclusion", "failure")):
            with self.assertRaises(ValueError):
                release.verify_run(dict(self.run, **{key: value}), TAG)

    def test_prepare_then_merge_keeps_reviewed_bytes_and_prior_releases(self):
        with tempfile.TemporaryDirectory() as tmp, chdir(tmp):
            root = Path(tmp)
            notes = root / "notes.md"
            notes.write_text(self.receipt["notes"], encoding="utf-8")
            (root / "entry.json").write_text(json.dumps(self.entry), encoding="utf-8")
            empty = dict(self.draft, assets=[])
            with patch.dict(os.environ, GITHUB_SHA=SOURCE, RELEASE_NOTES=str(notes)), \
                    patch.object(release, "view", side_effect=[None, empty, self.draft]), \
                    patch.object(release, "gh") as client:
                release.prepare(TAG, root)
                create, upload = client.call_args_list
                self.assertIn("--prerelease=true", create.args)
                self.assertEqual(upload.args[:3], ("release", "upload", TAG))
                self.assertNotIn("--clobber", upload.args)
                self.assertEqual(len(upload.args[3:]), 6)
            path = root / "updates/releases.json"
            path.parent.mkdir()
            path.write_text(json.dumps([self.previous]), encoding="utf-8")
            release.merge(TAG, root)
            merged = json.loads(path.read_bytes())
            self.assertEqual(merged[0]["assets"], self.entry["assets"])
            self.assertEqual(merged[0]["source_sha"], SOURCE)
            self.assertEqual(merged[0]["github_release_id"], 7)
            self.assertEqual(merged[1:], [self.previous])
            release.merge(TAG, root)
            self.assertEqual(merged, json.loads(path.read_bytes()))
            merged[0]["github_release_id"] = 8
            path.write_text(json.dumps(merged), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "different release"):
                release.merge(TAG, root)
            self.assertEqual(merged, json.loads(path.read_bytes()))

    def test_restore_verifies_source_without_downloading_binaries(self):
        with tempfile.TemporaryDirectory() as tmp, patch.dict(os.environ, DRAFT_RUN_ID="42",
                GITHUB_REPOSITORY="RayrenSX/iPhoneMirror", GITHUB_OUTPUT=str(Path(tmp) / "out")):
            directory = Path(tmp) / "reviewed"
            directory.mkdir()
            (directory / "receipt.json").write_text(json.dumps(self.receipt), encoding="utf-8")
            for sha in (SOURCE, "b" * 40):
                with patch.object(release, "gh", side_effect=[json.dumps(self.run), ""]) as client, \
                        patch.object(release, "view", return_value=self.draft), \
                        patch.object(subprocess, "check_output", return_value=sha.encode()), \
                        patch.object(subprocess, "run"):
                    if sha == SOURCE:
                        release.restore(TAG, Path(tmp))
                        self.assertEqual(client.call_args.args[0:5], ("run", "download", "42", "--name", "reviewed-1"))
                        self.assertIn("release_id=7", (Path(tmp) / "out").read_text(encoding="utf-8").splitlines())
                    else:
                        with self.assertRaises(ValueError):
                            release.restore(TAG, Path(tmp))

    def test_gitee_links_and_unmerged_changes(self):
        body = gitee.release_body(self.entry)
        self.assertIn(self.entry["localized_notes"]["zh-CN"], body)
        for item in self.entry["assets"]:
            self.assertIn(item["browser_download_url"], body)
            self.assertIn(item["digest"], body)
        with patch.object(gitee, "git", side_effect=["base", "README.md\nsrc/changed.cs", "candidate", "src/changed.cs"]), self.assertRaises(ValueError):
            gitee.mirror_commit("main", "mirror")
        with patch.dict(os.environ, GITEE_TOKEN=""), patch.object(gitee, "git") as git, self.assertRaises(ValueError):
            gitee.sync(TAG)
        git.assert_not_called()

    def test_gitee_replayed_commits_require_matching_contents(self):
        with patch.object(gitee, "git", side_effect=[
                "base", "main.cpp", "new\nolder", "main.cpp", "", "en", "en", "zh", "", "",
                "tree", "old-tree", "merged"]) as client, patch.dict(os.environ, RUNNER_TEMP="temp"):
            self.assertEqual(gitee.mirror_commit("main", "mirror"), "merged")
            self.assertIn("commit-tree", client.call_args.args)

    def test_gitee_sync_and_retry_verify_remote_state(self):
        public = dict(self.entry, name="Mirract " + TAG)
        expected = dict(tag_name=TAG, name=public["name"], target_commitish=SOURCE,
                        prerelease=True, body=gitee.release_body(self.entry))
        for existing, method in ((None, "POST"), (dict(expected, id=77, prerelease=False), "PATCH")):
            with chdir(ROOT), patch.dict(os.environ, GITEE_TOKEN="fixture"), patch("builtins.print"), \
                    patch.object(gitee, "mirror_commit", return_value="target"), \
                    patch.object(gitee, "git", side_effect=[
                        "main", SOURCE, "", "", "mirror", "object ref", "object", "",
                        "object ref", "object", "target ref"]), \
                    patch.object(gitee, "request", side_effect=[public, existing, {}, expected]) as api:
                gitee.sync(TAG)
                self.assertEqual(api.call_args_list[2].args[1], method)
                self.assertEqual(api.call_args_list[2].args[2]["prerelease"], "true")

    def test_conflicting_gitee_release_stops_before_push(self):
        with chdir(ROOT), patch.dict(os.environ, GITEE_TOKEN="fixture"), \
                patch.object(gitee, "mirror_commit", return_value="target"), \
                patch.object(gitee, "git", side_effect=["main", SOURCE, "", "", "mirror", ""]) as git, \
                patch.object(gitee, "request", side_effect=[self.entry, dict(target_commitish="other")]) as api:
            with self.assertRaisesRegex(ValueError, "targets another source"):
                gitee.sync(TAG)
            self.assertFalse(any(call.args[0] == "push" for call in git.call_args_list))
            self.assertTrue(all(len(call.args) == 1 for call in api.call_args_list))

    def test_mirror_retry_rejects_moved_tag_or_replaced_release(self):
        pinned = dict(self.entry, source_sha=SOURCE, github_release_id=7)
        for sha, release_id in (("b" * 40, 7), (SOURCE, 8)):
            with patch.dict(os.environ, GITEE_TOKEN="fixture"), \
                    patch.object(Path, "read_bytes", return_value=json.dumps([pinned]).encode()), \
                    patch.object(gitee, "git", side_effect=["main", sha, ""]) as git, \
                    patch.object(gitee, "request", return_value=dict(self.entry, id=release_id)):
                with self.assertRaisesRegex(ValueError, "disagree"):
                    gitee.sync(TAG)
                self.assertEqual(git.call_count, 3)


if __name__ == "__main__":
    unittest.main()
