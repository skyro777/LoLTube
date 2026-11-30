// ─────────────────────────────────────────────────────────────────────────────
// HookJs.cs — the injected JavaScript for the Titan harvest/player WebViews.
//
// GENERATED FILE: the JS constants below are extracted VERBATIM from the Kotlin
// sources by /home/z/titan-tools/extract_hook.py (task I-3). Do not hand-edit the JS
// constants — re-run the extractor against the Kotlin originals instead.
//
//   HookJs.Code          = Shim + "\n" + the Android HOOK_JS (WebViewHarvester.kt
//                          hookJs), placeholders __LANG__/__NUDGES__ intact.
//   HookJs.BuildCode(…)  = Code with the placeholders substituted at runtime — exactly
//                          the values the Kotlin injected (prefLang.take(8) with quotes
//                          stripped; 90 nudges for the mapple/long profile, else 25).
//                          BuildCode is what gets injected into a WebView2.
//   HookJs.PlayerChromeJs / PlayerChromeCss — the section 4.7 WebViewPlayerScreen
//                          inject (black full-bleed page, video object-fit:fill).
//
// The shim maps the six Android @JavascriptInterface methods of the __loltube bridge
// onto window.chrome.webview.postMessage(JSON.stringify({m,a})) so the hook runs
// unmodified under WebView2 (both render in Chromium). The Kotlin hook string contains
// no Kotlin ${...} template interpolation — the only runtime substitutions are the two
// placeholders handled by BuildCode.
//
// Shared plumbing kept alongside (used by both WebViewHarvester and
// UI/WebViewPlayerView): ChromeUserAgent, BrowserArguments, the shared WebView2
// environment cache and the {m,a} webmessage parser.
// ─────────────────────────────────────────────────────────────────────────────

using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Titan.Util;

namespace Titan.Providers;

public static class HookJs
{
    /// <summary>WebView2 bridge shim: defines window.__loltube with the six Android
    /// @JavascriptInterface methods (the complete bridge of WebViewHarvester.kt lines
    /// 154–239) on top of window.chrome.webview.postMessage.</summary>
    public const string Shim =
        """(function(){ if (window.__loltube) return; var send=function(m,a){ try{ window.chrome.webview.postMessage(JSON.stringify({m:m,a:a})); }catch(e){} }; window.__loltube={ onCandidate:function(){send("onCandidate",Array.prototype.slice.call(arguments))}, onState:function(){send("onState",Array.prototype.slice.call(arguments))}, onSiteSubtitle:function(){send("onSiteSubtitle",Array.prototype.slice.call(arguments))}, onSiteSubListing:function(){send("onSiteSubListing",Array.prototype.slice.call(arguments))}, onMappleSource:function(){send("onMappleSource",Array.prototype.slice.call(arguments))}, onMappleProbeDone:function(){send("onMappleProbeDone",Array.prototype.slice.call(arguments))} }; })();""";

    /// <summary>The Android HOOK_JS, VERBATIM, prefixed by the WebView2 shim
    /// (shim + "\n" + hook). The __LANG__/__NUDGES__ placeholders are still present —
    /// inject with <see cref="BuildCode"/>, not with this constant.</summary>
    public const string Code =
        """
(function(){ if (window.__loltube) return; var send=function(m,a){ try{ window.chrome.webview.postMessage(JSON.stringify({m:m,a:a})); }catch(e){} }; window.__loltube={ onCandidate:function(){send("onCandidate",Array.prototype.slice.call(arguments))}, onState:function(){send("onState",Array.prototype.slice.call(arguments))}, onSiteSubtitle:function(){send("onSiteSubtitle",Array.prototype.slice.call(arguments))}, onSiteSubListing:function(){send("onSiteSubListing",Array.prototype.slice.call(arguments))}, onMappleSource:function(){send("onMappleSource",Array.prototype.slice.call(arguments))}, onMappleProbeDone:function(){send("onMappleProbeDone",Array.prototype.slice.call(arguments))} }; })();
(function(){
  // seed the site's stored language on EVERY injection — the
  // document-start context can silently fail (storage not ready),
  // and the hook guard must not stop the retry.
  try {
    if (window.localStorage) {
      localStorage.setItem('language', '__LANG__');
    }
  } catch(e) {}
  // MAPPLE ONLY — take control of its 13-source rotation: mapple
  // persists the user's source drag-order in localStorage
  // ("mapple_source_orderv3", a JSON array of source ids). Seeding
  // it puts the 4K-confirmed sources first (s25, mapple, s2, s28,
  // s19, s16, s10, then the rest), so its rotation engine tries
  // the quality sources before the 720p ones. Also clears
  // "mapple_retry_count" — the page skips its FIRST source when
  // that counter is >= 2 (a stale retry count would silently
  // demote whatever we put first).
  try {
    if (location.hostname.indexOf('mapple') >= 0 && window.localStorage) {
      localStorage.setItem('mapple_source_orderv3', JSON.stringify(
        ["s25","mapple","s2","s28","s19","s16","s10","s27","s4","s12","s6","s7","s8"]
      ));
      localStorage.removeItem('mapple_retry_count');
    }
  } catch(e) {}
  if (window.__loltube_hooked) return;
  window.__loltube_hooked = true;
  // ===== MAPPLE DIRECT SOURCE CONTROL (the 13 sources) =====
  // Mapple's own player rotates its sources "first online wins".
  // This probe takes DIRECT control instead: it piggybacks the
  // page's own session (captured from its /api/ui/session +
  // /api/media-session responses), then resolves EVERY source's
  // encrypted stream itself (POST /api/encrypt per source ->
  // GET the encrypted URL -> fetch the master -> parse RESOLUTION)
  // and reports the full quality table to the app, which then
  // plays the BEST source instead of whatever the rotation found.
  var __mp = { requestToken: null, streamToken: null, mediaId: null, mediaType: 'movie', tv_slug: '', started: false, ownTried: false, bootTries: 0 };
  try {
    var __seg = location.pathname.split('/').filter(Boolean);
    var __last = __seg.length ? __seg[__seg.length - 1] : '';
    var __mtv = __last.match(/^(\d+)-(\d+)-(\d+)$/);
    var __mmv = __last.match(/^(\d+)$/);
    if (__mtv) { __mp.mediaId = parseInt(__mtv[1], 10); __mp.mediaType = 'tv'; __mp.tv_slug = __mtv[2] + '-' + __mtv[3]; }
    else if (__mmv) { __mp.mediaId = parseInt(__mmv[1], 10); __mp.mediaType = 'movie'; __mp.tv_slug = ''; }
  } catch(e) {}
  function __mpReport(s, h, url) {
    try { __loltube.onMappleSource(s, String(h), url || ''); } catch(e) {}
  }
  function __mpStart() {
    if (__mp.started) return;
    if (!__mp.requestToken || !__mp.streamToken || __mp.mediaId == null) return;
    __mp.started = true;
    var SOURCES = ["s25","mapple","s2","s28","s19","s16","s10","s27","s4","s12","s6","s7","s8"];
    var CONC = 3;
    function probeOne(s) {
      return fetch('/api/encrypt', {
        method: 'POST', credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ data: { mediaId: __mp.mediaId, mediaType: __mp.mediaType, tv_slug: __mp.tv_slug, source: s }, endpoint: 'stream-encrypted', requestToken: __mp.requestToken })
      }).then(function(r){ return r.ok ? r.json() : null; }).then(function(enc){
        if (!enc || !enc.url) { __mpReport(s, -1, ''); return null; }
        var u2 = enc.url + (enc.url.indexOf('?') >= 0 ? '&' : '?') +
                 'requestToken=' + encodeURIComponent(__mp.requestToken) +
                 '&token=' + encodeURIComponent(__mp.streamToken);
        return fetch(u2, { credentials: 'include' }).then(function(r){ return r.ok ? r.json() : null; });
      }).then(function(sr){
        if (!sr || !sr.success || !sr.data || !sr.data.stream_url) { __mpReport(s, -1, ''); return null; }
        var su = sr.data.stream_url;
        if ((sr.data.format || '').toLowerCase() === 'mp4' || /\.mp4($|\?)/i.test(su)) { __mpReport(s, 0, su); return null; }
        return fetch(su).then(function(r){ return r.ok ? r.text() : null; }).then(function(txt){
          var h = 0;
          if (txt) { var re = /RESOLUTION=(\d+)x(\d+)/g, mm; while ((mm = re.exec(txt))) { h = Math.max(h, parseInt(mm[2], 10)); } }
          __mpReport(s, txt ? h : -1, txt ? su : '');
        });
      }).catch(function(){ __mpReport(s, -1, ''); });
    }
    var idx = 0, active = 0, done = 0;
    function next() {
      if (idx >= SOURCES.length && active === 0) {
        try { __loltube.onMappleProbeDone(String(done)); } catch(e) {}
        return;
      }
      while (idx < SOURCES.length && active < CONC) {
        (function(s){
          active++;
          probeOne(s).then(function(){ active--; done++; next(); }, function(){ active--; done++; next(); });
        })(SOURCES[idx++]);
      }
    }
    next();
  }
  function __mpSolvePow(pow) {
    return new Promise(function(res){
      var settled = false;
      function fin(v){ if (!settled) { settled = true; res(v); } }
      try {
        var w = new Worker('/pow-worker.js');
        var to = setTimeout(function(){ try { w.terminate(); } catch(e1) {} fin(null); }, 9000);
        w.onmessage = function(e){ clearTimeout(to); try { w.terminate(); } catch(e2) {} var d = e && e.data; fin(d && d.found ? d.nonce : null); };
        w.onerror = function(){ clearTimeout(to); try { w.terminate(); } catch(e3) {} fin(null); };
        w.postMessage({ challenge: pow.challenge, difficulty: pow.difficulty });
      } catch(e) { fin(null); }
    });
  }
  // bootstrap watcher: the page seeds __REQUEST_TOKEN_BOOTSTRAP__
  // itself; if its own media-session call wasn't visible, make our
  // own (with the PoW worker) after ~20 s.
  if (location.hostname.indexOf('mapple') >= 0) {
    var __mpTimer = setInterval(function(){
      try {
        if (__mp.started) { clearInterval(__mpTimer); return; }
        if (!__mp.requestToken && window.__REQUEST_TOKEN_BOOTSTRAP__ && window.__REQUEST_TOKEN_BOOTSTRAP__.then) {
          window.__REQUEST_TOKEN_BOOTSTRAP__.then(function(s){
            if (s && s.token && !__mp.requestToken) { __mp.requestToken = s.token; __mpStart(); }
          }).catch(function(){});
        }
        if (!__mp.streamToken && __mp.requestToken && __mp.mediaId != null && !__mp.ownTried && __mp.bootTries > 13) {
          __mp.ownTried = true;
          fetch('/api/media-session', {
            method: 'POST', credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ mediaId: __mp.mediaId, mediaType: __mp.mediaType, tv_slug: __mp.tv_slug, requestToken: __mp.requestToken })
          }).then(function(r){ return r.ok ? r.json() : null; }).then(function(st){
            if (st && st.token) { __mp.streamToken = st.token; __mpStart(); return; }
            if (st && st.requiresPow && st.pow) {
              __mpSolvePow(st.pow).then(function(nonce){
                if (nonce == null) return;
                fetch('/api/media-session', {
                  method: 'POST', credentials: 'same-origin',
                  headers: { 'Content-Type': 'application/json' },
                  body: JSON.stringify({ mediaId: __mp.mediaId, mediaType: __mp.mediaType, tv_slug: __mp.tv_slug, requestToken: __mp.requestToken, pow: { challengeId: st.pow.challengeId, nonce: nonce } })
                }).then(function(r){ return r.ok ? r.json() : null; }).then(function(st2){
                  if (st2 && st2.token) { __mp.streamToken = st2.token; __mpStart(); }
                }).catch(function(){});
              });
            }
          }).catch(function(){});
        }
        __mpStart();
      } catch(e) {}
      if (++__mp.bootTries > 120) clearInterval(__mpTimer);
    }, 1500);
  }
  function send(url, kind){
    try { __loltube.onCandidate(url, kind); } catch(e) {}
  }
  function classify(u){
    if (!u) return null;
    u = String(u);
    if (u.indexOf('blob:') === 0 || u.indexOf('data:') === 0) return null;
    if (/\.m3u8(\?|#|$)/i.test(u)) return 'm3u8';
    if (/\.mpd(\?|#|$)/i.test(u)) return 'mpd';
    if (/(master|manifest|playlist)[^\/]*\.m3u8/i.test(u)) return 'm3u8';
    if (/format=m3u8/i.test(u)) return 'm3u8';
    if (/\.mp4(\?|#|$)/i.test(u)) {
      if (/(segment|fragment|chunk|seg-|init-)/i.test(u)) return 'fragment';
      return 'mp4';
    }
    if (/\.(m4s|ts|webm)(\?|#|$)/i.test(u)) return 'fragment';
    return null;
  }
  // keep nudging the page's video to actually PLAY (muted): the
  // site downloads its auto-selected subtitle around playback —
  // that file is the stream-coupled subtitle we want to capture.
  // Long mode (mapple): the source rotation needs minutes, so the
  // nudge keeps pressing play the whole window.
  var nudges = 0;
  try {
    var nudgeTimer = setInterval(function(){
      try {
        document.querySelectorAll('video').forEach(function(v){
          v.muted = true; v.volume = 0;
          var p = v.play(); if (p && p.catch) p.catch(function(){});
        });
        if (++nudges >= __NUDGES__) clearInterval(nudgeTimer);
      } catch(e) {}
    }, 1500);
  } catch(e) {}
  var xo = XMLHttpRequest.prototype.open;
  XMLHttpRequest.prototype.open = function(m, u){
    try { var k = classify(u); if (k) send(u, k); } catch(e){}
    return xo.apply(this, arguments);
  };
  if (window.fetch) {
    var ff = window.fetch;
    window.fetch = function(input, init){
      var u = '';
      try {
        u = (typeof input === 'string') ? input : (input && input.url) ? input.url : '';
      } catch(e) {}
      var k = classify(u); if (k) send(u, k);
      var pr = ff.apply(this, arguments);
      try {
        // piggyback the page's own session tokens for the mapple
        // source probe (request body of media-session also carries
        // mediaId/mediaType/tv_slug — the ground truth params)
        if (__mp && /^https?:/i.test(u) &&
            (u.indexOf('/api/media-session') >= 0 || u.indexOf('/api/ui/session') >= 0)) {
          if (u.indexOf('/api/media-session') >= 0) {
            try {
              var ib = (init && typeof init.body === 'string') ? init.body : '';
              if (ib) { var pj = JSON.parse(ib); if (pj) { if (pj.mediaId != null) __mp.mediaId = pj.mediaId; if (pj.mediaType) __mp.mediaType = pj.mediaType; if (pj.tv_slug != null) __mp.tv_slug = pj.tv_slug; } }
            } catch(e1) {}
          }
          pr.then(function(r){
            try {
              r.clone().text().then(function(t){
                try { var sj = JSON.parse(t); if (sj && sj.token) { if (u.indexOf('/api/media-session') >= 0) __mp.streamToken = sj.token; else __mp.requestToken = sj.token; __mpStart(); } } catch(e2) {}
              }).catch(function(){});
            } catch(e3) {}
          }).catch(function(){});
        }
      } catch(e0) {}
      try {
        if (u && /^https?:/i.test(u) && classify(u) === null && u.indexOf('/wyzie?') === -1) {
          pr.then(function(resp){
            try {
              if (!resp || !resp.ok || !resp.clone) return;
              var ct = '';
              try { ct = (resp.headers && resp.headers.get('content-type')) || ''; } catch(e2) {}
              var len = 0;
              try { len = parseInt(resp.headers.get('content-length') || '0', 10) || 0; } catch(e2) {}
              if (len > 3000000) return;
              if (/^(video|audio|image|font)\//i.test(ct)) return;
              var looksSub = /text\//i.test(ct) ||
                             /octet-stream|subrip|x-subrip|force-download|binary\/octet/i.test(ct) ||
                             /\.(vtt|srt|ssa|ass)(\?|#|$)/i.test(u);
              var looksListing = !/^(video|audio|image|font)\//i.test(ct) &&
                                 !looksSub;
              if (looksSub || looksListing) {
                resp.clone().text().then(function(t){
                  try {
                    if (!t || t.length < 20 || t.length > 2000000) return;
                    if (t.indexOf('-->') > 0 && t.split('-->').length >= 3) {
                      __loltube.onSiteSubtitle(u, t);
                      return;
                    }
                    // ASS/SSA subtitle (series tracks are often
                    // full SubStation Alpha scripts — no '-->')
                    if (t.indexOf('[Script Info]') === 0 || /^Dialogue:/m.test(t)) {
                      __loltube.onSiteSubtitle(u, t);
                      return;
                    }
                    // subtitle LISTING (mapple's server action / any
                    // track-array JSON) — the site's own menu
                    if (t.indexOf('"url"') > 0 &&
                        (t.indexOf('"lang"') > 0 || t.indexOf('"language"') > 0 ||
                         t.indexOf('"label"') > 0 || t.indexOf('"display"') > 0)) {
                      __loltube.onSiteSubListing(u, t);
                      // AND download the preferred track right here IN
                      // the page — the page's own origin/cookies/UA
                      // (the exact context the site's player uses)
                      // and the freshest possible token. This is the
                      // series-subtitle fix for listings the app
                      // only SEES (mapple's server action): no
                      // dependency on the page's own auto-arm
                      // timing or a later app-side download.
                      try {
                        var arr = [];
                        try { arr = JSON.parse(t); } catch(pe) {}
                        if (!arr || !arr.length) { var po = t.indexOf('['); if (po >= 0) { try { arr = JSON.parse(t.slice(po)); } catch(pe2) {} } }
                        if (arr && arr.length) {
                          var prefL = ('__LANG__').toLowerCase();
                          function isPrefTrack(x){
                            var l = String(x.lang || x.language || '').toLowerCase();
                            var d = String(x.label || x.display || '').toLowerCase();
                            return l === prefL || l.indexOf(prefL) === 0 || d.indexOf(prefL) === 0 ||
                                   (prefL === 'en' && (l === 'english' || d.indexOf('english') === 0));
                          }
                          var pk = null;
                          for (var ai = 0; ai < arr.length; ai++) { var a1 = arr[ai]; if (a1 && a1.url && isPrefTrack(a1)) { pk = a1; break; } }
                          if (!pk) { for (var aj = 0; aj < arr.length; aj++) { var a2 = arr[aj]; if (a2 && a2.url) { var l2 = String(a2.lang || a2.language || '').toLowerCase(); var d2 = String(a2.label || a2.display || '').toLowerCase(); if (l2 === 'en' || d2.indexOf('english') === 0) { pk = a2; break; } } } }
                          if (pk && pk.url) {
                            fetch(pk.url).then(function(r){ return r.ok ? r.text() : null; }).then(function(st){
                              if (st && st.length > 150 && (st.split('-->').length >= 3 || st.indexOf('[Script Info]') === 0 || /^Dialogue:/m.test(st))) {
                                try { __loltube.onSiteSubtitle(pk.url, st); } catch(se) {}
                              }
                            }).catch(function(){});
                          }
                        }
                      } catch(le) {}
                    }
                  } catch(e3) {}
                }).catch(function(){});
              }
            } catch(e2) {}
          }).catch(function(){});
        }
      } catch(e) {}
      return pr;
    };
  }
  try {
    var d = Object.getOwnPropertyDescriptor(HTMLMediaElement.prototype, 'src');
    if (d && d.set) {
      Object.defineProperty(HTMLMediaElement.prototype, 'src', {
        configurable: true, enumerable: d.enumerable,
        get: function(){ return d.get.call(this); },
        set: function(v){
          try { var k = classify(v); if (k === 'm3u8' || k === 'mpd' || k === 'mp4') send(v, k); } catch(e){}
          d.set.call(this, v);
        }
      });
    }
  } catch(e){}
  try {
    document.addEventListener('playing', function(){
      try { __loltube.onState('playing'); } catch(e){}
    }, true);
  } catch(e){}
})();
""";

    /// <summary>Builds the injectable hook for one harvest/player session: the Kotlin
    /// substitutions applied at runtime — __LANG__ = prefLang.take(8) with quotes
    /// stripped, __NUDGES__ = 90 (long/mapple mode) or 25. This mirrors the Kotlin
    /// .replace() chain of hookJs(prefLang, longNudges).</summary>
    public static string BuildCode(string prefLang, bool longNudges = false)
    {
        var lang = string.IsNullOrEmpty(prefLang) ? "en" : prefLang;
        if (lang.Length > 8) lang = lang[..8];
        lang = lang.Replace("'", "");
        var nudges = longNudges ? "90" : "25";
        return Code.Replace("__LANG__", lang).Replace("__NUDGES__", nudges);
    }

    /// <summary>The section 4.7 WebViewPlayerScreen inject, VERBATIM: black full-bleed
    /// page, video object-fit:fill stretched to 100vw/100vh, autoplay nudged. Injected
    /// on NavigationCompleted (the onPageFinished equivalent).</summary>
    public const string PlayerChromeJs =
        """
(function(){
  try {
    var s = document.createElement('style');
    s.textContent = 'html,body{margin:0!important;height:100%!important;overflow:hidden!important;background:#000}' +
      'video{object-fit:fill!important;width:100vw!important;height:100vh!important}';
    document.head.appendChild(s);
    document.querySelectorAll('video').forEach(function(v){
      v.setAttribute('style','object-fit:fill!important;width:100vw!important;height:100vh!important');
      var p = v.play(); if (p && p.catch) p.catch(function(){});
    });
  } catch(e) {}
})();
""";

    /// <summary>The CSS the section 4.7 inject embeds (html/body + video rules), kept
    /// as a separate constant for re-styling after in-page mutations.</summary>
    public const string PlayerChromeCss =
        """html,body{margin:0!important;height:100%!important;overflow:hidden!important;background:#000}video{object-fit:fill!important;width:100vw!important;height:100vh!important}""";

    /// <summary>Chrome/131 desktop UA — the exact Net.UA the app-side requests use
    /// (contract section 3 I-3: “Chrome/131 desktop UA (Android parity)”; the Kotlin
    /// createWebView never overrides the WebView UA itself).</summary>
    public const string ChromeUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    /// <summary>The WebView2 browser arguments used by every Titan WebView
    /// (autoplay without user gesture, matching mediaPlaybackRequiresUserGesture=false).</summary>
    public const string BrowserArguments = "--autoplay-policy=no-user-gesture-required";

    /// <summary>Shared WebView2 environment: one user-data folder
    /// (%LOCALAPPDATA%\Titan\webview2) with the autoplay argument, shared by the
    /// offscreen harvester and the visible player so both reuse the same browser
    /// process profile (cookies/localStorage stay warm). Thread-safe; failures are
    /// uncached so a later caller can retry.</summary>
    private static Task<CoreWebView2Environment>? s_envTask;

    public static Task<CoreWebView2Environment> GetSharedEnvironmentAsync()
    {
        var t = s_envTask;
        if (t != null) return t;
        var created = CreateEnvironmentAsync();
        var winner = Interlocked.CompareExchange(ref s_envTask, created, null) ?? created;
        if (ReferenceEquals(winner, created))
        {
            // never cache a failed environment — the next caller retries
            _ = created.ContinueWith(
                x => { if (x.IsFaulted) Interlocked.CompareExchange(ref s_envTask, null, x); },
                TaskContinuationOptions.ExecuteSynchronously);
        }
        return winner;
    }

    private static async Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        var userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Titan", "webview2");
        Directory.CreateDirectory(userDataFolder);
        var options = new CoreWebView2EnvironmentOptions
        {
            AdditionalBrowserArguments = BrowserArguments,
        };
        var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder, options).ConfigureAwait(false);
        AppLog.I("Harvest", $"WebView2 environment ready ({userDataFolder})");
        return env;
    }

    /// <summary>Parses one shim message: {"m":method,"a":[args]} posted by
    /// window.chrome.webview.postMessage. Returns null for malformed payloads.
    /// Shared by the harvest bridge dispatch and the player view events.</summary>
    public static (string Method, System.Collections.Generic.List<string?> Args)? ParseMessage(string raw)
    {
        try
        {
            var msg = JsonSerializer.Deserialize<HookMessage>(raw);
            if (msg is null || string.IsNullOrEmpty(msg.m) || msg.a is null) return null;
            return (msg.m, msg.a);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Shape of the shim messages: {"m":"onCandidate","a":["url","kind"]}.</summary>
    private sealed class HookMessage
    {
        public string? m { get; set; }
        public System.Collections.Generic.List<string?>? a { get; set; }
    }
}
