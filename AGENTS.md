# Working repository

- Use `C:/Users/Ray/Documents/iphoneMirror` on local branch `main` for ongoing work.
- Keep recent fixes and features integrated here. Before starting, inspect `git status` and recent commits, and fetch `origin` and the configured Gitee remote when network access is available. Preserve pending changes when synchronizing.
- Do not create another branch or linked worktree unless the user explicitly requests one. If reviewing work elsewhere, integrate the approved changes and fixes into this `main` before delivering a build.
- Build deliveries from this integrated working tree. Use `outputs/iPhoneMirror-main` as the current delivery directory and do not overwrite a running program; stop or update it only with appropriate task authorization.
- Keep settings in the three existing categories: application, projection, and reverse control. Display each setting group directly; do not add collapsible groups or hide settings behind merged groups.
- Every new or changed setting must respect **Hide interface descriptions** (隐藏界面描述文字) without a separate reminder. Use the shared `SettingsDescription` style for inline help, scope notes and capability explanations in both the main and standalone settings windows. For custom layouts use `{DynamicResource InterfaceDescriptionsVisibility}`. Put spacing on the description so hiding it leaves no gap. Name explanatory resources and bindings with a `Description`, `Help`, `Hint` or `Scope` suffix.
- Keep labels, controls, explicit help dialogs, active connection status, required actions, warnings and errors accessible with descriptions hidden. Separate mixed copy into a description and a concise status or warning. Verify live toggling in both settings windows with `--interface-descriptions`, run `tests/settings_descriptions_test.py` and cover conditional text in its feature test.
- Recovery archives in `work/main-consolidation` are historical backups, not active working copies. Do not resume development there.

# GitHub and Gitee synchronization

- Use local `main` as the shared source. When publishing repository updates, synchronize its code and documentation changes to both GitHub (`origin`) and Gitee, and verify both default branches include the updates. Report any synchronization that remains pending.
- The root `README.md` shown on GitHub must default to English. The root `README.md` shown on Gitee must default to Simplified Chinese and use `README.zh-CN.md` as its source. Keep the Chinese root README change on the Gitee side when integrating shared commits, and keep the language switch links working on both platforms.

# Release documentation

- Update documentation before tagging every release, including prereleases. Update the English and Simplified Chinese READMEs, `CHANGELOG.md`, the versioned release notes and index under `docs/releases/`, the current release notes under `docs/en/` and `docs/zh-CN/`, and any user, build, or configuration guides affected by the release. Keep other maintained translations current where affected.
- Publish the same version and source tag on GitHub and Gitee. Verify each release page has the matching release notes and download links, and each repository homepage shows its default README language.

# iUsbBridge synchronization

- Whenever iUsbBridge is modified while working in iPhoneMirror, synchronize the relevant changes back to `C:/Users/Ray/Documents/iUsbBridge` on branch `main` and commit them there as part of the same task. Do not leave bridge changes only in iPhoneMirror.
- Include affected bridge source and helper modules, protocol/contracts, packaging, tests, and documentation. Map iPhoneMirror's `tools/` sources to iUsbBridge's `src/` and keep the standalone project usable.
- Inspect the iUsbBridge repository status and recent commits, fetch `origin` when available, and preserve unrelated pending changes before synchronizing. Run validation appropriate to the changes before committing, and report the resulting commit.
- Keep iUsbBridge `main` on the maintained Python implementation. The Rust implementation belongs on `codex/rust-backend`; do not replace Python `main` with it.
