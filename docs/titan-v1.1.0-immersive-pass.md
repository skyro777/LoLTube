# Titan v1.1.0 — Immersive pass + playback hardening

> Follow-up to v0.7.0/v1.0.x. Triggered by the mpv `vulkan-1.dll` black-screen
> report (log.txt 23:12:27–23:12:32) and the "not detailed / no immersive
> animations" feedback. This pass: three parallel audit agents (UI, player,
> Android-vs-Titan parity), a web-research wave (WPF micro-interaction
> patterns from MS Learn + OSS sources), then the fixes below.

## 1. The black-screen root cause & fix (P0)

**Log evidence**: mpv spawned (pid 8380) → "IPC pipe connect failed within
5 s" → "mpv init failed". mpv.exe links `vulkan-1.dll`; machines whose GPU
driver doesn't ship the Vulkan runtime kill the process at load (the
"vulkan-1.dll was not found" system dialog) — the IPC pipe never exists, so
the recovery ladder can never succeed.

**Fix (belt + suspenders)**:
- `build-windows.yml` now bundles the official Vulkan Runtime loader
  (`vulkan-1.dll`, LunarG 1.3.296.0 x64, Apache-2.0 + license file) into the
  `mpv\` folder of the package.
- `MpvHost` forces `--gpu-api=d3d11` — rendering never requires Vulkan ICDs
  (D3D11 is universally present on Win10/11).
- `MpvHost` logs pinpoint diagnostics when the pipe never appears (process
  exited = missing DLL / hung = system dialog), for future triage.

## 2. Playback hardening (from the player audit)

| Fix | Where |
|---|---|
| mpv death mid-playback is now recoverable — `MpvHost.Respawn()` + fresh `Attach` on full rebuilds (a dead `_proc` used to make Attach a no-op forever) | MpvHost / PlayerController.FullRebuildAsync |
| Recovery-ladder terminal now sets `Phase=Failed` — the Failed screen with retry buttons actually appears instead of a silent black video | PlayerController.HandlePlaybackError |
| mpv.exe orphan protection: Win32 Job Object with `KILL_ON_JOB_CLOSE` — mpv dies with Titan, even on a crash | MpvHost.AssignToKillOnExitJob |
| "Open in WebView" no longer double-plays audio — native playback is stopped before the fallback phase switch | PlayerController.OpenInWebView |
| Keep-alive proxy connections use a fresh linked CTS per request — the reused timer could cancel mid-body writes on actively-serving connections (spurious rebuffers) | StreamProxy.HandleClientAsync |
| `MpvHost.Duration` event wired (the 2-shot poll was the only path; duration 0 killed seek bar, resume and auto-next) | PlayerController.OnMpvDuration |
| `EnsureAttachedAsync` is bounded (15 s → Failed screen) and the TCS is completed/cancelled on Shutdown | PlayerController |
| WebView fallback: ONE WebViewPlayerView for the view's lifetime, properly `Close()`d on teardown (each entry used to leak a browser process); WebView2 `ProcessFailed` is now logged | PlayerView / WebViewPlayerView |
| Sync teardown on App.Exit (`PlayerView.TeardownNow()`) — the async path can lose the race with dispatcher shutdown | App.xaml.cs / PlayerView |

## 3. Immersive micro-interactions (the "detail" pass)

One consistent tactile language, applied app-wide (`UI/Fx.cs` + template
upgrades in Theme.xaml):

- **Every button presses**: gradient / ghost / icon / tab / option-row
  buttons now squash to ~0.96 in ~70 ms and SPRING back with `BackEase`
  overshoot — the click is FELT, not just seen.
- **PosterCard & episode rows**: press squash + hover lift/glow/accent
  border (episode rows previously had zero hover feedback; now: tint fade,
  thumb scale 1.04, accent bar).
- **Continue-watching cards**: full poster-card parity (lift + accent +
  glow + press) — previously dead static tiles.
- **Genre/season chips**: hover grow + press squash + animated selection
  color crossfade (was an instant brush swap).
- **Sliding tab indicator**: the Home/Movies/Series selection pill now
  slides between tabs (TranslateTransform + TranslatePoint, snap on first
  layout) instead of repainting backgrounds.
- **Directional navigation transitions**: the outgoing view fades/slides
  out the opposite direction while the incoming view enters (both hosted in
  a Grid during the crossfade) — forward vs back read differently.
- **Flyout menus float in**: fade + 10 px rise + 0.98→1 scale on open.
- **Seek thumb**: fades and grows 1.25× on hover/scrub (was an opacity snap);
  failed screen and up-next cards rise+fade in.
- **Hero carousel**: title/meta crossfade+slide on each advance; dots grow
  on hover.
- **Toggle switches**: track crossfades in sync with the thumb; whole
  control squashes on press.
- **Grid/search entrances**: cards cascade in (25 ms stagger, fade+rise).
- **Description "more"**: animated height reveal (was an instant snap).
- **Settings rebuild** keeps scroll position; "Clear caches" now confirms
  "Freed X MB".

## 4. Android-parity features added

- **In-player status toast** (3.5 s, top-center): mid-playback messages
  ("capped to 1080p for this session", "link expired — reconnecting",
  "switching to X…") were invisible before.
- **Audio track menu** — multi-language streams via mpv `track-list`/`aid`
  (new Audio button in the control bar).
- **"From this stream" subtitles** — embedded manifest text tracks, mpv-side
  rendering via `sid` (the sidecar overlay steps aside and returns).
- **Stats panel**: + video size, + video bitrate, + dropped frames (VO +
  decoder), + stream kind.
- **Sub-sync fine steps**: ±5 / ±2 / ±1 / ±0.5 / ±0.25 / ±0.1 s (was ±1/±0.1).
- **Subs/Sync/Audio buttons show live state** ("English", "Sync +0.5s", …).
- **Episode rows**: air date + 2-line overview (fields existed, never bound).
- **Flyout-safe auto-hide**: controls stay up while a menu is open.

## 5. UI scale

1080p-class auto tier raised 1.15 → **1.25** (1440p/4K class → 1.30) per the
"text too small at 1080p" report; manual override unchanged (90–160%).

## 6. Internal

- Version → 1.1.0; LogsView now uses the layered window background
  (gradient + tint) like every other view; WebView fallback loader follows
  the interface zoom.
- Buffer engine (`StreamProxy` read-ahead/LRU/window policies) untouched
  except the keep-alive CTS lifetime bug — the Android contract stays intact.
