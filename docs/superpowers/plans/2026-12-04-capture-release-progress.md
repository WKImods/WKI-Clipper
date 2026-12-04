# Release ledger — plan: docs/superpowers/plans/2026-12-04-capture-release.md

- Base: 5ddc9cd368032b48d5cacc2bc649f33e6c03b17c, clean checkout.
- Branch: codex/0.21.0-capture-release. Reuse user's existing clean checkout; do not touch the unrelated historical Claude worktree.
- Authorization: user explicitly requested planning and implementation of a release; no repeated plan-approval interruption is needed. No publication authorization inferred.
- Execution: independent workers have disjoint ownership; root owns shared settings/startup/hotkey integration. Record interface decisions here.
- Baseline from preceding review: 4576 selected non-live tests passed on base.
- Task 1: implemented. Fresh settings are neutral, migration preserves custom channels, invalid settings and geometry are repaired. Capture startup and UI are integrated with cancellable encoder probes and current key bindings. Settings tests reproduced the original null/default failures. The review found and fixed Twitch activation on focus loss and startup paths bypassing the probe gate.
- Task 2: implemented. Synthetic surround tests reproduce the former lost center channel. Disk review tightened selection pins, old-folder accounting and write allowances for clip/GIF outputs and staging. Cache and output reserve are guardrails based on measured space and write headroom, so unrelated processes can still consume disk space.
- Task 3: implemented. Gallery report records synthetic media tests. Review fixed failed preview retry and preserved open note edits on page change.
- Task 4: implemented. Mixer report records fake backend tests and the read-only Windows endpoint/session probe.
- Task 5: implemented. Extra durations are capped to the running replay capacity and stay outside capacity/profile planning.
- Task 6: three scoped independent reviews completed. Final non-live suite passed 4,675 tests, including synthetic FFmpeg and the 300-second request against an active 30-second buffer. Inno Setup built 0.21.0. Installer version and SHA256, staged FFmpeg SHA256 and license files verified. Existing single-file publish warnings in the AutoClicker helper's developer launch fallback remain. No live game recording, mixer mutation, install/upgrade or publication was performed.
- Release package: `installer_output/WKI_Clipper_Setup_0.21.0.exe` (131,329,003 bytes), SHA256 `4E624D9E42E0FB739EDA00CEFB6EF2FAC414ADB29C2762C7E68B27A823E6CE88`.
