# LoLTube — Project State (read this first in every new session)

One file, kept current, so any future prompt can pick up where we left off.
Repo: https://github.com/skyro777/LoLTube · builds ONLY via GitHub Actions (`.github/workflows/build.yml`, triggers on push to main; APKs land in the rolling `latest` release).

## Current version

- **v0.12.0 (versionCode 12)** — pushed last session ("subtitles that arrive + mapple direct control"). Watch release: `LoLTube-release.apk`.
- Stack: Kotlin 2.0 / Compose / Media3-ExoPlayer 1.4.1, minSdk 28 (Android 9), targetSdk 34.
- Sources: vidfast.vc, vidcore.io, mapple.fun. Catalog: Stremio Cinemeta (keyless).
- **Series routing order: Vidfast → Mapple → Vidcore** (vidcore demoted last for series; movies keep the saved providerOrder, default Vidcore-first).

## Titan — the Windows 10/11 port (THIS session — the Android app is done per user)

The user declared the Android app complete and asked for **"Titan"**, a Windows 10+ version (modern near-black blue/violet gradient UI, no TV remote, same buffer engine EXACTLY, better subtitles/source control if possible, built only via the repo workflow, AV must not block it). Delivered:

- **Stack**: C# .NET 8 WPF (`titan/src/Titan/`) + WebView2 1.0.4370.26 (Chromium — hook JS byte-identical) + **mpv.exe** spawned `--wid` HWND-reparented + JSON IPC over named pipe + **StreamProxy loopback HTTP buffer engine** (the exact port). Docs: `docs/titan-architecture.md`.
- **~11k lines** written via 5 parallel implementation subagents against a written contract (`/home/z/reports/titan-contract.md`); compiled CLEAN locally (Linux + `EnableWindowsTargeting`, .NET 8 SDK at `/home/z/.dotnet` — use this for compile checks without burning CI runs); the CI-publish command was also validated locally (150 MB self-contained multi-file).
- **Buffer engine ported verbatim** (`Player/StreamProxy.cs` + `PlayerController.cs`): profiles DEEP 45/120s…, disk LRU clamp(35% free, 250–800MB, fallback 400MB) at `%LOCALAPPDATA%/Titan/cache/media_cache`, single adaptive read-ahead worker (NO parallel prefetch), manifest cap rewriting (MAX=top-only lock=the 4K lock), mapple client-stream JSON follow, retry-once→502, warm-start ×0.8, watchdog ladder 25/12/20→12→15→switch, idle-wedge 10s×2, 4 rebuffers/min→session 1080, autoReconnects<3/5min.
- **Subtitles 3-layer fresh-token doctrine** ported (site-synced body / listing+immediate download / fresh-listing fallback), ASS/SRT/VTT parser, 100ms overlay from mpv time-pos, per-provider sync ±60s.
- **Mapple 13-source probe** ported inside HOOK_JS (4K-flagged first: s25,mapple,s2,s28,s19,s16,s10 then s27,s4,s12,s6,s7,s8; concurrency 3; offline=−1; native verify 4K-first; series quality hunt).
- **HookJs.cs extracted programmatically** from WebViewHarvester.kt (byte-identical JS + WebView2 postMessage shim for the 6 `__loltube` bridge methods); wyzie LISTING interception via WebResourceRequested (listing only — token files pass through).
- **Workflow** `.github/workflows/build-windows.yml`: setup-dotnet 8 → publish self-contained multi-file RTR → bundle pinned official mpv (zhongfly/mpv-winbuild 2026-11-29 `mpv-x86_64-*.7z` — official unmodified, NEVER re-signed) → **code-sign Titan.exe/Titan.dll** (self-signed cert PFX stored as repo secrets TITAN_CODESIGN_PFX_B64/TITAN_CODESIGN_PFX_PASSWORD — created via API this session; cert+password copies at `/home/z/titan-codesign.pfx` + `titan-codesign-pw.txt` in sandbox) → `Titan-win-x64.zip` → artifact + **rolling release `titan-latest`** (separate from Android's `latest` so both coexist) + `titan-v*` tags for versioned.
- **AV posture**: multi-file (no single-file bundle — classic Wacatac bait), no trim/pack/obfuscation, loopback-only proxy, LOCALAPPDATA-only writes, asInvoker manifest, RFC3161 timestamped signing, official third-party DLLs unmodified, README Defender guidance (Run anyway / Protection History allow / aka.ms/filesubmission).
- **Icon**: `titan/src/Titan/assets/titan.ico` generated from the repo's Neon Galaxy PNG (7 sizes 16–256).

**Build status: CI run SUCCEEDED (2026-11-30, run 46417110136) — `Titan-win-x64.zip` (119 MB) is LIVE on the rolling `titan-latest` release next to the Android `latest` APK.** Two CI iterations were needed: (1) YAML — a step `name:` containing an unquoted `": "` breaks workflow parsing (now quoted); (2) `signtool verify /pa` fails BY DESIGN for self-signed certs (untrusted root) — removed; the timestamped signature is what matters. Artifact verified by download+inspect: `Titan.exe` **Authenticode-signed** (cert table present, RFC3161 timestamped), `WebView2Loader.dll` + WPF assemblies present, `mpv/mpv.exe` is the **fully static** build (123.8 MB, zero DLLs needed — codecs linked in) + `fonts.conf`, 260 entries total.

**REAL-WINDOWS SMOKE TEST RESULT (user's 1920x1080 Windows 11 PC, v1.0.0, log uploaded as `log.txt`)**: the app runs, the **CINEMETA CATALOG WORKS** (log shows `[I/Home] catalog imdbRating.json → 49`, `genre=2026.json → 50`, `top.json → 50` + "refresh complete" — the .NET HttpClient port is fine on Windows), navigation/log view work. **Playback went black** — one root cause, one ONLY (395 identical pairs, the entire log): `MpvPanel.GetStockObject` was imported from **user32.dll but is a gdi32.dll export** → EntryPointNotFoundException in EnsureClass → zero child handle → WPF InvalidOperationException retry storm → black video region. Also reported: UI/text too small at 1080p/100%, and the log itself was too vast (3565 lines).

**v1.0.1 (this session) — all three field reports fixed** (deep-research wave of 3 subagents verified gdi32/WPF-scaling/log-storm findings; full engineering report in `docs/titan-architecture.md` § "v1.0.1 field-fix report"):

1. **MpvPanel**: gdi32.dll import · RegisterClassW tolerates 1410 · hInstance = GetModuleHandleW(null) · STATIC-class fallback child so a zero handle is NEVER returned (WPF throws + retries forever on zero handles) · total failure throws once explicitly. Backstop kept in `App.OnDispatcherUnhandledException` comment.
2. **Interface scale (`Util/UiScale.cs`)**: resolution/DPI-adaptive zoom — Auto tiers by the current monitor's work-area height in dips (Win32 MonitorFromWindow/GetMonitorInfoW/GetDpiForWindow — SystemParameters.WorkArea is broken under PMv2, dotnet/wpf#10459): `<850 → 100% · <1350 → 115% (the 1080p class) · ≥1350 → 125%`; manual 90–160% slider (Settings → Interface) + Ctrl+=/Ctrl+−/Ctrl+0; LayoutTransform on every view root + player chrome + flyout content, NEVER on the MpvPanel HwndHost (airspace); recompute on monitor move/DPI change; `AppSettings.UiScalePct` persisted (0 = auto).
3. **AppLog rebuild**: per-key repeat coalescer (NLog whenRepeated — the storm interleaves TWO different messages, so single-last-line tracking can never fire) with live `×N` ring counter + `[repeated ×N within 10 s]` closing summary into ring AND file, cap 500/run; file persistence `%LOCALAPPDATA%\Titan\logs\titan.log` (async bounded writer, 2 MB rotation keep 2, FlushNow on exit/fatal, 50-repeat heartbeat); OBS-style session header (version/OS/screens/RAM/UI scale); Logs screen + Settings → Diagnostics show the file path and Open-folder buttons. **Harness-verified with the exact v1.0.0 storm: 790-line storm → 2 ring lines (×395 counters), file 795 → 40 lines.**
4. MinWidth 1280→1024 (small panels fit), Version 1.0.0→1.0.1. Compile re-verified on Linux (`dotnet build -c Release` at `/home/z/.dotnet`, EnableWindowsTargeting) — clean, only pre-existing warnings.
5. **Review-wave pass (2nd subagent) fixed 3 more real issues before CI**: `CreateWindowEx` for the TitanMpvPanel class now passes the SAME hInstance as `RegisterClassW` (class lookup is keyed by (hInstance, name) — NULL silently fell to the STATIC fallback, 1407), `DefWindowProcW` (Unicode class), `UiScale.Changed` subscribed before the first `Recompute` (order-proof), log-rotation names at ms precision + banner reset on rotate.

**CI: run 46689432305 (commit cc8eecc = v1.0.1 + review pass) SUCCEEDED — the new 114 MB `Titan-win-x64.zip` is live on the rolling `titan-latest` release (updated 2026-12-01 16:19 UTC).**

**Next: user re-runs v1.0.1 from `titan-latest`** — expected: video plays (gdi32 fix), comfortable 115% zoom at 1080p, logs tiny + attachable file. If playback still fails, the NEW log (file or in-app) now carries the session header + coalesced storms — grab it from Settings → Diagnostics → Open logs folder. Runtime integration points still only testable on Windows: mpv pipe IPC, WebView2 offscreen harvest timing, PlayerView↔PlayerController reflection binding (property-name drift fails silently — grep PropString names first). PlayerView consumes PlayerController via reflection (PropCache/GetMethod). Titan's in-app Diagnostics log mirrors the Android TAGs (Harvest/Resolver/Verify/Subs/Mpv/Proxy).

## User-verified facts (do not regress)

1. **True 4K WORKS on all 3 sources for MOVIES** — root cause of old stalls was turbo prefetch; REMOVED in v0.8. Never re-add parallel prefetch workers.
2. **Playback engine (Deep 4K buffer profile + passive disk cache + 4K lock) is perfect — user said "don't change the buffer engine".** Keep untouched. v0.10–v0.12 fixes are AROUND the engine (watchdog/recovery/routing/subtitles/probing), not inside it.
3. **Site subtitles are perfectly timed at the sources**; v0.10 site-synced capture + site-algorithm pick fixed movies; v0.11 added ASS/SSA parsing; **v0.12 fixed the real series root cause — stale wyzie tokens** (see below).
4. Horizontal stretch previously showed video *behind* left/right black bars. FIXED in v0.9.
5. Deep 4K = more RAM, zero buffer: default + README recommends.
6. App cache was reaching 500+MB → v0.8 storage janitor wipes on app close (never during playback).
7. vidcore + vidfast share the `moon.goldenkite.top` backend for movies; **vidfast SERIES serve from `sun2.warmsquare.top`** (movies work there, series get born-dead 401 "expired" segment grants — the site's own player stalls too; app must rotate providers, not retry).
8. **vidcore has NO stream server-side for many series** (final stream POST 404s — verified live with playwright).
9. **Series subtitles on vidcore/vidfast**: `/wyzie?id={imdb}&season={s}&episode={e}` (live-verified; colon form is wrong). Listings contain DEAD tracks (404s) — fall through to the next track.
10. **Mapple ids are TMDB-only** (`/watch/tv/{tmdbId}-{s}-{e}`); vidfast/vidcore series accept BOTH imdb and tmdb ids in `/tv/{id}/{s}/{e}` — app uses TMDB for series when available.
11. **v0.12 LIVE-PROVEN (the series subtitle root cause):** wyzie token URLs (`{origin}/wyzie/{TOKEN}`) **rotate server-side** — the exact token URL from the user's failure log returned **404 on re-test**, while a FRESH listing's token for the SAME track returned **200** (valid ASS file, 43 KB). Tokens are deterministic within a listing (two listings seconds apart carry the SAME English token) and stay valid ≥ 4.5 min when fresh — but a token captured during harvest can be dead by attach time 75 s later. ALSO: the failing series' listing had **exactly ONE English track** (14 tracks total, all 200-OK when fresh) — the v0.11 "try 3 candidates" fallback had nothing to fall through to. **Fix = never use a stale token**: (1) harvest downloads the site's pick IMMEDIATELY when the listing lands (token seconds old); (2) the page itself fetches the track via evaluateJavascript (page origin/cookies/UA) — both for wyzie-proxy listings AND for sniffer-seen listings (mapple server action → in-page fetch of the English SRT); (3) preAttach re-fetches the listing fresh (new tokens) as the last fallback; download failures now log the HTTP status.
12. **Mapple internals (from the series SingleFile save + bundles)**: saved page was `mapple.fun/watch/tv/118924-1-1` (Marvel Studios Assembled S1E1) — playing source was **s27 (Hermes) — no capability flags, and the 4K button was absent** (no ≥1600p level): catalog 4K flags are HINTS, actual ladder is only knowable per-stream. Rotation = `readSourceOrder(mapple_source_orderv3)` round-robin skipping `window.__allFailedSources` + session fails; startup = hedged 2-source race, first online wins; `mapple_retry_count` ≥ 2 skips first source on load; per-media preferred source `mapple_preferred_sourcev2:{type}:{id}:{slug}` (24 h TTL). Per-source encrypt timeouts: mapple 8s / s10 12s / s2 22s / s28 25s / s25 24s / others 5s. Subtitles via server action `fetchSubtitlesAction({mediaId, mediaType:'tv', season:'1', episode:'1'})` → [{lang,label,url,isHearingImpaired}], auto-selects English by default (`autoSubtitles: true`), files are SRT fetched with plain cross-origin `fetch(url)` (upstream = cineby network, cue domains rewritten to mapple.rip). Session chain: `POST /api/ui/session` → requestToken (page seeds `window.__REQUEST_TOKEN_BOOTSTRAP__` = the session fetch promise, `window.__REQUEST_TOKEN__` after await); `POST /api/media-session {mediaId, mediaType, tv_slug, requestToken}` → streamToken (may require PoW; solver = `/pow-worker.js` worker, ~10s); `POST /api/encrypt {data:{...source}, endpoint:'stream-encrypted', requestToken}` → encrypted URL; `GET url&requestToken=&token=` (credentials include) → {success, data:{stream_url, format}}. `tv_slug` = "{season}-{episode}" as STRINGS. Player integrity checks: must not define `window.pt_raw_injected` / `flutter_inappwebview` (Android WebView is fine).

## v0.12.0 changes (this session — driven by subtitlenotloadlog.txt live experiments + the zip.zip series saves)

1. **Subtitle staleness fix (3 layers, `WebViewHarvester` + `Wyzie` + `PlayerViewModel`):** see fact 11. New: `Wyzie.siteOrdered/pickSiteTrack` (shared site-pick), `Wyzie.freshBestSub` (fresh listing + immediate download, returns (sub, body, mime)); harvester `onListingCaptured` launches the immediate download on IO; `fetchTrackInPage` makes the PAGE fetch the track (wyzie-proxy listings); the JS sniffer's listing branch now ALSO in-page-fetches the preferred track (mapple server-action listings → works before playback even starts); `preAttachSubtitle` ends with the fresh-listing fallback (9 s budget; call-site budgets 4→10 s). Failure logs now include the HTTP status.
2. **Mapple direct source control (the 13 sources, fast + best):** new injected JS probe — piggybacks the page's session tokens (fetch-wrapper capture of `/api/ui/session` + `/api/media-session` request body AND response; boot watcher awaits `__REQUEST_TOKEN_BOOTSTRAP__`; own media-session fallback after ~20 s with PoW via `/pow-worker.js` worker), then probes all 13 sources (4K-flagged first: s25, mapple, s2, s28, s19, s16, s10, then s27, s4, s12, s6, s7, s8) with concurrency 3: encrypt → encrypted URL → `stream_url` → master m3u8 → max RESOLUTION height → `__loltube.onMappleSource(source, height, url)` (offline → -1) + `onMappleProbeDone(count)`. Harvest early-exit adds `probe4k || probeDoneLive` for mapple (a verified-4K source or a complete live table resolves without waiting for play — typical 10–30 s instead of 60–150 s). **`StreamResolver`**: for mapple, probe sources are verified natively best-first (4K-first, then height desc) BEFORE the page-captured candidates; the winner carries `mappleSource`/`mappleSourceHeight` on `ResolvedStream`; log lines `[MappleProbe] probe table: …`, `DIRECT source control: s25 (2160p) verified — using it`. Page rotation captures stay the fallback (old behavior if the probe never fires).
3. **Poster speed:** `LoLTubeApp` implements Coil `ImageLoaderFactory` — `respectCacheHeaders(false)` (metahub ships no cache headers; the default Coil disk cache respected them and re-downloaded ~120 posters every cold start), `crossfade(140)`, memory cache 30%, tuned OkHttp (8s connect / 15s read).
4. **Cinemeta cancellation noise:** `runCatching().onFailure` rethrows `CancellationException` (cancelled searches were ERROR-logged while the user typed — the noise that buried real failures).
5. Buffer engine: untouched, as ordered.

## v0.11.0 changes (this session — driven by log.txt + subtitlenotloadlog.txt + live probing + zip.zip saved pages)

1. **Root cause of the vidcore↔vidfast infinite loop (log.txt, tt3952746 S3E11):**
   - Episode had saved progress > 5 min ⇒ every 401 hit the `autoReResolved` "link expired → reconnect" path → full re-resolve from the TOP of providerOrder (Vidcore first) → vidcore no-stream → vidfast "verifies" (master OK) but 401s at playback (born-dead segment grants on sun2.warmsquare.top) → each successful resolve reset the one-shot flag → infinite loop. Mapple never reached (vidfast always returned a stream to the resolver).
   - **Fixes in PlayerViewModel:** `routingOrder()` (series = saved order minus VIDCORE + VIDCORE last; movies = saved order); `readySinceLastResolve` window — playback errors before first READY count as provider rot in `playbackFailCounts` (2 ⇒ provider marked failed, autoSwitchProvider to next untried); `autoReconnects` capped at 3 (reset only on first READY / episode switch / Retry); `failedProviders` NO LONGER cleared on successful resolve (the loop's second hole) — now only "No video requests captured" hard-failures are added per resolve, cleared on retry()/switchEpisode.
2. **Mapple full-source-scan + control (WebViewHarvester):**
   - Mapple 13 sources from saved page: s25/mapple/s2/s28/s19/s16/s10 4K-capable first, then s27/s4/s12/s6/s7/s8; rotation engine: per-source timeouts (mapple 8s, s10 12s, s2 22s, s28 25s, s25 24s, others 5s), 2-source hedge race, worst-case ≈ 2 min.
   - `harvest()` gains `deadPageBreakMs`/`manifestGraceMs`/`requirePlaying`; resolver passes mapple profile: series 150 s / movies 75 s timeout, 60 s dead-page break, exit only when the page's video is PLAYING (or manifest+25 s quiet).
   - hook seeds `localStorage["mapple_source_orderv3"]` = 4K-first JSON array + removes `mapple_retry_count` (≥2 makes the page skip its first source). Nudges extended (90× for mapple).
   - StreamVerifier.pickBest now prefers the NEWEST capture within a rank (mapple rotation: last manifest = the working source; vidfast: freshest token).
3. **Series quality hunt (mapple probe):** after probeLadder, if series ladder top is 1..1999 (below 4K) and provider ≠ Mapple and not probed this episode → dedicated `resolver.resolve([MAPPLE])` with the long wait; if mapple's ladderTop is strictly higher, the stream (with its subs/siteSubs) REPLACES the current one before the player is built. Status shown in the loader. probeLadder now records `_ladderTop` (StateFlow) — UI reads it.
4. **Honest quality labels (PlayerScreen):** qualityShort shows "Max 720p" when the known ladder top < 2000; qualityMenuLabel annotates every entry with the real ceiling ("this source tops at 720p"). DetailsScreen auto-source label is type-aware ("Auto (Vidfast first)" for series).
5. **ASS/SSA subtitle support:** `Subtitles.parse` detects `[Script Info]`/`Dialogue:` and parses ASS events (H:MM:SS.cc centisecond timestamps, split(",", limit=10) — text field may contain commas, `\N`→newline, `{…}` stripped); `Wyzie.looksLikeSubtitle` + `looksLikeAss` accept ASS; mime `application/x-ssa` / `.ass` ext; harvester `onSiteSubtitle` + fetch-sniffer accept ASS bodies; full URLs in download-failure logs (the old `take(80)` looked like a "-e0" suffix); `preAttachSubtitle` tries up to 3 candidate tracks of the preferred language in order (dead-track fallback).
6. **Providers.embedUrl:** series use `req.tmdbId` when available for vidfast/vidcore (imdb fallback; movies unchanged).

## Known-open / next-prompt ideas

- **Watch the NEW v0.12 log lines when testing series**: `[MappleProbe] probe table: s25=2160p mapple=1080p …`, `DIRECT source control: s25 (2160p) verified — using it`, `source s27 offline/failed`, `[Subs] listing captured (…) — immediately downloading "English" (fresh token)`, `IMMEDIATE subtitle downloaded: …`, `FRESH-LISTING subtitle "English" armed: N cues`, `subtitle download failed (HTTP 404): …` (the status now tells us expired vs challenged vs rate-limited).
- **The mapple probe could be even faster**: currently concurrency 3, sequential encrypt per source. If mapple tolerates it, raising concurrency or racing pairs could cut a full 13-source sweep to <10 s. Only do this if 429s don't appear in the logs.
- The mapple probe could also drive `mapple_preferred_sourcev2:{type}:{id}:{slug}` (24 h TTL) seeding when the SAME episode is re-watched — cache the winner per episode app-side.
- Possible future: show the mapple per-source quality table in the loader status / Source menu UI.
- If vidfast series still 401s on a title where its site also stalls, that CDN genuinely has dead grants — the app rotates to Mapple (now fast) instead of looping; nothing more to fix app-side.
- The vidfast/vidcore pages' own subtitle auto-arm for series didn't fire in the user's log (no captured body) — with v0.12 the app no longer depends on it (3 app-side layers), but if we ever see the page's own download failing at the same instant, check whether the wyzie backend also rate-limits per-token.
- Token validity window: fresh tokens were proven valid ≥4.5 min; the user's stale one died within 75 s (probably an epoch boundary). If logs ever show `subtitle download failed (HTTP 404)` on an IMMEDIATE download, the window shrank — move the download even closer to the listing capture.

## v0.10.0 changes (previous session)

1. **First-open-after-reinstall "never loads" — full root-cause chain:**
   - Fresh install ⇒ DataStore empty ⇒ quality AUTO ⇒ ladder top (1504p @16.2 Mbps) on a cold line, no bandwidth estimate, empty cache ⇒ initial buffering > 20 s.
   - Watchdog stage 0 auto-capped CAP_1080 **and persisted it** (`setQuality` always wrote DataStore) ⇒ mid-prepare track re-selection (`setMaxVideoSize(1920,1088)` cancels in-flight first chunk, re-requests variant playlist on cold connection).
   - Stage 1 "reconnect" was a bare `prepare()` — a NO-OP on an already-preparing player (never cancels hung loader requests; OkHttp `callTimeout(0)`/90 s read ⇒ 60+ s of silence).
   - Stage 2 switched to Vidfast = same goldenkite backend ⇒ nothing changed; post-switch prepare went **fully event-silent** (no BUFFERING/error — watchdog never fired again; user closed the app).
   - Reopen "worked" only because the persisted CAP_1080 made session 2 start at 6.2 Mbps. Reinstall ⇒ AUTO again ⇒ deterministic reproduction.
   - **Fixes:** (a) `setQuality(mode, persist)` — watchdog/rebuffer auto-caps pass `persist=false` (session-only; only user menu picks persist); (b) `reprepareStream` = real re-prepare (`setMediaItem(currentItem, pos) + prepare()`) — kills hung loaders; stage-0 cap also triggers it; (c) **wedged-loader guard**: STATE_IDLE > 10 s while Phase.Ready ⇒ `rebuildAtPosition(null,false)` (automated force-close+reopen); `idleSinceMs` tracked in the listener; (d) auto-switch resolves the REST of the provider order in one pass with `excludeHost` (StreamResolver prefers a different CDN host; falls back to same-host if all share it) + logs same-backend landings; (e) failed switch resets `switchingSource`, re-arms stallStage=2 and adds failed providers to `failedProviders` (autoSwitchProvider skips them) — no more latched-forever switches.
2. **Subtitles — the REAL root cause (v0.9 capture never worked):**
   - log.txt proved: no "captured subtitle body" line ⇒ `siteSubs` empty ⇒ tier-2 armed the listing download ⇒ log line `[Subs] overlay subtitle "English" armed … sync=0ms`.
   - **Capture-killing bug (mine):** `shouldInterceptRequest` intercepted ALL `{host}/wyzie*` — including the `/wyzie/{TOKEN}` subtitle FILE downloads — re-served them as `application/json` ⇒ the JS fetch-sniffer's `looksSub` content-type gate rejected them ⇒ zero captures ever. Fix: intercept ONLY the listing (exact path `/wyzie` + `id` query param); token files pass through the WebView untouched (real cookies + real content-type ⇒ sniffer captures).
   - **Pick bug:** tier-2 took the first language match in RAW order; the sites (verified in their bundles: `586.beauty.js:7761-7782`, `281.beauty.js`) sort the listing **UTF-8 first, non-HI before HI**, then arm the first track of `localStorage["language"]`. With 34 tracks (La La Land) that's a DIFFERENT file ⇒ arbitrary timelines. Fix: `preAttachSubtitle` sorts with the site's comparator + exact-language-first pick; mapple = stable sort over encoding-less listing preserves raw order = mapple's own first-English pick.
   - **mapple listing capture (new):** mapple's listing comes from a Next.js server action (RSC stream, ct `text/x-stream`), never /wyzie. JS hook now forwards listing-shaped bodies (`"url"` + `"lang"|"language"|"label"|"display"`, no `-->`) to `onSiteSubListing` → `parseListingTracks` (tolerant RSC/JSON extractor, maps `{lang,label,url,isHearingImpaired}` → `Wyzie.Sub` + `isHearingImpaired` field added to the model; referer ladder extended with mappletv.uk/mapple.fun).
   - Site-paired arming: `attachSubtitleCues(sub, siteNative)` — site tracks force `_subDelayMs=0` (never inherit per-provider offsets calibrated against the WRONG files); log line **"SITE-PAIRED subtitle … sync=0ms"**. Menu picks: siteNative = url ∈ providerSubs.
   - Also: localStorage seeding retries on every injection (guard no longer stops it); periodic muted `video.play()` nudges (~25×/1.5 s) so the page actually plays and downloads its auto-selected subtitle inside the harvest; sub-grace window 8 s when a listing was captured.
3. **Icon:** legacy full-bleed square `ic_launcher.png` (48/72/96/144/192) generated from the recovered 1227×1224 source (git history); `mipmap-anydpi-v26/ic_launcher.xml` (adaptive round mask) DELETED; manifest icon/roundIcon → the PNGs; `ic_launcher_bg.png` mipmaps kept for the HomeScreen in-app logo.
4. **Home category titles:** `SectionHeader`/`MediaRow`/`PosterCard` title Texts had no color ⇒ Compose default `LocalContentColor = BLACK` on the dark background (home root is a `Column`, not a `Surface`). Fixed with explicit `color = onBackground`.

## Known-open / next-prompt ideas

- Website-vs-desktop-app feasibility question was answered in chat (browser can't hold a locked 4K without MediaSource abstractions + cache quota ≈ 1% of the native disk cache; Chromium desktop wrapper would). No implementation asked yet.
- If first-open still stalls on the user's line, the next lever is the playback OkHttp `callTimeout` (currently 0 = infinite) — NOT touched this round (buffer engine area).

## v0.9.0 changes (previous session)

1. **Site-synced subtitles (the timing fix):**
   - `WebViewHarvester` HOOK_JS now wraps `fetch` responses: any body that parses as SRT/VTT (`-->` ×3, 150B–2MB) from a subtitle-ish content-type/extension is reported via `__loltube.onSiteSubtitle(url, body)` → `SiteSubtitle(url, body, coupled)`; `coupled = !url.contains("/wyzie")`.
   - HOOK_JS seeds `localStorage["language"] = <preferredSubtitleLang>` at document start (vidfast/vidcore auto-select + auto-download that track = the stream-coupled file; mapple auto-selects English via its server action + fetches it).
   - HarvestResult.siteSubs → ResolvedStream.siteSubs → PlayerViewModel `_siteSubs`.
   - Priority: site-synced capture (parse captured body directly, zero network) > `/wyzie` listing > direct Wyzie API. Sync delay forced **0** for site-synced (never inherits old per-provider offsets).
   - Grace window after early-exit extended to 4s waiting for the subtitle capture.
   - Subs menu shows "— Site-synced (matches this stream) —" section; label "Site-synced" / "Site fallback".
2. **Stretch rewrite (`applyAspectTransform` in PlayerScreen.kt):**
   - Letterbox (FIT / AUTO within 0.5% / no manual stretch): `RESIZE_MODE_FIT`, identity transform.
   - ANY covering case (FILL/AUTO/zoom/manual stretch>100): `pv.resizeMode = RESIZE_MODE_FILL` — the AspectRatioFrameLayout = full screen at layout level, compositor stretches the video buffer (the sites' `object-fit: fill` equivalent). Extra scaling (ZOOM deficient-axis `rel`, manual multipliers) crops at SCREEN edges, never behind frame bars.
   - ZOOM = scale deficient axis only (uniform in video space).
3. **Immersive loading** (`Common.kt` → `ImmersiveLoading`): poster Ken-Burns backdrop, ambient amber orbs, LoLTube wordmark, sweep progress bar, step checklist (Loading player → Verifying → Preparing). Used in: PlayerScreen LoadingMeta + Resolving, DetailsScreen loading, WebViewPlayerScreen (until ~900ms post onPageFinished).
4. **`ModernBuffering`**: rotating gradient arc + halo, 400ms delayed fade-in — replaces the plain spinner mid-play.

## Architecture map (quick)

- `MainActivity` → `AppNav` → routes home / details/{imdb}/{type} / player/{...}?s&e&provider&startAt / settings / logs / webview?u.
- Playback: DetailsScreen Play → PlayerViewModel(init: Cinemeta meta → resolve start → startResolve) → `StreamResolver.resolve(req, order, prefSubLang)` → `WebViewHarvester.harvest(embedUrl, prefSubLang)` (offscreen WebView, HOOK_JS at document start; captures manifests via XHR/fetch/src hooks, /wyzie listing via shouldInterceptRequest proxy, site subtitle bodies via fetch-response sniffing) → `StreamVerifier.pickBest` → native ExoPlayer (`PlayerEngine.build` with Deep 4K LoadControl, SafeRenderers/SafeDataSource, PlaybackCache disk LRU, MappleStreamInterceptor + ManifestCapInterceptor on OkHttp).
- Subtitles: app-rendered Compose overlay (`SubtitleOverlay`), cue tick 100ms, `Subtitles.activeCueAt(cues, pos, delay)`, per-provider ±60s delay persisted (`subDelayByProvider`).
- Storage: `StorageJanitor.sweepOnExit` on MainActivity.onDestroy(isFinishing) when `autoCleanOnExit`.
- Settings persisted via DataStore (`Stores.kt`): providerOrder, quality, aspect, bufferProfile=DEEP default, sub lang/size/color/bg, subDelayByProvider, stretchY/X, autoClean, etc.

## Key research facts (from zip.zip SingleFile saves + live captures)

- vidfast/vidcore: same player codebase; decrypted config (JSVMP) contains `url` + `tracks[{file,label}]` per server; auto-select via `localStorage["language"]`; subtitle download is plain `fetch(t.url)`; `/wyzie?id=...` is their fallback (content-generic). HLS manifests have NO subtitle renditions; `hls.subtitleTrack = -1` forced.
- mapple: hls.js 1.6.16; subtitles via Next.js server action `fetchSubtitlesAction` → `[{lang,label,url,...}]`; auto-selects English by default (`autoSubtitles: true`); parser normalizes VTT→SRT, drops ad cues; user offset `timing.offset` default 0.
- All three: SRT/VTT sidecar files, timing = raw cue times + user slider (default 0). Sync comes from the backend pairing the right file with the right copy.
- Sites' video fit: vidfast/vidcore `object-fit: contain`; mapple auto (cover if >2.5:1 else contain).
- Research artifacts in the sandbox at `/home/z/my-project/work/` (zip sites at /tmp/zipsites may be gone between sessions; zip.zip source of truth is `/home/z/my-project/upload/zip.zip`).

## Open ideas / not done

- Windows/desktop port (user asked "app or website for PC?" — answered in chat + README §"App or website": app is the right home for locked 4K; website can't guarantee MSE buffers/codec pinning).
- Optional next: per-title (not per-provider) sync offset for fallback subs; subtitle language picker could offer ALL captured site tracks (currently captures only the auto-selected one).
- The in-player Aspect menu labels ("Stretch" = FILL) — semantics unchanged in v0.9.

## Build & verify loop (every session)

1. Edit code in `/home/z/my-project/work/loltube` (the clone with the PAT remote).
2. Commit + push to `main` → Actions builds APK → rolling `latest` release.
3. Check build status: `curl -s -H "Authorization: Bearer $PAT" https://api.github.com/repos/skyro777/LoLTube/actions/runs?per_page=1` and fetch the run's jobs/logs if it fails.
4. User side-loads `LoLTube-release.apk` (same signing key, installs over previous).
5. Ask user for fresh `log.txt` in repo root when debugging playback (delete after use; don't commit it).

---

## v1.1.0 — the vulkan-1.dll black screen + the immersive/detail round (latest session)

**User field report #2 (log.txt, committed to repo)**: black screen on play → "mpv.exe - System Error: The code execution cannot proceed because vulkan-1.dll was not found" + "I feel like Titan isn't detailed — no immersive animations when clicking things". Plan (user's sketch): parallel-agent audits of Titan + Android-parity check, then a web-research wave, then fixes.

**Root cause (log-verified, line 23:12:27→23:12:32)**: mpv spawned (pid 8380) → "IPC pipe connect failed within 5 s" → "mpv init failed". The zhongfly mpv build links `vulkan-1.dll`; the user's GPU driver doesn't ship the Vulkan runtime → process dies at load (system error dialog) → pipe never exists → recovery ladder can never succeed.

**v1.1.0 fixes — committed ad8192d, full changelog `docs/titan-v1.1.0-immersive-pass.md`:**

1. **Black screen**: workflow bundles the official Vulkan Runtime loader (vulkan-1.dll, LunarG 1.3.296.0 x64, Apache-2.0, URL pinned in `VULKAN_RT_ZIP`) into `mpv\` + license file; `MpvHost` pins `--gpu-api=d3d11` (never needs Vulkan ICDs on Win10/11); pinpoint spawn-failure diagnostics (process exited vs hung-behind-dialog). 
2. **Immersive pass** (audit agent 2-a's top-20 list, ~18 implemented): new `UI/Fx.cs` (Press squash+BackEase spring, HoverScale, PanelIn, Stagger, ColorTo) + Theme.xaml template upgrades (GradientButton/Ghost/IconButton/TabPill/OptionRow get press scale + BackEase exits; slider FocusRing animates); PosterCard press; continue-card hover/press/glow; episode-row hover tint+accent bar+thumb scale; genre/season chip hover/press+animated selection color; **sliding tab indicator** (HomeView.xaml Grid + TranslatePoint); **directional navigation crossfade** (Navigation.cs rewritten, host is a Grid, out+in animates, cached-Home-safe); flyout float-in; seek thumb fade+grow; failed/up-next rise-in; hero text crossfade + dot hover grow; grid/search cascades; ToggleSwitch two-layer crossfade + squash; description animated expand; settings scroll-preserving rebuild + "Freed X MB".
3. **Playback hardening** (audit agent 2-b's critical findings): mpv respawn (`MpvHost.Respawn` + FullRebuild re-Attach), ladder terminal → `Phase=Failed`, Job Object `KILL_ON_JOB_CLOSE` (no orphaned mpv.exe on crash), OpenInWebView stops native playback (no double audio), StreamProxy per-request linked CTS (no mid-body keep-alive cancels), `MpvHost.Duration` event wired, EnsureAttachedAsync 15s bound, WebView fallback single-instance + `Close()` (browser-leak fix) + ProcessFailed logging, sync `PlayerView.TeardownNow()` on App.Exit.
4. **Android parity** (audit agent 2-c): in-player status toast (mid-playback messages were invisible), **Audio track menu** (mpv track-list/aid; new AudioButton), **"From this stream" embedded subs** (sid, mpv-side rendering; overlay steps aside), Stats +video-size/bitrate/drops/stream-kind, sub-sync steps ±5…±0.1s, Subs/Sync/Audio live-state labels, episode air date + 2-line overview, flyout-safe auto-hide.
5. **UiScale**: 1080p tier 115%→**125%**, 1440p+→130% (the "text too small" report). Version 1.1.0.

**Compile-safety**: no local Windows; a full review subagent over the staged diff found exactly one blocker (`_statBitrate` undeclared) — fixed pre-push; all files brace/paren balanced, XAML parses. **CI: push ad8192d triggered `Build Titan (Windows)` — watch its conclusion before shipping.**

**Sandbox notes (keep carrying forward)**: the clone at /home/z/loltube-src is depth-1 with the PAT; commit+push early (done: 42981a6 vulkan-only first, then ad8192d full). Local compile via `/home/z/.dotnet` + EnableWindowsTargeting was used in earlier sessions — NOT available this session (no .NET SDK in this sandbox image; relied on the review-agent pass instead).

**CI OUTCOME (v1.1.0 round)**: two iterations — ad8192d/402c0f0 failed on exactly two compile errors (`JsonValueKind.Boolean` doesn't exist in System.Text.Json — fixed with a True/False pattern; WPF `WebView2` has no `Close()` in SDK 1.0.4370.26 — fixed by halting the page + the one-instance reuse bounding the renderer). **baf9bba SUCCEEDED (run 46891516147)**: 253 published files, mpv folder 8 files **including vulkan-1.dll (SHA256 8644669401D2C080…)**, Titan.exe/Titan.dll signed, `Titan-win-x64.zip` 114.1 MiB **live on the rolling `titan-latest` release (updated 2026-12-02 13:28 UTC)**. The intermediate vulkan-only commit 42981a6 ALSO built successfully (run 46881942174) — the workflow bundling path was validated twice.

---

## v1.2.0 — the REAL black-screen root cause: invalid mpv option + WPF airspace (current round)

**User field report #3 (log.txt, v1.1.0 session)**: STILL black screen on play, no loading screen, 2-3 failed attempts so far. Critical new evidence: `mpv exited during init (code 1)`.

**Root cause #1 — THE fix (empirically reproduced with a real mpv 0.40 binary by research agent 1-a)**:
`--no-input-default` is **NOT an mpv option** (the real one is `--input-default-bindings`). mpv's CLI parser does EXACT-name matching → `Error parsing option no-input-default (option not found)` → **exit code 1 BEFORE the IPC pipe is ever created**. This fits perfectly: DLL failures exit `0xC0000135`, not 1 — v1.1.0's vulkan bundling DID work; mpv then died on its own command line instead. `--no-terminal` ("completely silences any message output") + no stream redirection made the reason invisible for three rounds.

**Root cause #2 (why "not even loading screen appears")**: WPF airspace — the black `MpvPanel` child HWND renders ABOVE all WPF overlays in the same top-level window. The loading spinner, the Failed card, top/bottom bars, subtitles and toast were all there — just covered. Only `Flyouts` popups (top-level HWNDs) render above the video surface.

**v1.2.0 changes**:

1. **MpvHost.cs** — every spawn arg verified vs the manual + empirically: `--no-input-default-bindings` (THE fix), canonical `--sid=no`/`--audio-display=no`, dropped `--no-terminal`, added `--no-config`, input-ownership set (`--input-vo-keyboard=no --no-input-cursor --input-media-keys=no --input-builtin-bindings=no --input-builtin-dragging=no --input-builtin-drag-and-drop=no --media-controls=no --cursor-autohide=no`), `--vo=gpu-next,gpu` fallback chain, `--no-msg-color --msg-level=all=error`, `--log-file=%TEMP%\Titan\mpv-diag\` (auto-purged >2 days). **stdout+stderr both redirected** into a 400-line ring; `DescribeExitCode` translates 1/2/0xC0000135/0xC0000142; `FailureSummary()` feeds the Failed screen + log; `NeedsRespawn` for retry. mpv version now logged at IPC hello.
2. **4K runway**: `--demuxer-max-bytes` 230→512 MiB + 128 MiB back + `--demuxer-readahead-secs=20` (230 MiB ≈ only 76 s @25 Mbps — the Deep 45-120 s targets could never land player-side).
3. **PlayerController.cs**: `AttachHwnd` spawns mpv on a worker thread (was a 5 s UI freeze); Respawns a dead mpv on Retry (was a dead loop through the 15 s watchdog); `OnMpvInitFailed` goes straight to Failed with the REAL reason (exit code + mpv output tail) instead of the generic attach message; watchdog message carries the failure summary too.
4. **PlayerView.xaml(.cs) — airspace fix**: full-chrome overlay `Popup` (`AllowsTransparency`, `PlacementMode.Relative`, size-synced + nudged on window move/resize). At Loaded the chrome (InputLayer, Subs, LoadingHost, TopBar, ControlsPanel, FailedHost, UpNextHost, FloatingHint, StatusToastHost) is re-parented into it — loading/error/controls/subtitles now render ABOVE the mpv surface, before AND during playback. Popup root carries the same PreviewKeyDown/MouseMove handlers. `_attached` view guard resets on LoadingMeta/Resolving so Retry re-attaches; the false "panel attached" log now says "attach initiated (async)".

**Verification loop**: push → CI compiles (no local Windows/.NET SDK this session — brace/syntax reviewed by hand) → download artifact → user runs → if mpv still dies, the Failed screen + log now NAME the exact reason (that mechanism is the permanent insurance).

**CI OUTCOME (v1.2.0 round)**: push 106e022 failed compile — CS0102 duplicate diagnostic fields in MpvHost (an earlier partial edit collided with the scripted edit; only blocker, 11 deleted lines). **78bf759 SUCCEEDED (run 46925600842, 2026-12-02 16:26 UTC)**: 249 published files, mpv folder 8 files incl. vulkan-1.dll (SHA256 8644669401D2C080…), Titan.exe+Titan.dll signed, `Titan-win-x64.zip` 114.1 MiB live on the rolling `titan-latest` release (asset updated 16:28 UTC). Artifact zip inspected locally: `mpv/mpv.exe` (123.8 MB), `mpv/vulkan-1.dll` (1.4 MB) + VulkanRT license, self-contained .NET 8 runtime.

**What the user should see now on the v1.2.0 build**: click Play → the loading spinner + status text are VISIBLE over the black surface (airspace fix); mpv spawns with a valid arg list → IPC ready in ~200 ms → playback. If mpv STILL dies on some machine, the Failed screen + log now carry the literal reason (exit code + mpv's own output line) — the permanent no-more-blind-debugging insurance.

---

## v1.3.0 — the whole-app freeze eliminated at the root + the freeze-proof debug build-in (current round)

**User field report #4**: v1.2.0 no longer dies silently, but on click Play the app hangs at "loading playback" and the ENTIRE app freezes — couldn't even open the log. User asked for (a) the freeze fixed, (b) a "debug app" that saves logs to disk where they can be found, (c) full understanding via parallel subagent waves + deep web research before touching code.

**Wave 1 (4 parallel agents — code audit ×2 + web research ×2; 3 returned complete reports)**:
- **Agent 1-a (playback-path audit)** found FOUR UI-thread blockers: (H1) the recovery ladder's `FullRebuildAsync` ran `_mpv.Respawn()` (Kill + `WaitForExit(1500)`) + `_mpv.Attach()` (Process.Start + 5 s `Thread.Sleep` connect loop + 3 s `.GetAwaiter().GetResult()` handshake) INLINE on the Dispatcher — ~9.5 s hard freeze per attempt, re-entered by every ladder stage, the watchdog and the wedged-loader guard → the permanently frozen window; (H2) `MpvHost.CommandAsync` did a synchronous, UNBOUNDED `pipe.Write` under `_sendLock` on the calling (UI) thread — one hung WriteFile = app frozen forever; (H3/H4) GPU-init-hang interplay; (H5) DiskCache ctor I/O.
- **Agent 1-b (infra audit)**: file logging ALREADY existed (`%LOCALAPPDATA%\Titan\logs\titan.log`, 2 MB rotation keep 2, independent writer thread — survives UI freezes, ≤1 s idle flush); missing: hang watchdog, crash dumps, flush-on-dispatcher-exception, single-instance.
- **Agent 2-b (web research, 48 sources)**: full WPF deadlock catalog (`.Result`/`Wait`/sync-Invoke/pipe-fill/STA/WebView2 rules — MS docs + Cleary + WebView2Feedback issues), freeze-proof logging doctrine (per-line flush), `UiHangWatchdog` pattern (DispatcherTimer heartbeat at Background priority + dedicated non-pool watcher thread + minidump + self-kill), `MiniDumpWriteDump` P/Invoke (verified against goldshtn/minidumper source).
- **Agent 2-a (mpv research) timed out** — superseded by a deterministic local verification instead (below).

**Deterministic verification (no guessing this round)**: downloaded the EXACT pinned mpv build CI ships (zhongfly 2026-11-29), extracted with 7z-wasm + pefile: **every v1.2.0 spawn arg string exists in the binary** (command line valid) and **vulkan-1.dll IS a real import** of mpv.exe — so in v1.2.0 mpv starts, connects and `loadfile` runs; the freeze is Titan-side UI-thread blocking, exactly the H1/H2 chain. (Sandbox got a .NET 8 SDK at /home/z/.dotnet again → full local compile.)

**v1.3.0 changes (all compile-verified locally — 0 errors, pre-existing warnings only)**:

1. **MpvHost.cs — no unbounded or multi-second blocking call remains**:
   - `CommandAsync` writes are now **async, timeout-bounded (2.5 s) on a `SemaphoreSlim`** — the old sync `pipe.Write` under `_sendLock` on the UI thread was the one-forever-freeze primitive. A stalled write marks the pipe dead (clean Failed screen + logged reason) instead of freezing the caller. `_sendLock` now guards only `_pending` bookkeeping (never held across I/O).
   - `Attach` → **`AttachAsync`**: `ConnectAsync(150)` + `Task.Delay` backoff (no `Thread.Sleep`), async handshake (no `.GetAwaiter().GetResult()`).
   - `KillProcess`: Kill only, **no `WaitForExit(1500)`** — was a 1.5 s freeze per rebuild on the UI thread; the kill-on-close job object owns reaping.
   - Renderer: `--vo=gpu,gpu-next` (classic battle-tested embed path first) + `--hwdec=auto-safe`.
2. **PlayerController.cs**: `FullRebuildAsync` respawns/attaches mpv via `await Task.Run(() => _mpv.AttachAsync(_hwnd))` — the recovery ladder can never freeze the UI again; a failed rebuild attach now surfaces the Failed screen with `FailureSummary()` (exit code + mpv output tail) instead of re-entering the ladder.
3. **StreamProxy.cs**: `Dispose` no longer `_acceptTask.Wait(2 s)` and `MediaStore.DisposeInternal` no longer `_worker.Wait(1 s)` — both loops self-terminate (cancelled + woken, self-logging catch-alls); the waits stacked multi-second freezes on every source switch/stop/exit.
4. **Util/UiHangWatchdog.cs (NEW — the "debug app" build-in)**: DispatcherTimer heartbeat (Background priority, 2 s) + dedicated `Titan-hang-watchdog` thread. UI frozen > 10 s → FATAL log line + **minidump of every thread** (`titan-hang-*.dmp`, dbghelp `MiniDumpWriteDump`, thread-info+handle-data class) + managed UI-thread stack snapshot (Send-priority Dispatcher probe, 3 s deadline) + **`FREEZE-REPORT.txt`** into `%LOCALAPPDATA%\Titan\logs`; frozen > 60 s → flush + self-terminate (exit code 3) so the user restarts instead of staring at a dead window. `MiniDumper` (P/Invoke) included.
5. **App.xaml.cs**: watchdog installed at startup; `AppLog.FlushNow()` added to `DispatcherUnhandledException`; single-instance `Mutex`; fatal MessageBox now names the log file path; version string 1.3.0.
6. **README**: v1.3.0 notes + a "Titan (Windows) diagnostics" troubleshooting block (log path, freeze report, dumps, mpv-diag location). csproj `<Version>1.3.0</Version>`.

**Expected field result**: click Play → mpv spawns off-thread, pipe connects async, `loadfile` writes with a 2.5 s cap → either playback, or a clean Failed screen WITH the reason; the UI can no longer freeze anywhere on the playback path — and if a freeze ever occurs anywhere else, the watchdog captures the exact stack + dump + report within 10 s. **The verification loop for the user: reproduce → open `%LOCALAPPDATA%\Titan\logs` → FREEZE-REPORT.txt + titan.log name the exact blocking frame.**
