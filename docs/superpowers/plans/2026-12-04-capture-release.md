# WKI Clipper 0.21.0 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox syntax for tracking.

**Goal:** Deliver a local 0.21.0 release with reliable bounded capture, an integrated media library and clear playback/recording audio controls.

**Architecture:** Extend existing WPF services and UI. Separate media loading/cache, disk policies, PCM downmix and Windows audio-session access into testable units. Root integrates shared settings/startup/hotkeys; independent workers own nonoverlapping capture, gallery and mixer files.

**Tech Stack:** .NET 8 WPF, xUnit, NAudio, Windows Core Audio/WGC, bundled FFmpeg, Inno Setup.

**Spec:** `docs/superpowers/specs/2026-12-04-capture-release-design.md`

## Global Constraints

- No accounts, telemetry, mandatory networking, drivers or game injection.
- Preserve existing clips/settings/metadata; no running installed app manipulation.
- New UI uses existing theme and German/English L.T strings.
- Extra replay actions never enlarge configured capacity.
- Delete only recognized temporary files inside the resolved owned cache; no broad recursive cleanup.
- Tests use disposable/fake sources, no desktop/audio capture, OBS control or input injection.
- Prepare local 0.21.0 installer; publication is separate.

## Review Focus

- Pause/shutdown while codec probing or recovery is pending must prevent an unwanted capture start.
- Disk reserve/budget pressure during an active save must not delete pinned segments or completed media.
- Search/filter changes and closing gallery during thumbnail/probe work must not apply stale UI updates.
- Existing intentional online integrations/profile/hotkey settings survive migration, while fresh defaults stay offline.
- Mixer device/session churn and closing a widget release COM objects without changing recording routing.

## Task 1: Setup, settings, offline defaults and startup

Owner: root. Files: AppSettings.cs, SettingsService.cs, AppHost.cs, App.xaml.cs, ChatView.*, CaptureView.xaml.cs, tests.

- [ ] Add failing tests for explicit-null schema sections, invalid settings ranges, neutral fresh defaults and migration preserving custom Twitch channels.
- [ ] Normalize loaded settings; expose chat disconnect/autoconnect and remove personal defaults.
- [ ] Coordinate codec probing with buffer autostart and add first-run capture-focused UI/readiness/current binding labels.
- [ ] Run targeted Settings/Chat/Startup tests, then commit scoped files.

## Task 2: Capture reliability and bounded replay disk cache

Owner: capture worker. Files: AudioPipeService.cs, ProcessLoopbackCapture.cs, WgcWindowCapture.cs, ReplayBufferService.cs, ManualRecordingService.cs, DiskPlan.cs, dedicated new policy/helpers/tests. Do not edit shared AppSettings/AppHost/App.xaml.

Interfaces: root adds ReplayBufferSettings.MaxDiskMB=8192 and MinimumFreeDiskMB=5120; worker consumes them. Root handles startup codec await. Use existing BufferError/BufferInfo and recording error events for visible status.

- [ ] Reproduce center-only multichannel loss in synthetic PCM, then implement normalized stereo downmix; cover 1/2/6/8 channels.
- [ ] Test and implement audio/WGC source failure forwarding and bounded serialized recovery without content-based false alarms.
- [ ] Test budget/reserve calculations, unknown space, old generations and pinned-save pressure before integrating disk guard and safe owned-temp cleanup.
- [ ] Verify capture/PCM/disk/replay tests without live capture; report tests and scoped diff.

## Task 3: Integrated media library

Owner: gallery worker. Files: ClipsView.xaml/cs and new MediaLibrary/MediaPreview/cache/services/tests. Do not edit AppHost/AppSettings or existing editor/cut/metadata APIs unnecessarily.

Interfaces: receive settings/output paths/FFmpeg via existing App.Host at view composition; services are constructor-injected/testable. Preserve GalleryMeta, GalleryDelete, ClipCut and Discord services.

- [ ] Add failing tests for >200 files, search/paging, size ordering, cache identity/bounds and stale request cancellation.
- [ ] Implement background enumeration, debounced search, visible paging/counts and library storage info/size ordering.
- [ ] Add bounded thumbnail/probe service displaying duration/resolution/size.
- [ ] Add internal image/video preview with seek/playback controls and clear unsupported-codec behavior; preserve explicit external-open, trim/export and recycle actions.
- [ ] Run gallery/media/cache tests plus synthetic FFmpeg cases; report scoped diff.

## Task 4: Windows playback application mixer

Owner: mixer worker. Files: new Services/SystemAudioMixer*.cs, Views/SystemAudioMixerView.cs, AudioSettingsView.xaml/cs, tests; use NAudio CoreAudioApi where available. Do not edit AppHost/AppSettings.

- [ ] Add fake-session tests for grouping, volume bounds, mute, refresh/device churn and disposal.
- [ ] Implement Windows playback session discovery/control without extra driver or global background polling.
- [ ] Integrate a clearly labelled Playback apps tab with existing Recording controls; explain playback versus capture mixing, game-only audio and separate microphone track.
- [ ] Run targeted tests/build; report any hardware-only checks left.

## Task 5: Additional replay actions

Owner: root. Files: dedicated ClipActions.cs/model if helpful, AppHost.cs routing, HotkeysView.xaml.cs, SettingsService.cs defaults and tests.

- [ ] Add tests proving requested duration is clamped to existing capacity and actions do not alter storage planning/profile maximums.
- [ ] Add configurable initially unbound 30/60/300-second action hotkeys using existing collision registration.
- [ ] Route to existing press-time save path, show a truthful shorter-duration notice and refresh dynamic hints.
- [ ] Run targeted hotkey/profile/save tests.

## Task 6: Integration, review and release

Owner: root; fresh independent reviewer.

- [ ] Integrate workers; run selected non-live full suite and address regressions by root cause.
- [ ] Fresh review of full diff with design/plan, focused on Review Focus conditions; fix important findings and verify.
- [ ] Update README, release notes, version and safe packaging; preserve old outputs and pin actual bundled FFmpeg hash/version in manifest.
- [ ] Build Release and local installer; calculate SHA256 and record verification/limitations.
- [ ] Commit complete release branch, leave publication for a concrete reviewable approval step.
