# Build, test, and package Mirract

[Documentation](README.md) · [简体中文开发指南](../DEVELOPMENT.md)

## Build environment

Use Windows 10 or 11 x64, Visual Studio Build Tools with MSVC, CMake and the Windows SDK, the .NET SDK specified in `global.json`, and Python 3.13 x64. A full build also uses MSYS2 UCRT64 for the optional UxPlay receiver. See the workflow for the exact package list. [Windows build workflow](../../.github/workflows/windows-build.yml)

Run commands from the repository root.

```powershell
./build.ps1 -Configuration Release
./build.ps1 -Configuration Debug -NoPublish
```

The Release build prepares the Python bridge, DDI and native components, then builds, tests and stages the self-contained app under `outputs/iPhoneMirror`. The installer payload is staged under `outputs/iPhoneMirror.Installer`. Use `-OutputRoot` to build into a fresh workspace subdirectory. `-NoPublish` still prepares native dependencies. `-SkipTests` skips the build script's test stage. Use `-OmitUxPlayRuntime` to build without the optional UxPlay receiver. The original AirPlay receiver ships with the main app.

The app builds the checked-in Python iUsbBridge source using the pinned recipe. When changing bridge code, keep the standalone Python iUsbBridge repository in sync. The EXE needs its runtime manifest and `_internal` directory beside it.

## Optional GPU interpolation package

The app and Setup embed only the descriptor in `config/frame-components.json`. Keep this file unchanged across app updates to reuse the verified cache. For a component update, follow these steps.

1. Run `./build.ps1 -PrepareFrameGeneration -NoPublish -SkipTests -OmitUxPlayRuntime` to prepare SDKs, models and providers.
2. Run `python tools/package_frame_generation.py --version 1.0.0 --release v1.8.6-pre2` with a new component version whenever the files change. This writes the ZIP to `outputs/iPhoneMirror-main/Components` and updates the descriptor.
3. Run `python tools/verify_frame_generation.py <ZIP>` to verify a local archive. After publication, omit the path to test public downloads and verify each file. Compatible builds can also install a matching ZIP next to the executable or in the sibling `Components` directory.
4. Stage the frame ZIP on the hosting GitHub release draft. The release workflow downloads and verifies the ZIP and includes it in the checksums. Every subsequent release includes the same ZIP alongside UxPlay. The client checks the verified cache first. For a new download it prefers the newest app release with the expected file name, size and SHA-256, and keeps the original source URL as a fallback.

## Validation

```powershell
python scripts/verify_docs.py
./scripts/verify_localization.ps1
./scripts/verify_localization_surfaces.ps1
ctest --test-dir build/native -C Release --output-on-failure
```

The full build runs native, Python, application-logic and driver tests. WPF runtime tests need an interactive desktop and are skipped on GitHub-hosted CI. Run interactive UI tests serially so they do not compete for focus. Record the device model, OS and connection type when reporting real-device results.

## Packaging

```powershell
./scripts/package_release.ps1 -GenerateSbom
```

The packaging script reads the app version and checks it against Driver Manager and the native core. For 1.8.6-pre4, the product version is `1.8.6-pre4` and the managed assembly and file version is `1.8.6.0`. Output includes Setup, the portable ZIP, the optional UxPlay component, SHA-256 hashes, and the SPDX SBOM. `-SkipBuild` requires a matching staged payload.

GitHub Releases builds the experimental CoreDevice decoder before packaging and uses `-RequireCoreDeviceDecoder` to verify that Setup and ZIP contain the same decoder and licenses. To prepare that payload locally, first run `./scripts/build_coredevice_decoder.ps1 -MsysRoot <MSYS2 directory>`.
When packaging an isolated local build, pass its `build.ps1 -OutputRoot` directory to `package_release.ps1 -BuildOutputRoot`.

Verify the final ZIP by extracting it to a separate folder and checking the files, versions, and startup. Verify the final Setup with installation, startup, upgrade, removal, and reinstall in an isolated test environment. Check USB, AirPlay, control and reconnection on suitable devices when those behaviors change. Report the scope of each result without treating a successful build as a device test.

Prepare five files in `docs/releases` for each new tag. Use `v<version>.md` for English and insert `.zh-CN`, `.zh-HK`, `.zh-TW`, or `.ja-JP` before `.md` for translations. GitHub Releases displays the English body and asset table with a link to the Simplified Chinese notes. The [updater](../../src/App/Updater/LocalizedReleaseNotes.cs) selects notes independently of the six UI languages. Spanish uses the English body by default. If Taiwan notes are missing, the updater checks the [embedded Taiwan changelog](../../CHANGELOG.zh-TW.md) before falling back to the available release text.

## GitHub Actions builds and releases

The required `build-test` check validates links for README and documentation-only changes. Changes to the packaged `docs/DRIVER_DEPENDENCIES.md` or an unavailable base commit trigger a full build. Manual runs can omit the installer. CI installers use fast compression and include the source and short commit ID in the filename. The embedded project version stays unchanged. Setup keeps the ETW runtime for Bluetooth audio and omits the unused PDB readers `amd64/msdia140.dll` and `Microsoft.DiaSymReader.Native.amd64.dll`. Release builds retain the original compression settings and log the installer size without imposing a size limit. Runtime, decoder and asset verification still apply.

1. Merge the version commit into `main` and finish the translated notes before pushing a version tag. The [draft build](../../.github/workflows/release.yml) runs on tag pushes and marks versions with suffixes as prereleases. Review the attachments and save the run ID from the summary.
2. Run [Publish reviewed Windows release](../../.github/workflows/publish.yml) on `main` with `tag` and `draft_run_id`. The build record lasts up to 90 days. Publication checks the source commit, draft identity, channel, notes and all six attachment digests. Changing the draft stops publication. Publishing through the web editor skips the manifest and mirror steps.
3. The generated validation branch may use `manifest_tag` only for a commit that changes the selected release entry in `updates/releases.json` alone. The app's parser checks the installer and portable digests and rejects versions ahead of the app. New entries record the source commit and GitHub release ID for Gitee retries. If main advances during validation, retry with the same draft run ID. Check the recovery result first if publication already started.
4. Configure the GitHub Actions secret `GITEE_TOKEN` with repository push and release write access on Gitee. After publication, the mirror job syncs main, the source tag, Chinese notes and GitHub download links. It uses `README.zh-CN.md` as the Gitee homepage. A missing secret, conflicting tag or unmerged Gitee changes fail the mirror job while preserving the GitHub release. Resolve the issue and rerun only [Gitee sync](../../.github/workflows/gitee-release.yml) for the public tag.

[Architecture](ARCHITECTURE.md) · [Contribution guide](../../CONTRIBUTING.md)
