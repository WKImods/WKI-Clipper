# WKI Clipper 0.21.0 — Recording, library and audio

## Intent and authorization

Phillip authorized development of a release implementing the reviewed problems 1–6, a capture-focused start, thumbnails/internal playback/media details, multiple replay actions bounded by the configured buffer, library storage information, and a Windows application mixer. Preserve the existing WPF application and its optional gaming/streaming functions. Local release development and installer preparation are authorized; publication is a separate action.

## Approach

Incrementally strengthen the existing services rather than replace the recording backend. Keep RAM buffering and add independent, enforced bounds for the optional disk ring. Reuse the existing FFmpeg probing/editor infrastructure for local media browsing. Add Windows playback-session controls alongside clearly labelled recording controls.

Alternatives considered: RAM-only would remove long AV1 replays and constrain low-memory machines; an unbounded disk fallback does not satisfy the user's disk-safety requirement. A bounded RAM/disk choice preserves both use cases. A full UI/backend rewrite would disrupt established workflows and is outside this release.

## Binding constraints

- No WKI account, telemetry, mandatory network dependency, added cloud service, game injection, or kernel driver.
- Preserve existing settings, clips, notes, favorites, shortcuts, profiles and installed application. Do not stop or replace a running installation during development.
- New-install Twitch channel is empty and AutoConnect is false. Expose Connect/Disconnect and autoconnect controls. Preserve intentionally configured existing channels; migrate the shipped legacy channel's automatic connection to explicit opt-in.
- All user-facing additions have German and English text through the established L.T pattern and existing theme resources.
- The configured replay capacity is authoritative. Extra clip actions never enlarge it; actual saved duration is bounded by the footage available. Existing F9/profile behavior remains.
- Cache cleanup deletes only recognized temporary files inside the resolved owned cache folder, never completed clips or arbitrary files. No directory-wide recursive deletion in production cleanup.
- Development tests use disposable data and fake input/audio sessions. Do not capture the user's desktop/microphone, start/stop OBS, inject keys, or manipulate native UI without separate authorization.
- Version 0.21.0. Build/test before packaging. Preserve prior installer artifacts.

## Recording reliability

Coordinate codec probing with automatic replay startup. Honor a pause/stop or shutdown while waiting. A failed unavailable codec must not leave the desired running buffer silently off. Prefer the detected compatible hardware encoder, keeping CPU fallback available.

Replace surround-channel selection with a real stereo downmix (front L/R retained, center/surround distributed at sensible normalized gains, clipping avoided). Test mono, stereo, center-only 5.1, surrounds and 7.1 using synthetic PCM.

Propagate audio RecordingStopped/errors to capture consumers; clear active flags, notify the user and recover through existing serialized lifecycle operations with bounded retries. A static picture or naturally silent audio is valid: detect actual source/processing errors rather than content inactivity. WGC processing/device errors must invalidate once instead of indefinitely encoding an old frame. Preserve safe shutdown and queued-save behavior.

## Disk-buffer safety

RAM stays available and bounded. Disk mode/automatic fallback adds a configurable hard cache budget (default 8192 MiB) and free-space reserve (default 5120 MiB), including old generations and working files. Reuse safe path resolution and owned-folder records. Reject or shorten a planned ring that cannot fit. Enforce budget/free-space checks during recording, prune expired unpinned owned segments, and stop the writer before sacrificing reserve when cleanup cannot recover enough space. Never remove pinned files under a running save. Check frequently enough to reserve in-flight write headroom, and report unknown/unavailable space instead of assuming unlimited disk. Clean recognized crash leftovers at the next safe startup. Show effective duration, actual storage and shortening/stop reasons in the existing capture UI.

These bounds limit WKI's contribution; no application can guarantee Windows has free space if another process consumes the volume concurrently.

## Settings and start experience

Normalize every top-level and relevant nested settings section after deserialization. Handle explicit nulls, invalid numeric values and new unbound action keys without resetting valid user preferences. Keep atomic save/backup behavior and make failed persistence visible. Remove personal music-folder defaults.

Open capture-focused controls on first run, with a concise explanation of source, recording audio and current replay status. Expose readiness/errors in the capture area; use current hotkey bindings in labels. Existing users keep their layouts and automatic startup preference.

## Gallery and library

Read directory metadata off the UI thread with cancellation/generation protection and debounced search. Replace the silent 200-result cap with visible paging/Load more and counts. Keep all existing note/favorite/filter/delete/cut/compress behaviors, including note-edit protection.

Generate bounded, cached thumbnails locally with the bundled FFmpeg (or image decoding for screenshots). Cache keys include file identity/length/mtime; use bounded concurrency, file/process timeouts and cache eviction. Show duration, resolution and size. Missing/broken/deleted files must not freeze the board. No per-keystroke FFmpeg process storm.

Open media inside WKI: image preview and video playback with seek/play/pause/volume, preserving easy access to trim and export. Use existing editor's frame-preview fallback or clear codec-unavailable feedback when Windows media playback is unavailable. External player becomes an explicit optional action.

Show library file count/total bytes and free space, plus useful size/age ordering so users can inspect and recycle media inside the tool. No automatic deletion of completed clips in this release.

## Replay actions

Add rebindable, initially unbound short/medium/long actions (30 s, 60 s, 300 s), configurable in the hotkey UI. Reuse existing registration/collision checks and save pipeline. A request exceeding the running buffer saves only available material and informs the user. Press-time snapshot and existing save-busy handling apply to every action.

## Windows application mixer

Add a local playback-app mixer in the Audio widget, clearly separate from recording-source selection and OBS mixer. Enumerate Core Audio sessions on the selected/default render endpoint, group/label sessions sensibly, and allow per-session volume/mute. Do not imply that changing playback volume excludes an app from recording: explain game-only versus all-system capture and separate microphone track. Refresh while visible, dispose COM/session resources when closed, tolerate device/session churn and unavailable process names. No virtual-driver installation or invented app-routing support.

## Verification and release

Use regression tests reproducing the reviewed faults and fake-based tests for paging/cache/mixer/lifecycle/quotas. Run the existing non-live suite and synthetic FFmpeg integration cases. Compile Release, package a local installer, write release notes and SHA256. Fresh review covers concurrency, cancellation/disposal, upgrade defaults, storage bounds and preserved gallery actions. Record hardware/live-test limitations explicitly.
