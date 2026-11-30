# Titan — Windows 10+ Port Architecture (v1.0)

Titan is the Windows 10/11 companion of the LoLTube Android app: same brain, same
buffer-engine doctrine, desktop-native body. This doc is the map of the port —
what moved where, what was kept EXACTLY, and how the build ships.

Repo layout: `titan/` (Windows app) · `app/` (Android app, untouched) ·
`.github/workflows/build-windows.yml` (CI) · rolling release `titan-latest`.

## Stack (why this one)

| Concern | Choice | Reason |
|---|---|---|
| UI framework | **WPF, .NET 8 LTS** (`net8.0-windows`) | most CI-reliable headless build of all candidates; strongest custom-theming control for the near-black blue/violet design; WPF compile-on-Linux (`EnableWindowsTargeting`) enabled for local verification |
| Embedded site players | **WebView2** (1.0.4370.26) | Chromium — same engine family as Android WebView, so the site hook JS ports byte-for-byte; Evergreen runtime is preinstalled on Win10/11 |
| Video renderer | **mpv.exe spawned with `--wid` HWND reparenting + named-pipe JSON IPC** | process isolation (an mpv crash never kills the app), best HLS/4K/HW decode, libass-grade subtitle/AV sync; no P/Invoke ABI risk |
| Buffer engine | **local HTTP proxy (127.0.0.1) = exact architecture port of the Android engine** | the only approach that reproduces SimpleCache LRU + read-ahead + manifest-cap rewrite + per-site headers verbatim, and it works with ANY player |
| Distribution | self-contained multi-file publish, no single-file bundle, no trimming, no packers | fewest Defender heuristics for a fresh binary; works without any .NET install on the user machine |

## The architecture (one screen)

```
MainWindow ─ Navigation ─ HomeView / DetailsView / PlayerView / SettingsView / LogsView
                                     │ play click
                                     ▼
Titan.Player.PlayerController ───────────────────────────────────────────┐
  routing (series: Vidfast→Mapple, Vidcore last)                         │
  failedProviders memory, host-exclusion, quality hunt (mapple 4K probe) │
        │ resolve                                                        │
        ▼                                                                │
Titan.Providers.StreamResolver ─ WebViewHarvester (WebView2, offscreen)  │
  embed templates · HOOK_JS (verbatim Android hook + WebView2 shim)     │
  wyzie listing interception (listing ONLY — v0.10 lesson)               │
  mapple 13-source probe (piggybacks page session tokens, PoW solver)    │
        │ HarvestResult                                                  │
        ▼                                                                │
Titan.Providers.StreamVerifier (Range-GET 8192, magic classification,   │
  rank master>mpd>m3u8>mp4, newest-first)                                │
        │ ResolvedStream                                                 │
        ▼                                                                │
Titan.Player.StreamProxy (the buffer engine, loopback HTTP server)  ←────┘
  MapUrl(remote, headers) → http://127.0.0.1:{port}/s/{token}
        │ local URL                                                      │
        ▼                                                                │
Titan.Player.MpvHost (mpv.exe --wid=videoPanel, \\.\pipe\titanmpv-{guid})│
  time-pos observation → PlayerController → SubtitleOverlay (100 ms tick)│
```

## Buffer engine — the EXACT port (do not regress)

The Android engine constants were ported verbatim into `StreamProxy.cs`
(the contract §5 table; source: PlaybackCache.kt / PlayerEngine.kt):

| Android piece | Titan piece | Value (identical) |
|---|---|---|
| SimpleCache LRU disk cache | `media_cache` LRU + `index.json` | budget = clamp(35% free disk, 250–800 MB), fallback 400 MB |
| LoadControl RAM window | proxy RAM window + mpv `--cache-secs/--demuxer-max-bytes` | DEEP 45–120 s / SMOOTH 30–90 / BALANCED 20–60 / LOW 10–30 (play/rebuf/back 5/12/30 …) |
| single adaptive loader | single read-ahead worker per stream | **NO parallel prefetch** (the v0.8 lesson, kept) |
| ManifestCapInterceptor | master-playlist variant filter at the proxy | MAX = top-only lock (the 4K lock) · CAP_1080/720 drop-above-cap (never all) · AUTO pass-through; all URIs rewritten through the proxy |
| MappleStreamInterceptor | client-stream JSON `{url,headers}` follow | same redirect semantics |
| SafeDataSource retries | retry-once-fresh-connection → 502 | recovery ladder lives in PlayerController |
| OkHttp playback client | `Net.PlaybackClient` | 12 s connect / 90 s read / call ∞, 16 conns × 5-min pool, UA Chrome/131, per-provider Referer/Origin |
| warm-start ABR | BandwidthMeasured → S.LastBandwidthBps (≤1×/15 s) | lastBps>200 k → ×0.8 initial estimate |
| watchdogs/recovery | PlayerController | 25 s locked / 12 s first-ready / 20 s initial → 12 → 15 → switch; idle-wedge 10 s ×2; 4 rebuffers/min → session 1080; autoReconnects <3/5 min; 20 s clean resets; seek 15 s |

## Subtitles — same 3-layer fresh-token doctrine

1. **site-synced body** (captured by the fetch-sniffer in the hook, coupled with the
   playing stream → sync forced 0) — parsed immediately.
2. **listing + immediate download** (site's own comparator: UTF-8 first, non-HI
   first, pref-lang then English — `WyzieApi.PickSiteTrack`) while the token is
   seconds old; dead tracks fall through (3 candidates).
3. **fresh-listing fallback** (re-fetch `/wyzie?id=…` right then, 9 s budget) —
   token URLs rotate server-side; a token captured during harvest can be dead at
   attach time. Failures log the HTTP status.

ASS/SRT/VTT all parse (ASS: `[Script Info]` + `Dialogue:`, centisecond ts).
Rendering: WPF `SubtitleOverlay` driven by mpv `time-pos` (100 ms), binary-search
active cue, per-provider persisted sync (±60 s), size/color/bg from settings.

## mapple's 13 sources — direct control

Same probe as v0.12 Android, ported inside the HOOK_JS run inside the offscreen
WebView2: piggyback the page's own session tokens (`/api/ui/session` →
`/api/media-session` [+ PoW via `/pow-worker.js`] → `/api/encrypt` per source →
`stream_url` → master RESOLUTION scan), 4K-flagged order first
(s25, mapple, s2, s28, s19, s16, s10, then s27, s4, s12, s6, s7, s8),
concurrency 3, offline = −1. The resolver natively verifies the best source's
manifest 4K-first and plays the winner. Series quality hunt: if the ladder tops
below 2000 px and the provider isn't mapple, one dedicated mapple resolve —
switch if strictly better.

## WebView2 bridge

Android `addJavascriptInterface("__loltube")` → WebView2
`window.chrome.webview.postMessage` shim prepended to the VERBATIM hook
(`HookJs.cs`, extracted programmatically from `WebViewHarvester.kt`, so the JS
is byte-identical). Bridge surface: `onCandidate`, `onState`, `onSiteSubtitle`,
`onSiteSubListing`, `onMappleSource`, `onMappleProbeDone`. The wyzie LISTING
interception (listing only, token files pass through untouched) is implemented
with `WebResourceRequested` — the exact v0.10 Android fix.

## Build & ship (CI)

`.github/workflows/build-windows.yml` (windows-latest):
1. `dotnet publish` self-contained win-x64, multi-file, ReadyToRun, `DebugType=none`.
2. Bundles the **official unmodified** mpv player build (pinned zhongfly/mpv-winbuild
   release → `out/mpv/`).
3. **Code-signs Titan.exe/Titan.dll** with the self-signed cert from repo secrets
   (`TITAN_CODESIGN_PFX_B64` + password, SHA256 + RFC3161 timestamp) — third-party
   binaries are never re-signed.
4. `Titan-win-x64.zip` → artifact + rolling `titan-latest` release (Android's
   `latest` APK release stays untouched). Versioned `titan-v*` tags make
   permanent releases.

AV posture (research-backed): multi-file (no single-file bundle — the classic
Wacatac.B!ml bait), no packing/trimming/obfuscation, loopback-only proxy, all
state under `%LOCALAPPDATA%\Titan`, consistent version info + asInvoker
manifest, self-signed + timestamped, official third-party DLLs unmodified,
per-release Defender false-positive submission + README guidance.

## Requirements

- Windows 10 1903+ or 11, x64. No .NET install needed (self-contained).
- WebView2 Evergreen runtime — preinstalled on Win11 and on current Win10
  (the app would guide through the bootstrapper if ever missing).

## Keyboard / mouse map (no D-pad on desktop)

Space play/pause · ←/→ seek 15 s · ↑/↓ volume · F or double-click fullscreen ·
Esc back/hide-controls · Enter shows controls · wheel volume · drag scrub ·
double-click zones: left third −10 s, right third +10 s, middle fullscreen.
