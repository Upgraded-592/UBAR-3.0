// NAME: Upgraded Lyrics
// AUTHOR: Upgraded Lyrics
// DESCRIPTION: Spicy Lyrics-style synced lyrics extension for Spicetify using SPICY_LYRICS_API_KEY.

(async function UpgradedLyrics() {
  // Wait for Spicetify APIs to be ready
  while (
    !window.Spicetify ||
    !Spicetify.Player ||
    !Spicetify.Platform ||
    !Spicetify.Playbar ||
    !Spicetify.showNotification
  ) {
    await new Promise((resolve) => setTimeout(resolve, 150));
  }

  // ============================================================================
  // CONFIGURATION
  // ============================================================================
  // You can paste your key directly here, OR set it inside Spotify via
  // Settings > Lyrics sources > Spicy Lyrics API in the lyrics overlay.
  const DEFAULT_SPICY_LYRICS_API_KEY = "";
  const DEFAULT_API_BASE_URL = "http://127.0.0.1:6969/v1";

  const STORAGE_KEYS = {
    API_KEY: "upgraded-lyrics:SPICY_LYRICS_API_KEY",
    API_BASE: "upgraded-lyrics:API_BASE_URL",
    TIMING_OFFSET: "upgraded-lyrics:TIMING_OFFSET_MS",
    BEAT_SENSITIVITY: "upgraded-lyrics:BEAT_SENSITIVITY",
  };

  // 0..100: how hard the instrumental dots pulse to the music. 0 = no pulse.
  function getBeatSensitivity() {
    const saved = Number(localStorage.getItem(STORAGE_KEYS.BEAT_SENSITIVITY));
    return localStorage.getItem(STORAGE_KEYS.BEAT_SENSITIVITY) !== null && !Number.isNaN(saved) ? saved : 60;
  }

  function getTimingOffsetMs() {
    const saved = localStorage.getItem(STORAGE_KEYS.TIMING_OFFSET);
    if (saved !== null && !Number.isNaN(Number(saved))) {
      return Number(saved);
    }
    return 250; // Default +250ms earlier
  }

  // Per-song fixes, keyed by track uri: { title, artist, offsetMs }. For players whose metadata is wrong
  // (YouTube in UBAR) and songs whose lyrics are timed for another version. offsetMs adds to the global offset.
  const TRACK_OVERRIDES_KEY = "upgraded-lyrics:TRACK_OVERRIDES";
  function readTrackOverrides() {
    try {
      return JSON.parse(localStorage.getItem(TRACK_OVERRIDES_KEY) || "{}") || {};
    } catch (_) {
      return {};
    }
  }
  // A TTML file added for one song (Edit song), stored apart: it can be large.
  const TRACK_TTML_PREFIX = "upgraded-lyrics:TRACK_TTML:";
  const getTrackOverride = (uri) => (uri && readTrackOverrides()[uri]) || {};
  function setTrackOverride(uri, patch) {
    if (!uri) return;
    const all = readTrackOverrides();
    const next = { ...all[uri], ...patch };
    for (const k of Object.keys(next)) if (next[k] === "" || next[k] === 0 || next[k] == null) delete next[k];
    if (Object.keys(next).length) all[uri] = next;
    else delete all[uri];
    localStorage.setItem(TRACK_OVERRIDES_KEY, JSON.stringify(all));
  }

  function getApiKey() {
    return (
      localStorage.getItem(STORAGE_KEYS.API_KEY) ||
      window.SPICY_LYRICS_API_KEY ||
      DEFAULT_SPICY_LYRICS_API_KEY ||
      ""
    ).trim();
  }

  function getApiBaseUrl() {
    const saved = localStorage.getItem(STORAGE_KEYS.API_BASE);
    if (saved && saved.includes("api.spicylyrics.org")) {
      localStorage.removeItem(STORAGE_KEYS.API_BASE);
      return DEFAULT_API_BASE_URL;
    }
    return (saved || DEFAULT_API_BASE_URL).replace(/\/+$/, "");
  }

  // ============================================================================
  // STATE
  // ============================================================================
  let isOpen = false;
  let currentTrackUri = null;
  const lyricsCache = new Map();
  let songOffsetMs = 0; // the current song's own offset (getTrackOverride), read every frame
  let fillSongEdit = null; // refreshes the "Edit song" form for the current track (createUI)
  const sourceResults = new Map(); // track uri -> lyrics from each source that found it
  const preloadPromises = new Map(); // uri -> in-flight fetchLyricsForTrack promise
  let currentLyrics = null; // { type: 'syllable' | 'line' | 'static', lines: [...] }
  let isLoading = false;
  let lastError = null;
  let rafId = null;
  let userScrolling = false;
  let userScrollTimeout = null;
  let lastActiveLineIndex = -1;
  let lastSpotifyProgress = 0;
  let lastSpotifyPerfTime = 0;
  let lyricsRequestId = 0;
  let lastSyncProgressMs = null;

  // Syllables joined into whole words (isPartOfWord chains), timed first start to last end.
  function mergeSyllables(words) {
    const out = [];
    let joinNext = false;
    for (const w of words) {
      const prev = out[out.length - 1];
      if (joinNext && prev) {
        prev.text += w.text;
        prev.endTimeMs = Math.max(prev.endTimeMs ?? 0, w.endTimeMs ?? w.startTimeMs);
      } else {
        out.push({ text: w.text, startTimeMs: w.startTimeMs, endTimeMs: w.endTimeMs });
      }
      joinNext = Boolean(w.isPartOfWord);
      out[out.length - 1].isPartOfWord = false;
    }
    return out;
  }

  // The words actually shown: merged per whole word when that setting is on (cached per line part).
  const shownWords = (part) =>
    (S("mergeSyllables") ? (part._merged ??= mergeSyllables(part.words || [])) : part.words) || [];

  // A line's lead words plus its background-vocal words (if any).
  const allWords = (line) =>
    line.bg?.words?.length ? [...shownWords(line), ...shownWords(line.bg)] : shownWords(line);

  // Background-vocal rows rendered for the current lyrics: { el, startTimeMs, endTimeMs, open }.
  let bgRows = [];
  // Instrumental-break dot rows: { el, dots, startTimeMs, endTimeMs, open }.
  let gapRows = [];
  const smoothstep = (x) => x * x * (3 - 2 * x);

  // Player control icons (inline SVG, inherit the button's text colour).
  const ctrlSvg = (d) =>
    `<svg viewBox="0 0 16 16" width="16" height="16" fill="currentColor" aria-hidden="true"><path d="${d}"/></svg>`;
  const CTRL_ICONS = {
    prev: ctrlSvg("M3 2.5h1.8v11H3zM13.5 2.8v10.4a.6.6 0 0 1-.92.5L5.6 8.5a.6.6 0 0 1 0-1l6.98-5.2a.6.6 0 0 1 .92.5z"),
    next: ctrlSvg("M11.2 2.5H13v11h-1.8zM2.5 2.8v10.4a.6.6 0 0 0 .92.5L10.4 8.5a.6.6 0 0 0 0-1L3.42 2.3a.6.6 0 0 0-.92.5z"),
    play: ctrlSvg("M4.5 2.6v10.8a.7.7 0 0 0 1.06.6l8.7-5.4a.7.7 0 0 0 0-1.2L5.56 2a.7.7 0 0 0-1.06.6z"),
    pause: ctrlSvg("M4 2.5a.5.5 0 0 1 .5-.5h2a.5.5 0 0 1 .5.5v11a.5.5 0 0 1-.5.5h-2a.5.5 0 0 1-.5-.5zM9 2.5a.5.5 0 0 1 .5-.5h2a.5.5 0 0 1 .5.5v11a.5.5 0 0 1-.5.5h-2a.5.5 0 0 1-.5-.5z"),
  };

  // Wipe position for fill f in [0,1] on the 300% soft-edge gradient: the soft band
  // (width = "Wipe edge softness") travels from just left of the text (fully dim) to just
  // right of it (fully white). Visible window at position p is [2p/3, 2p/3 + 1/3].
  function wipePos(f) {
    const b = S("wipeSoftness") / 100;
    const p0 = 0.755 + 0.75 * b;
    const p1 = 0.245 - 0.75 * b;
    return `${(p0 + (p1 - p0) * f) * 100}% 0`;
  }

  // Keyframe times (ms) for "rise, hold, settle" animations: dense where motion happens
  // (0..riseEnd and fallStart..total), sparse across the hold. Sorted, unique, ends at total.
  function holdOffsets(riseEnd, fallStart, total) {
    const span = (a, b, n) => Array.from({ length: n }, (_, i) => a + ((b - a) * i) / n);
    // Clamp: float error (e.g. letterDur - riseLen = -1e-13) must never push a time past
    // total, or animate() throws "Offsets must be ... in the range [0,1]" and kills the sync loop.
    fallStart = Math.min(Math.max(fallStart, 0), total);
    const riseTo = Math.min(riseEnd, fallStart);
    return [...span(0, riseTo, 16), ...span(riseTo, fallStart, 4), ...span(fallStart, total, 12), total]
      .filter((x, i, a) => i === 0 || x > a[i - 1]);
  }

  // Latest known end of a line (line, backing vocals or last word); null if unknown.
  function lineEndMs(line) {
    const ends = [line.endTimeMs, line.bg?.endTimeMs, ...(line.words || []).map((w) => w.endTimeMs)]
      .filter((n) => typeof n === "number" && !Number.isNaN(n));
    return ends.length ? Math.max(...ends) : null;
  }

  const isBlankLine = (line) => !line.words?.length && !String(line.text || "").replace(/[♪\s]/g, "");

  function createGapRow(startTimeMs, endTimeMs) {
    const el = document.createElement("div");
    el.className = "ul-gap";
    const dots = Array.from({ length: S("dotsCount") }, () => el.appendChild(Object.assign(document.createElement("span"), { className: "ul-gap-dot" })));
    gapRows.push({ el, dots, startTimeMs, endTimeMs, open: false });
    return el;
  }

  // Loudness waveform of the current track, from Spotify's audio analysis (~0.1-0.5 s
  // segments, each with start loudness, peak loudness and peak time, in dB).
  // { uri, starts: ms[], segs: [{ start, peakAt, lStart, lMax }], floor, ceil } or null.
  let audioEnvelope = null;
  let audioEnvelopeUri = null;

  async function loadAudioEnvelope(uri) {
    if (!uri || uri === audioEnvelopeUri) return;
    audioEnvelopeUri = uri;
    audioEnvelope = null;
    try {
      const data = await Spicetify.getAudioData?.(uri);
      const raw = data?.segments;
      if (!Array.isArray(raw) || !raw.length || audioEnvelopeUri !== uri) return;
      const segs = raw.map((s) => ({
        start: s.start * 1000,
        peakAt: (s.start + (s.loudness_max_time || 0)) * 1000,
        lStart: s.loudness_start,
        lMax: s.loudness_max,
      }));
      // Normalise between the 10th-percentile and the loudest peak so quiet tracks still pulse.
      const peaks = segs.map((s) => s.lMax).sort((a, b) => a - b);
      audioEnvelope = {
        uri,
        segs,
        floor: peaks[Math.floor(peaks.length * 0.1)],
        ceil: peaks[peaks.length - 1],
      };
    } catch (_) {
      // No analysis (offline, local file, or Spotify refused): dots fall back to a gentle breathe.
    }
  }

  // 0..1 loudness at ms: rises to each segment's peak, then decays toward the next segment's start.
  function loudnessAt(ms) {
    // UBAR: live loudness of the system output (Spotify's per-track analysis is not available there).
    if (typeof window.__ubarLoudness === "number") return window.__ubarLoudness;
    const env = audioEnvelope;
    if (!env) return null;
    const { segs } = env;
    let lo = 0, hi = segs.length - 1;
    while (lo < hi) {
      const mid = (lo + hi + 1) >> 1;
      if (segs[mid].start <= ms) lo = mid; else hi = mid - 1;
    }
    const s = segs[lo];
    const next = segs[lo + 1];
    let db;
    if (ms < s.peakAt) {
      db = s.lStart + (s.lMax - s.lStart) * Math.max(0, (ms - s.start) / Math.max(1, s.peakAt - s.start));
    } else {
      const endDb = next ? next.lStart : s.lMax;
      const endAt = next ? next.start : s.peakAt + 1;
      db = s.lMax + (endDb - s.lMax) * Math.min(1, (ms - s.peakAt) / Math.max(1, endAt - s.peakAt));
    }
    const n = (db - env.floor) / Math.max(1, env.ceil - env.floor);
    return Math.min(1, Math.max(0, n));
  }

  function updateGapRows(progressMs) {
    const beat = audioEnvelope?.uri === currentTrackUri ? loudnessAt(progressMs) : null;
    const sensitivity = getBeatSensitivity() / 100;
    const unlitA = S("dotUnlitA");
    const unlitScale = S("dotUnlitScale");
    const litGrow = S("dotLitGrow");
    for (const row of gapRows) {
      // Tuck away just before the next line starts.
      const open = progressMs >= row.startTimeMs && progressMs < row.endTimeMs - 250;
      if (open !== row.open) {
        row.open = open;
        row.el.classList.toggle("open", open);
      }
      if (!open) continue;
      const frac = (progressMs - row.startTimeMs) / (row.endTimeMs - row.startTimeMs);
      // Pulse with the music's loudness (squared so beats punch more than pads); without
      // analysis, a gentle breathe. Eased per frame so it swells instead of flickering.
      const target = beat === null
        ? 1 + S("dotsBreatheAmt") * Math.sin(progressMs / S("dotsBreatheSpeed"))
        : 1 + S("dotsPulseMax") * sensitivity * beat * beat;
      row.pulse = (row.pulse ?? target) + (target - (row.pulse ?? target)) * S("dotsPulseSmooth");
      row.dots.forEach((dot, i) => {
        const lit = Math.min(1, Math.max(0, frac * row.dots.length - i)); // dots fill one after another
        dot.style.opacity = String(unlitA + (1 - unlitA) * lit);
        dot.style.transform = `scale(${(unlitScale + litGrow * lit) * row.pulse})`;
      });
    }
  }

  // Background brightens with the beat by fading the vignette (opacity only: composited,
  // no repaint). Never touch the blurred art: transforming it forces a 70px re-blur every
  // frame. Driven by the Beat slider; fades out when paused.
  let beatLevel = 0;
  let vignetteEl = null;
  let lastVignetteOpacity = "";
  function updateBeatReaction(progressMs) {
    vignetteEl ??= overlayEl?.querySelector(".ul-bg-vignette");
    if (!vignetteEl) return;
    const beat = S("beatBg") && audioEnvelope?.uri === currentTrackUri && isTrackPlaying() ? loudnessAt(progressMs) : null;
    const target = beat === null ? 0 : (getBeatSensitivity() / 100) * beat * beat;
    beatLevel += (target - beatLevel) * 0.25;
    const opacity = (1 - S("beatBgStrength") * beatLevel).toFixed(2);
    if (opacity !== lastVignetteOpacity) {
      lastVignetteOpacity = opacity; // skip style writes when nothing visible changed
      vignetteEl.style.opacity = opacity;
    }
  }

  function isTrackPlaying() {
    return Spicetify.Player.data?.isPaused === false;
  }

  function setLyricsAnimationsPlaying(playing) {
    if (!currentLyrics?.lines) return;

    for (const line of currentLyrics.lines) {
      for (const word of allWords(line)) {
        // Unscheduled words stay idle; pausing them would pin their first keyframe.
        if (!word._played) continue;
        if (playing) {
          const resumeIfUnfinished = (anim) => {
            // idle = cancelled after its line went past; play() would restart it from frame 0
            if (!anim || anim.playState === "idle") return;
            const endTime = anim.effect?.getComputedTiming?.().endTime;
            const currentTime = Number(anim.currentTime ?? 0);
            if (Number.isFinite(endTime) && currentTime >= endTime) return;
            anim.play();
          };
          resumeIfUnfinished(word._colorAnim);
          word._anims?.forEach(resumeIfUnfinished);
        } else {
          // Skip idle (cancelled) ones: pause() would pin their first keyframe over the .sung state.
          const pauseIfLive = (anim) => anim && anim.playState !== "idle" && anim.pause();
          pauseIfLive(word._colorAnim);
          word._anims?.forEach(pauseIfLive);
        }
      }
    }
  }

  function getSmoothProgressMs() {
    const raw = Spicetify.Player.getProgress();
    const now = performance.now();
    if (!isTrackPlaying()) {
      lastSpotifyProgress = raw;
      lastSpotifyPerfTime = now;
      return raw + getTimingOffsetMs() + songOffsetMs;
    }
    const estimated = lastSpotifyProgress + (now - lastSpotifyPerfTime);
    if (Math.abs(raw - estimated) > S("resyncMs") || lastSpotifyPerfTime === 0) {
      lastSpotifyProgress = raw;
      lastSpotifyPerfTime = now;
      return raw + getTimingOffsetMs() + songOffsetMs;
    }
    return estimated + getTimingOffsetMs() + songOffsetMs;
  }

  // ============================================================================
  // SETTINGS
  // ============================================================================
  // Every setting is a leaf of SETTINGS_TREE and takes effect in one or more ways:
  //   vars(v)  -> CSS custom properties on the overlay ("" removes it, so the CSS fallback = default)
  //   cls      -> class toggled on the overlay (clsWhen(v) decides; default: truthy)
  //   effect   -> "render" (rebuild lyric DOM), "reload" (refetch lyrics), "potatoes"
  //   live     -> read with S(id) where the value is used
  // Defaults match the extension's built-in behaviour, so an empty store changes nothing.
  const SETTINGS_STORAGE_KEY = "upgraded-lyrics:SETTINGS";
  let settingsValues = {};
  try {
    const saved = JSON.parse(localStorage.getItem(SETTINGS_STORAGE_KEY) || "{}");
    if (saved && typeof saved === "object" && !Array.isArray(saved)) settingsValues = saved;
  } catch (_) {
    // corrupt store: start from defaults
  }

  const SETTINGS_TREE = (() => {
    const range = (id, label, def, min, max, step, o = {}) => ({ id, type: "range", label, default: def, min, max, step, ...o });
    const toggle = (id, label, def, o = {}) => ({ id, type: "toggle", label, default: def, ...o });
    const select = (id, label, def, options, o = {}) => ({ id, type: "select", label, default: def, options, ...o });
    const color = (id, label, def, o = {}) => ({ id, type: "color", label, default: def, ...o });
    const text = (id, label, def, o = {}) => ({ id, type: "text", label, default: def, ...o });
    const section = (title, desc, children, o = {}) => ({ title, desc, children, ...o });
    const cssVar = (name, unit = "") => (v) => ({ [name]: `${v}${unit}` });
    const hide = (cls) => ({ cls, clsWhen: (v) => !v }); // "Show X" toggles: class hides X when off
    const fmtMs = (v) => `${v} ms`;
    const fmtSec = (v) => `${v} s`;
    const fmtPx = (v) => `${v} px`;
    const fmtPct = (v) => `${Math.round(v * 100)}%`;
    const fmtX = (v) => `${v}×`;
    const ALIGN = [["left", "Left"], ["center", "Centre"], ["right", "Right"]];
    const render = { effect: "render" };

    return section("Settings", "", [
      section("Quick settings", "Timing, beat, source and the other settings you change most.", [], { custom: "quick" }),
      section("Appearance", "How lyrics, background and panels look.", [
        section("Lyrics", "Text and line styling.", [
          section("Text", "Font and spacing of every lyric line.", [
            range("fontSize", "Font size", 0, 0, 80, 1, {
              fmt: (v) => (v ? `${v} px` : "Auto"), desc: "Auto scales with the window.",
              vars: (v) => ({ "--ul-font-size": v ? `${v}px` : "" }),
            }),
            select("fontFamily", "Font", "", [
              ["", "Spotify (default)"],
              ["'Inter', system-ui, sans-serif", "Inter"],
              ["'Segoe UI Variable Display', 'Segoe UI', sans-serif", "Segoe UI"],
              ["system-ui, sans-serif", "System"],
              ["Georgia, 'Times New Roman', serif", "Serif"],
              ["'Cascadia Code', Consolas, monospace", "Monospace"],
              ["'Comic Sans MS', 'Comic Neue', cursive", "Comic"],
            ], { vars: (v) => ({ "--ul-font-family": v }) }),
            select("fontWeight", "Weight", "650", [
              ["400", "Regular"], ["500", "Medium"], ["650", "Semibold"], ["700", "Bold"], ["800", "Extra bold"], ["900", "Black"],
            ], { vars: cssVar("--ul-font-weight") }),
            select("textTransform", "Letter case", "none", [
              ["none", "As written"], ["uppercase", "UPPERCASE"], ["lowercase", "lowercase"], ["capitalize", "Title Case"],
            ], { vars: cssVar("--ul-text-transform") }),
            range("letterSpacing", "Letter spacing", -0.02, -0.08, 0.2, 0.01, { fmt: (v) => `${v} em`, vars: cssVar("--ul-letter-spacing", "em") }),
            range("lineHeight", "Line height", 1.32, 0.9, 2.2, 0.02, { fmt: fmtX, vars: cssVar("--ul-line-height") }),
            range("lineGap", "Space between lines", 22, 0, 80, 1, { fmt: fmtPx, vars: cssVar("--ul-line-gap", "px") }),
            select("align", "Alignment", "left", ALIGN, { vars: cssVar("--ul-align") }),
          ]),
          section("Line states", "Upcoming, active and past lines.", [
            range("animSpeed", "Transition speed", 1, 0.2, 3, 0.1, {
              fmt: fmtX, desc: "Multiplies how long line changes take. Higher is slower.", vars: cssVar("--ul-anim-speed"),
            }),
            section("Upcoming lines", "Lines not sung yet.", [
              range("upcomingOpacity", "Brightness", 0.34, 0.05, 1, 0.01, { fmt: fmtPct, vars: cssVar("--ul-upcoming-a") }),
              range("upcomingScale", "Size", 0.97, 0.8, 1.1, 0.01, { fmt: fmtX, vars: cssVar("--ul-upcoming-scale") }),
              range("upcomingOffset", "Vertical offset", 6, -20, 20, 1, { fmt: fmtPx, vars: cssVar("--ul-upcoming-y", "px") }),
            ]),
            section("Active line", "The line being sung.", [
              range("activeScale", "Size", 1.03, 0.9, 1.3, 0.01, { fmt: fmtX, vars: cssVar("--ul-active-scale") }),
              range("revealDur", "Reveal animation", 0.5, 0, 2, 0.05, { fmt: fmtSec, vars: cssVar("--ul-reveal-dur", "s") }),
              section("Glow", "Light around the active line.", [
                toggle("activeGlow", "Glow", true, { vars: (v) => ({ "--ul-active-glow": v ? "" : "none" }) }),
                section("White core", "Tight glow close to the letters.", [
                  range("activeCoreR", "Size", 10, 0, 40, 1, { fmt: fmtPx, vars: cssVar("--ul-al-core-r", "px") }),
                  range("activeCoreA", "Strength", 0.16, 0, 1, 0.01, { fmt: fmtPct, vars: cssVar("--ul-al-core-a") }),
                ]),
                section("Coloured halo", "Wide tinted glow.", [
                  range("activeHaloR", "Size", 24, 0, 80, 1, { fmt: fmtPx, vars: cssVar("--ul-al-halo-r", "px") }),
                  range("activeHaloA", "Strength", 0.12, 0, 1, 0.01, { fmt: fmtPct, vars: cssVar("--ul-al-halo-a") }),
                  section("Halo colour", "Tint of the halo.", [
                    toggle("activeHaloMatch", "Match current word glow colour", false, {
                      vars: (v) => ({ "--ul-al-halo": v ? "var(--ul-glow-color, #1db954)" : "var(--ul-al-halo-color, #1db954)" }),
                    }),
                    color("activeHaloColor", "Colour", "#1db954", { vars: cssVar("--ul-al-halo-color") }),
                  ]),
                ]),
              ]),
            ]),
            section("Past lines", "Lines already sung.", [
              range("pastOpacity", "Brightness", 0.45, 0.05, 1, 0.01, { fmt: fmtPct, vars: cssVar("--ul-past-a") }),
              range("pastScale", "Size", 0.98, 0.8, 1.1, 0.01, { fmt: fmtX, vars: cssVar("--ul-past-scale") }),
              range("pastOffset", "Vertical offset", -4, -20, 20, 1, { fmt: fmtPx, vars: cssVar("--ul-past-y", "px") }),
            ]),
            section("Hover and focus", "Mouse-over and depth effects.", [
              range("hoverOpacity", "Brightness on hover", 0.7, 0.05, 1, 0.01, { fmt: fmtPct, vars: cssVar("--ul-hover-a") }),
              range("blurLines", "Blur non-active lines", 0, 0, 6, 0.5, {
                fmt: (v) => (v ? `${v} px` : "Off"), desc: "Costs performance on slower machines.",
                vars: cssVar("--ul-line-blur", "px"), cls: "ul-blur-lines", clsWhen: (v) => v > 0,
              }),
            ]),
          ]),
          section("Words", "Word-by-word (syllable) lyrics.", [
            toggle("mergeSyllables", "Merge syllables into whole words", false, {
              desc: "Each word fills and lifts as one piece instead of syllable by syllable. Held-word effects use the whole word's length.",
              ...render,
            }),
            range("wordLift", "Lift while sung", 3.69, 0, 12, 0.01, { fmt: fmtPx, ...render }),
            range("wordSettleMs", "Lift and settle time", 180, 20, 800, 10, { fmt: fmtMs, ...render }),
            range("singingScale", "Current word size", 1.03, 0.9, 1.3, 0.01, { fmt: fmtX, vars: cssVar("--ul-singing-scale") }),
            section("Highlight", "The colour wipe across each word.", [
              color("sungColor", "Sung colour", "#ffffff", { vars: cssVar("--ul-sung-color") }),
              range("unsungOpacity", "Unsung brightness", 0.35, 0, 1, 0.01, { fmt: fmtPct, vars: cssVar("--ul-unsung-a") }),
              range("currentOpacity", "Current word unsung brightness", 0.55, 0, 1, 0.01, { fmt: fmtPct, vars: cssVar("--ul-current-a") }),
              range("wipeSoftness", "Wipe edge softness", 16, 0, 30, 1, {
                fmt: (v) => (v ? `${v}%` : "Hard"), ...render,
                vars: (v) => ({ "--ul-stop-a": `${50 - v / 2}%`, "--ul-stop-b": `${50 + v / 2}%` }),
              }),
              section("Current word glow", "Glow around the word being sung.", [
                toggle("wordGlow", "Glow", true, hide("ul-no-word-glow")),
                color("glowColor", "Colour", "#1db954", { vars: cssVar("--ul-glow-color") }),
                range("glowStrength", "Strength", 1, 0, 2, 0.05, { fmt: fmtPct, vars: cssVar("--ul-glow-a") }),
                range("glowRadius", "Size", 10, 2, 30, 1, { fmt: fmtPx, vars: cssVar("--ul-glow-r", "px") }),
              ]),
            ]),
            section("Held words", "Long notes get a letter-by-letter wave.", [
              toggle("letterWave", "Letter wave on held words", true, render),
              range("heldMinMs", "Counts as held from", 900, 300, 3000, 50, { fmt: fmtMs, ...render }),
              toggle("titleDance", "Song title dances when sung", true, render),
              section("Letter wave", "Shape of the wave.", [
                range("waveHeight", "Height", 3.69, 0, 15, 0.01, { fmt: fmtPx, ...render }),
                range("waveSpread", "Letters up at once", 4, 1, 10, 1, { ...render }),
                section("Letter glow", "Glow on lit letters.", [
                  toggle("letterGlow", "Glow", true, render),
                  section("Resting glow", "Glow once a letter is lit.", [
                    range("letterGlowRestR", "Size", 5, 0, 20, 1, { fmt: fmtPx, ...render }),
                    range("letterGlowRestA", "Strength", 0.2, 0, 1, 0.01, { fmt: fmtPct, ...render }),
                  ]),
                  section("Peak glow", "Extra glow at the top of the wave.", [
                    range("letterGlowPeakR", "Extra size", 4, 0, 20, 1, { fmt: fmtPx, ...render }),
                    range("letterGlowPeakA", "Extra strength", 0.35, 0, 1, 0.01, { fmt: fmtPct, ...render }),
                  ]),
                ]),
              ]),
            ]),
          ]),
          section("Background vocals", "Backing lines that pop out of the main line.", [
            toggle("bgVocals", "Show background vocals", true, render),
            range("bgvSize", "Size", 0.62, 0.3, 1, 0.01, { fmt: fmtX, vars: cssVar("--ul-bgv-size", "em") }),
            range("bgLeadMs", "Appear early by", 250, 0, 2000, 50, { fmt: fmtMs }),
            range("bgLingerMs", "Stay after by", 300, 0, 3000, 50, { fmt: fmtMs }),
          ]),
          section("Duets", "Lines from different singers.", [
            toggle("duetAlign", "Place singers apart", true, hide("ul-no-duet")),
            select("singer2Align", "Second singer", "right", ALIGN, { vars: cssVar("--ul-singer2-align") }),
            select("singer3Align", "Third singer", "center", ALIGN, { vars: cssVar("--ul-singer3-align") }),
          ]),
        ]),
        section("Instrumental breaks", "The dots shown while nobody sings.", [
          toggle("dotsOn", "Show dots", true, render),
          range("dotsMinGapSec", "Shortest break", 5, 2, 30, 0.5, { fmt: fmtSec, ...render }),
          range("dotsCount", "Number of dots", 3, 1, 8, 1, render),
          section("Dot style", "Look of each dot.", [
            range("dotSize", "Size", 0.32, 0.1, 1, 0.01, { fmt: (v) => `${v} em`, vars: cssVar("--ul-dot-size", "em") }),
            color("dotColor", "Colour", "#ffffff", { vars: cssVar("--ul-dot-color") }),
            section("Shape", "Round to square.", [
              range("dotRadius", "Roundness", 50, 0, 50, 1, { fmt: (v) => (v >= 50 ? "Circle" : v ? `${v * 2}%` : "Square"), vars: cssVar("--ul-dot-radius", "%") }),
              section("Spacing", "Room between dots.", [
                range("dotGap", "Gap", 0.35, 0, 2, 0.05, { fmt: (v) => `${v} em`, vars: cssVar("--ul-dot-gap", "em") }),
                section("Lit dots", "How dots fill as the break plays.", [
                  range("dotUnlitA", "Unlit brightness", 0.35, 0, 1, 0.01, { fmt: fmtPct }),
                  range("dotUnlitScale", "Unlit size", 0.85, 0.2, 1.5, 0.05, { fmt: fmtX }),
                  range("dotLitGrow", "Growth when lit", 0.25, 0, 1.5, 0.05, { fmt: fmtX }),
                  section("Lit glow", "Glow around the dots.", [
                    range("dotGlowR", "Size", 0, 0, 30, 1, { fmt: (v) => (v ? `${v} px` : "Off"), vars: cssVar("--ul-dot-glow-r", "px") }),
                    range("dotGlowA", "Strength", 0.6, 0, 1, 0.05, { fmt: fmtPct, vars: cssVar("--ul-dot-glow-a") }),
                  ]),
                ]),
              ]),
            ]),
          ]),
          section("Beat pulse", "Dots grow with the music.", [
            range("beatSensitivity", "Sensitivity", 60, 0, 100, 5, {
              fmt: (v) => `${v}%`, desc: "Also used by the background beat reaction.",
              get: () => getBeatSensitivity(),
              set: (v) => localStorage.setItem(STORAGE_KEYS.BEAT_SENSITIVITY, String(v)),
              onChange: () => syncHeaderSliders?.(),
            }),
            range("dotsPulseMax", "Biggest growth", 0.9, 0, 2, 0.05, { fmt: fmtPct }),
            range("dotsPulseSmooth", "Response speed", 0.35, 0.05, 1, 0.05, { fmt: fmtPct }),
            section("Without audio analysis", "When Spotify gives no loudness data.", [
              range("dotsBreatheAmt", "Breathing amount", 0.08, 0, 0.3, 0.01, { fmt: (v) => (v ? fmtPct(v) : "Off") }),
              range("dotsBreatheSpeed", "Breathing speed", 350, 100, 1500, 50, { fmt: (v) => `${v} ms`, desc: "Higher is slower." }),
            ]),
          ]),
        ]),
        section("Background", "Behind the lyrics.", [
          color("bgColor", "Base colour", "#0b0b0f", { vars: cssVar("--ul-bg-color") }),
          range("overlayFade", "Open and close fade", 0.25, 0, 1.5, 0.05, { fmt: fmtSec, vars: cssVar("--ul-fade", "s") }),
          section("Album art", "Blurred cover behind everything.", [
            toggle("showArt", "Show album art", true, hide("ul-hide-art")),
            range("bgZoom", "Zoom", 1.15, 1, 2, 0.05, { fmt: fmtX, vars: cssVar("--ul-bg-zoom") }),
            section("Filters", "Blur and colour of the art.", [
              range("bgBlur", "Blur", 70, 0, 150, 5, { fmt: fmtPx, desc: "Less blur can be slower to draw.", vars: cssVar("--ul-bg-blur", "px") }),
              section("Colour", "Brightness and saturation.", [
                range("bgBright", "Brightness", 0.45, 0.05, 1.5, 0.05, { fmt: fmtPct, vars: cssVar("--ul-bg-bright") }),
                range("bgSat", "Saturation", 1.8, 0, 3, 0.1, { fmt: fmtX, vars: cssVar("--ul-bg-sat") }),
                section("Hue and tone", "Shift or drain the colours.", [
                  range("bgHue", "Hue shift", 0, -180, 180, 5, { fmt: (v) => `${v}°`, vars: cssVar("--ul-bg-hue", "deg") }),
                  range("bgGray", "Greyscale", 0, 0, 1, 0.05, { fmt: fmtPct, vars: cssVar("--ul-bg-gray") }),
                  section("Contrast", "Punch of the art.", [
                    range("bgContrast", "Contrast", 1, 0.2, 3, 0.05, { fmt: fmtX, vars: cssVar("--ul-bg-contrast") }),
                  ]),
                ]),
              ]),
            ]),
          ]),
          section("Vignette", "Darkening for contrast.", [
            range("vigEdge", "Edge darkness", 0.55, 0, 1, 0.01, { fmt: fmtPct, vars: cssVar("--ul-vig-edge") }),
            range("vigWash", "Overall darkening", 1, 0, 3, 0.05, { fmt: fmtX, vars: cssVar("--ul-wash") }),
            range("vigX", "Light spot position", 30, 0, 100, 1, { fmt: (v) => `${v}% from left`, vars: cssVar("--ul-vig-x", "%") }),
          ]),
          section("Beat reaction", "Background lightens on loud hits.", [
            toggle("beatBg", "React to the beat", true),
            range("beatBgStrength", "Strength", 0.3, 0, 1, 0.05, { fmt: fmtPct }),
          ]),
        ]),
        section("Layout", "Panels and spacing.", [
          range("panelGap", "Gap between panel and lyrics", 48, 0, 160, 4, { fmt: fmtPx, vars: cssVar("--ul-main-gap", "px") }),
          range("lyricsHeight", "Lyrics area height", 78, 40, 100, 1, { fmt: (v) => `${v}% of window`, vars: cssVar("--ul-lyrics-h", "vh") }),
          section("Track panel", "Cover, title and controls on the left.", [
            toggle("showPanel", "Show track panel", true, { ...hide("ul-hide-panel"), onChange: () => placePanelActions() }),
            range("panelWidth", "Panel width", 380, 260, 640, 10, { fmt: fmtPx, vars: cssVar("--ul-panel-w", "px") }),
            section("Cover", "Album cover.", [
              toggle("showCover", "Show cover", true, hide("ul-hide-cover")),
              range("coverSize", "Size", 340, 80, 640, 10, { fmt: fmtPx, vars: cssVar("--ul-cover-size", "px") }),
              section("Shape", "Corners.", [
                range("coverRadius", "Corner rounding", 16, 0, 60, 1, { fmt: fmtPx, vars: cssVar("--ul-cover-radius", "px") }),
                section("Shadow", "Drop shadow under the cover.", [
                  toggle("coverShadow", "Shadow", true, { vars: (v) => ({ "--ul-cover-shadow": v ? "" : "none" }) }),
                  range("coverShadowBlur", "Softness", 60, 0, 150, 2, { fmt: fmtPx, vars: cssVar("--ul-cover-shadow-blur", "px") }),
                  range("coverShadowA", "Darkness", 0.55, 0, 1, 0.05, { fmt: fmtPct, vars: cssVar("--ul-cover-shadow-a") }),
                  section("Shadow offset", "Where the shadow falls.", [
                    range("coverShadowY", "Drop distance", 24, -40, 80, 1, { fmt: fmtPx, vars: cssVar("--ul-cover-shadow-y", "px") }),
                  ]),
                ]),
              ]),
            ]),
            section("Track info", "Title and artist.", [
              toggle("showMeta", "Show title and artist", true, hide("ul-hide-meta")),
              range("titleSize", "Title size", 26, 12, 60, 1, { fmt: fmtPx, vars: cssVar("--ul-title-size", "px") }),
            ]),
            section("Controls", "Buttons and sliders.", [
              toggle("showControls", "Show play controls", true, hide("ul-hide-controls")),
              toggle("showSliders", "Show Sync and Beat sliders", true, hide("ul-hide-sliders")),
            ]),
          ]),
          section("Top bar", "Title strip at the top.", [
            toggle("showBrand", "Show name", true, hide("ul-hide-brand")),
            toggle("showBadge", "Show source badge", true, hide("ul-hide-badge")),
          ]),
        ]),
      ]),
      section("Behaviour", "Timing, scrolling and input.", [
        section("Window", "Spotify's own window.", [
          toggle("hideWindowButtons", "Hide minimise, maximise and close while lyrics are open", true, {
            onChange: () => isOpen && setWindowButtons(!S("hideWindowButtons")),
          }),
        ]),
        section("Sync", "Lyric timing.", [
          range("timingOffset", "Timing offset", 250, -1500, 1500, 50, {
            fmt: (v) => `${v >= 0 ? "+" : ""}${v} ms`, desc: "Positive shows lyrics earlier.",
            get: () => getTimingOffsetMs(),
            set: (v) => localStorage.setItem(STORAGE_KEYS.TIMING_OFFSET, String(v)),
            onChange: () => {
              resetWordAnimations(); // reschedule with the new offset
              syncHeaderSliders?.();
            },
          }),
          range("resyncMs", "Resync with Spotify after drift of", 350, 50, 2000, 50, { fmt: fmtMs }),
        ]),
        section("Scrolling", "Following the active line.", [
          toggle("autoScroll", "Follow the active line", true),
          toggle("smoothScroll", "Smooth scrolling", true),
          range("scrollPos", "Active line position", 50, 10, 90, 1, { fmt: (v) => `${v}% from top` }),
          range("manualPauseSec", "Pause following after I scroll", 3, 0, 20, 0.5, { fmt: fmtSec }),
        ]),
        section("Mouse and keyboard", "Clicks, keys and the cursor.", [
          section("Mouse", "Clicks and the cursor.", [
            toggle("clickSeek", "Click a line to jump to it", true, hide("ul-no-seek")),
            toggle("hideCursor", "Hide idle mouse cursor", false),
            range("hideCursorSec", "Hide cursor after", 2, 0.5, 10, 0.5, { fmt: fmtSec }),
          ]),
          section("Keyboard", "Keys while lyrics are open.", [
            toggle("escCloses", "Escape closes lyrics", true),
            section("Shortcuts", "Extra keys. Off by default so they can't clash with Spotify's own.", [
              toggle("kbShortcuts", "Enable shortcuts", false),
              section("Playback keys", "Control the song.", [
                toggle("kbSpace", "Space plays and pauses", true),
                section("Seeking", "Left and right arrows.", [
                  toggle("kbArrows", "Arrows seek", true),
                  range("kbSeekStep", "Jump", 5, 1, 60, 1, { fmt: fmtSec }),
                  section("Fine seeking", "Shift + arrows.", [
                    range("kbFineStep", "Jump", 1, 0.5, 10, 0.5, { fmt: fmtSec }),
                  ]),
                ]),
              ]),
              section("Timing keys", "[ and ] nudge the sync offset.", [
                toggle("kbNudge", "[ and ] nudge timing", true),
                range("kbNudgeStep", "Nudge by", 50, 10, 500, 10, { fmt: fmtMs }),
              ]),
            ]),
          ]),
        ]),
        section("Lyrics processing", "Cleaning lyrics before they show.", [
          toggle("removeChinese", "Remove Chinese lines", true, {
            effect: "reload", desc: "If every line is Chinese, that source is skipped. Lines with Japanese kana are kept.",
          }),
          section("Credits", "Song credits at the top of lyrics.", [
            toggle("stripCredits", "Remove credits at the top", true, { effect: "reload", desc: "Lyrics by, Composed by, and similar lines." }),
            section("Detection", "What counts as a credit.", [
              range("creditScanLines", "Lines checked from the top", 20, 1, 60, 1, { effect: "reload" }),
              section("Header line", "\"Song - Artist\" lines.", [
                toggle("creditTitleLine", "Remove song title header", true, { effect: "reload" }),
                section("Notices", "Platform copyright notices.", [
                  toggle("creditNotices", "Remove copyright notices", true, { effect: "reload" }),
                ]),
              ]),
            ]),
          ]),
        ]),
      ]),
      section("Lyrics sources", "Where lyrics come from.", [
        section("Providers", "Turned-off sources are skipped. Better sync always wins.", [
          toggle("src_unison", "Unison (community)", true, { effect: "reload" }),
          toggle("src_spicy", "Spicy Lyrics", true, { effect: "reload" }),
          toggle("src_qq", "QQ Music (word sync)", true, { effect: "reload" }),
          toggle("src_kugou", "KuGou (word sync)", true, { effect: "reload" }),
          toggle("src_kuwo", "Kuwo", true, { effect: "reload" }),
          toggle("src_blttml", "Better Lyrics TTML", true, { effect: "reload" }),
          toggle("src_blqq", "Better Lyrics QQ", true, { effect: "reload" }),
          toggle("src_blkugou", "Better Lyrics KuGou", true, { effect: "reload" }),
          toggle("src_amlllrclib", "AMLL LRCLIB mirror", true, { effect: "reload" }),
          toggle("src_lrccx", "lrc.cx", true, { effect: "reload" }),
          toggle("src_csharp", "Local server (only if you run it)", false, { effect: "reload", desc: "Every source it used is now built in." }),
          toggle("src_lrclib", "LRCLIB", true, { effect: "reload" }),
          toggle("src_ovh", "lyrics.ovh (unsynced)", true, { effect: "reload" }),
          section("Choosing", "Which result is shown.", [
            toggle("progressive", "Show the first result, then upgrade", true, { desc: "Off: wait for every source, show only the best." }),
            section("Waiting", "Slow sources.", [
              range("providerTimeoutSec", "Give up on a source after", 0, 0, 30, 1, { fmt: (v) => (v ? `${v} s` : "Never") }),
              section("Preloading", "Fetch the next song early.", [
                toggle("preload", "Preload the next song's lyrics", true),
                section("Preload timing", "When preloading starts.", [
                  range("preloadDelayMs", "After a song change", 500, 0, 10000, 100, { fmt: fmtMs }),
                  section("At startup", "First preload after Spotify starts.", [
                    range("preloadStartupMs", "After startup", 1000, 0, 20000, 250, { fmt: fmtMs, desc: "Takes effect next time Spotify starts." }),
                  ]),
                ]),
              ]),
            ]),
          ]),
        ]),
        section("Spicy Lyrics API", "Key and server address.", [
          text("apiKey", "SPICY_LYRICS_API_KEY", "", {
            secret: true, keepOnReset: true, noExport: true, effect: "reload",
            get: () => getApiKey(),
            set: (v) => (v.trim() ? localStorage.setItem(STORAGE_KEYS.API_KEY, v.trim()) : localStorage.removeItem(STORAGE_KEYS.API_KEY)),
          }),
          text("apiBase", "API base URL", DEFAULT_API_BASE_URL, {
            keepOnReset: true, effect: "reload",
            get: () => getApiBaseUrl(),
            set: (v) => localStorage.setItem(STORAGE_KEYS.API_BASE, v.trim() || DEFAULT_API_BASE_URL),
          }),
        ]),
      ]),
      section("Performance", "Trade effects for speed.", [
        toggle("reduceMotion", "Reduce motion", false, {
          cls: "ul-reduce-motion", effect: "render", desc: "No lifts, waves or transitions. Lightest option.",
        }),
        section("Rendering", "Work done ahead of time.", [
          range("lookahead", "Lines prepared ahead", 15, 1, 40, 1, { desc: "Fewer is lighter; too few can stutter on fast songs." }),
          section("Cleanup", "Finished animations.", [
            toggle("cancelPast", "Drop animations on sung lines", true, { desc: "Keeps scrolling light. Looks the same." }),
            section("Frame rate", "How often lyrics sync runs.", [
              select("fpsCap", "Sync updates", "0", [["0", "Every frame"], ["60", "60 per second"], ["30", "30 per second"], ["20", "20 per second"]], {
                desc: "Lower saves power. Word animations stay smooth either way.",
              }),
              section("Track change", "Fades when the song changes.", [
                range("artFade", "Background crossfade", 0.9, 0, 3, 0.1, { fmt: fmtSec, vars: cssVar("--ul-art-fade", "s") }),
                section("Cover", "Album cover swap.", [
                  range("coverFade", "Cover fade", 0.35, 0, 2, 0.05, { fmt: fmtSec, vars: cssVar("--ul-cover-fade", "s") }),
                  section("Settings menu", "This menu.", [
                    range("menuSlideMs", "Page slide", 300, 0, 1000, 25, { fmt: (v) => (v ? `${v} ms` : "Off") }),
                  ]),
                ]),
              ]),
            ]),
          ]),
        ]),
      ]),
      section("Fun", "Easter eggs.", [
        section("Potatoes", "Falling potatoes.", [
          select("potatoMode", "When", "walker", [["off", "Never"], ["walker", "Alan Walker songs"], ["always", "Every song"]], { effect: "potatoes" }),
          range("potatoCount", "How many", 8, 1, 40, 1, { effect: "potatoes" }),
          section("Look", "What falls.", [
            text("potatoEmoji", "Falling thing", "🥔", { maxChars: 4, effect: "potatoes" }),
            range("potatoSize", "Size", 32, 12, 96, 2, { fmt: fmtPx, effect: "potatoes" }),
            section("Motion", "How it falls.", [
              range("potatoSpeed", "Speed", 1, 0.25, 4, 0.05, { fmt: fmtX, effect: "potatoes" }),
              section("Sway", "Side to side.", [
                range("potatoSway", "Widest sway", 40, 0, 120, 2, { fmt: fmtPx }),
                section("Drift", "Sideways travel per fall.", [
                  range("potatoDrift", "Widest drift", 180, 0, 800, 10, { fmt: fmtPx }),
                  section("Spin", "Rotation per fall.", [
                    range("potatoSpin", "Most spin", 720, 0, 2160, 30, { fmt: (v) => `${v}°` }),
                    select("potatoSpinDir", "Direction", "random", [["random", "Random"], ["cw", "Clockwise"], ["ccw", "Anticlockwise"]]),
                  ]),
                ]),
              ]),
            ]),
          ]),
        ]),
      ]),
      section("Backup and reset", "Copy, restore or reset settings.", [], { custom: "backup" }),
    ]);
  })();

  const SETTING_DEFS = {}; // id -> leaf
  const leavesOf = (node) => (node.children ? node.children.flatMap(leavesOf) : [node]);
  leavesOf(SETTINGS_TREE).forEach((def) => (SETTING_DEFS[def.id] = def));

  // Trust boundary for stored and imported values: wrong types fall back, numbers clamp.
  function sanitizeSetting(def, v) {
    switch (def.type) {
      case "range": {
        const n = Number(v);
        return Number.isFinite(n) ? Math.min(def.max, Math.max(def.min, n)) : def.default;
      }
      case "toggle":
        return typeof v === "boolean" ? v : def.default;
      case "select":
        return def.options.some(([val]) => val === String(v)) ? String(v) : def.default;
      case "color":
        return /^#[0-9a-f]{6}$/i.test(String(v)) ? String(v).toLowerCase() : def.default;
      default: {
        if (typeof v !== "string") return def.default;
        return def.maxChars ? Array.from(v).slice(0, def.maxChars).join("") : v;
      }
    }
  }

  for (const id of Object.keys(settingsValues)) {
    const def = SETTING_DEFS[id];
    if (!def || def.get) delete settingsValues[id];
    else settingsValues[id] = sanitizeSetting(def, settingsValues[id]);
  }

  // Current value of a setting (its default when unset).
  function S(id) {
    const def = SETTING_DEFS[id];
    if (def.get) return def.get();
    return id in settingsValues ? settingsValues[id] : def.default;
  }

  function applySetting(def) {
    if (!overlayEl) return;
    const v = S(def.id);
    if (def.vars) {
      for (const [name, val] of Object.entries(def.vars(v))) {
        if (val === "") overlayEl.style.removeProperty(name);
        else overlayEl.style.setProperty(name, val);
      }
    }
    if (def.cls) overlayEl.classList.toggle(def.cls, def.clsWhen ? def.clsWhen(v) : Boolean(v));
  }

  function applyAllSettings() {
    Object.values(SETTING_DEFS).forEach(applySetting);
    placePanelActions();
  }

  // Settings and Refresh live in the track panel; with the panel hidden they go to the top bar.
  function placePanelActions() {
    const actions = overlayEl?.querySelector(".ul-panel-actions");
    if (!actions) return;
    if (S("showPanel")) overlayEl.querySelector(".ul-track-panel").appendChild(actions);
    else overlayEl.querySelector(".ul-actions").prepend(actions);
  }

  const pendingSettingEffects = new Set();
  let settingEffectTimer = null;
  // Batched: dragging a slider rebuilds the lyrics once it settles, not on every step.
  function scheduleSettingEffect(effect) {
    pendingSettingEffects.add(effect);
    clearTimeout(settingEffectTimer);
    settingEffectTimer = setTimeout(() => {
      const effects = new Set(pendingSettingEffects);
      pendingSettingEffects.clear();
      if (effects.has("reload")) {
        lyricsCache.clear();
        currentTrackUri = null;
        if (isOpen) loadCurrentTrackLyrics();
      } else if (effects.has("render") && currentLyrics && !isLoading && !lastError) {
        resetWordAnimations();
        renderLyrics();
      }
      if (effects.has("potatoes")) updatePotatoes(getTrackInfo());
    }, 200);
  }

  function setSetting(id, raw) {
    const def = SETTING_DEFS[id];
    if (!def) return;
    const v = sanitizeSetting(def, raw);
    if (def.set) {
      def.set(v);
    } else {
      if (v === def.default) delete settingsValues[id];
      else settingsValues[id] = v;
      localStorage.setItem(SETTINGS_STORAGE_KEY, JSON.stringify(settingsValues));
    }
    applySetting(def);
    if (def.effect) scheduleSettingEffect(def.effect);
    def.onChange?.(v);
  }

  function resetSettings(node) {
    leavesOf(node).filter((d) => !d.keepOnReset).forEach((d) => setSetting(d.id, d.default));
  }

  function exportSettingsJson() {
    const out = {};
    Object.values(SETTING_DEFS).forEach((d) => {
      if (!d.noExport) out[d.id] = S(d.id);
    });
    return JSON.stringify({ app: "upgraded-lyrics", version: 1, settings: out }, null, 2);
  }

  // Applies known, non-secret settings from pasted JSON; returns how many were applied.
  function importSettingsJson(json) {
    const parsed = JSON.parse(json);
    const incoming = parsed?.settings ?? parsed;
    if (!incoming || typeof incoming !== "object" || Array.isArray(incoming)) throw new Error("No settings object");
    let count = 0;
    for (const [id, v] of Object.entries(incoming)) {
      const def = SETTING_DEFS[id];
      if (!def || def.noExport) continue;
      setSetting(id, v);
      count++;
    }
    return count;
  }

  // ---- settings menu (drill-down pages) ----
  let settingsStack = [];
  let settingsViewport, settingsTitleEl, settingsCrumbsEl, settingsBackBtn, settingsSearchEl;
  let syncHeaderSliders = null; // set in createUI: keeps the header Sync/Beat sliders in step

  // Green fill up to the thumb for the custom slider style.
  function paintRange(input) {
    const min = Number(input.min) || 0;
    const max = Number(input.max) || 100;
    input.style.setProperty("--fill", `${((Number(input.value) - min) / (max - min || 1)) * 100}%`);
  }

  function settingsEl(tag, className, textContent) {
    const el = document.createElement(tag);
    if (className) el.className = className;
    if (textContent !== undefined) el.textContent = textContent;
    return el;
  }

  function buildSettingControl(def, crumb) {
    const row = settingsEl("div", "ul-set-row");
    const label = settingsEl("div", "ul-set-label", def.label);
    if (crumb) label.appendChild(settingsEl("div", "ul-set-crumb", crumb));
    if (def.desc) label.appendChild(settingsEl("div", "ul-set-desc", def.desc));
    const ctl = settingsEl("div", "ul-set-ctl");
    row.append(label, ctl);

    let refreshControl;
    if (def.type === "toggle") {
      const sw = settingsEl("button", "ul-switch");
      sw.setAttribute("role", "switch");
      sw.setAttribute("aria-label", def.label);
      sw.addEventListener("click", () => {
        setSetting(def.id, !S(def.id));
        refresh();
      });
      ctl.appendChild(sw);
      refreshControl = () => sw.setAttribute("aria-checked", String(S(def.id)));
    } else if (def.type === "range") {
      const input = Object.assign(settingsEl("input"), { type: "range", min: def.min, max: def.max, step: def.step });
      input.setAttribute("aria-label", def.label);
      const out = settingsEl("span", "ul-set-val");
      input.addEventListener("input", () => {
        setSetting(def.id, Number(input.value));
        refresh();
      });
      ctl.append(input, out);
      refreshControl = () => {
        const cur = S(def.id);
        input.value = String(cur);
        paintRange(input);
        out.textContent = def.fmt ? def.fmt(cur) : String(cur);
      };
    } else if (def.type === "select") {
      const sel = settingsEl("select", "ul-set-select");
      sel.setAttribute("aria-label", def.label);
      def.options.forEach(([val, lab]) => sel.appendChild(new Option(lab, val)));
      sel.addEventListener("change", () => {
        setSetting(def.id, sel.value);
        refresh();
      });
      ctl.appendChild(sel);
      refreshControl = () => (sel.value = String(S(def.id)));
    } else if (def.type === "color") {
      const input = Object.assign(settingsEl("input", "ul-set-color"), { type: "color" });
      input.setAttribute("aria-label", def.label);
      input.addEventListener("input", () => {
        setSetting(def.id, input.value);
        refresh();
      });
      ctl.appendChild(input);
      refreshControl = () => (input.value = S(def.id));
    } else {
      const input = Object.assign(settingsEl("input", "ul-set-text"), {
        type: def.secret ? "password" : "text",
        spellcheck: false,
        placeholder: def.default || "",
      });
      input.setAttribute("aria-label", def.label);
      input.addEventListener("change", () => {
        setSetting(def.id, input.value);
        refresh();
      });
      ctl.appendChild(input);
      refreshControl = () => {
        if (document.activeElement !== input) input.value = String(S(def.id) ?? "");
      };
    }

    const resetBtn = settingsEl("button", "ul-set-reset", "↺");
    resetBtn.title = "Reset to default";
    resetBtn.setAttribute("aria-label", `Reset ${def.label}`);
    resetBtn.addEventListener("click", () => {
      setSetting(def.id, def.default);
      refresh();
    });
    ctl.appendChild(resetBtn);

    function refresh() {
      refreshControl();
      resetBtn.style.visibility = S(def.id) === def.default ? "hidden" : "visible";
    }
    refresh();
    return row;
  }

  function buildBackupPage() {
    const page = settingsEl("div", "ul-set-page");
    page.appendChild(settingsEl("p", "ul-set-intro", "Copy this text to keep your settings, or paste saved settings and apply them. Your API key is never included."));
    const area = settingsEl("textarea", "ul-set-json");
    area.spellcheck = false;
    area.value = exportSettingsJson();
    area.setAttribute("aria-label", "Settings JSON");
    const actions = settingsEl("div", "ul-set-actions");
    const copyBtn = settingsEl("button", "ul-btn", "Copy");
    copyBtn.addEventListener("click", async () => {
      area.value = exportSettingsJson();
      try {
        await navigator.clipboard.writeText(area.value);
        Spicetify.showNotification("Settings copied");
      } catch (_) {
        area.select(); // clipboard blocked: leave it selected for Ctrl+C
      }
    });
    const applyBtn = settingsEl("button", "ul-btn ul-btn-primary", "Apply pasted settings");
    applyBtn.addEventListener("click", () => {
      try {
        const n = importSettingsJson(area.value);
        Spicetify.showNotification(`Applied ${n} settings`);
        area.value = exportSettingsJson();
      } catch (_) {
        Spicetify.showNotification("That text isn't valid settings JSON", true);
      }
    });
    const resetBtn = settingsEl("button", "ul-btn ul-set-danger", "Reset everything");
    resetBtn.title = "Back to defaults. Keeps your API key.";
    resetBtn.addEventListener("click", () => {
      resetSettings(SETTINGS_TREE);
      area.value = exportSettingsJson();
      Spicetify.showNotification("Settings reset to defaults");
    });
    actions.append(copyBtn, applyBtn, resetBtn);
    page.append(area, actions);
    return page;
  }

  // Settings worth reaching in one click: [id, where it lives in the full menu, clearer label out of context].
  const QUICK_SETTINGS = [
    ["timingOffset", "Sync"],
    ["beatSensitivity", "Beat pulse", "Beat sensitivity"],
    ["dotsPulseMax", "Beat pulse", "Beat pulse size"],
    ["beatBg", "Background", "Background reacts to the beat"],
    ["beatBgStrength", "Background", "Background beat strength"],
    ["fontSize", "Text"],
    ["bgVocals", "Background vocals"],
    ["mergeSyllables", "Words"],
    ["autoScroll", "Scrolling"],
    ["reduceMotion", "Performance"],
  ];

  function buildQuickPage() {
    const page = settingsEl("div", "ul-set-page");
    const rows = settingsEl("div", "ul-set-group");
    QUICK_SETTINGS.forEach(([id, crumb, label]) => {
      const def = SETTING_DEFS[id];
      rows.appendChild(buildSettingControl(label ? { ...def, label } : def, crumb));
    });

    // Source: every source that found lyrics for this song; picking one shows it now.
    const sourceGroup = settingsEl("div", "ul-set-group");
    const row = settingsEl("div", "ul-set-row");
    const label = settingsEl("div", "ul-set-label", "Source");
    const found = sourceResults.get(currentTrackUri) || [];
    label.appendChild(settingsEl("div", "ul-set-desc", found.length
      ? "Sources that found this song. Resets to the best one on the next song."
      : "No lyrics loaded for this song yet."));
    const ctl = settingsEl("div", "ul-set-ctl");
    if (found.length) {
      const sel = settingsEl("select", "ul-set-select");
      sel.setAttribute("aria-label", "Source");
      const syncLabel = { syllable: "word sync", line: "line sync", static: "not synced" };
      found.forEach((l, i) => sel.appendChild(new Option(`${l.provider || "Lyrics"}, ${syncLabel[l.type] || l.type}`, String(i))));
      sel.value = String(Math.max(0, found.indexOf(currentLyrics)));
      sel.addEventListener("change", () => pickLyricsSource(found[Number(sel.value)]));
      ctl.appendChild(sel);
    }
    row.append(label, ctl);
    sourceGroup.appendChild(row);

    const actions = settingsEl("div", "ul-set-actions");
    const all = settingsEl("button", "ul-btn", "All settings");
    all.addEventListener("click", settingsBack);
    actions.appendChild(all);
    page.append(sourceGroup, rows, actions);
    return page;
  }

  function buildSettingsPage(node) {
    if (node.custom === "backup") return buildBackupPage();
    if (node.custom === "quick") return buildQuickPage();
    const page = settingsEl("div", "ul-set-page");
    if (node.desc) page.appendChild(settingsEl("p", "ul-set-intro", node.desc));
    // Consecutive rows of the same kind (settings or sub-sections) share one inset group.
    let group = null;
    const groupFor = (kind) => {
      if (group?.dataset.kind !== kind) {
        group = settingsEl("div", "ul-set-group");
        group.dataset.kind = kind;
        page.appendChild(group);
      }
      return group;
    };
    for (const child of node.children) {
      if (!child.children) {
        groupFor("rows").appendChild(buildSettingControl(child));
        continue;
      }
      const nav = settingsEl("button", "ul-set-nav");
      const textWrap = settingsEl("span", "ul-set-nav-text");
      const count = leavesOf(child).length;
      textWrap.append(
        settingsEl("span", "ul-set-nav-title", child.title),
        settingsEl("span", "ul-set-desc", child.custom ? child.desc : `${child.desc} ${count} setting${count === 1 ? "" : "s"}.`)
      );
      nav.append(textWrap, settingsEl("span", "ul-set-chev", "›"));
      nav.addEventListener("click", () => openSettingsNode(child));
      groupFor("nav").appendChild(nav);
    }
    if (node !== SETTINGS_TREE) {
      const actions = settingsEl("div", "ul-set-actions");
      const reset = settingsEl("button", "ul-btn", `Reset ${node.title}`);
      reset.addEventListener("click", () => {
        resetSettings(node);
        showSettingsPage(0);
      });
      actions.appendChild(reset);
      page.appendChild(actions);
    }
    return page;
  }

  // dir: 1 = forward (new page slides in from the right), -1 = back, 0 = no animation.
  function swapSettingsPage(page, dir) {
    const old = [...settingsViewport.querySelectorAll(".ul-set-page:not(.leaving)")];
    settingsViewport.appendChild(page);
    if (!dir || !old.length || S("reduceMotion") || !S("menuSlideMs")) {
      old.forEach((p) => p.remove());
      settingsViewport.querySelectorAll(".ul-set-page.leaving").forEach((p) => p.remove());
      return;
    }
    const timing = { duration: S("menuSlideMs"), easing: "cubic-bezier(0.22, 1, 0.36, 1)" };
    page.animate([
      { transform: `translateX(${dir * 100}%)`, opacity: 0.3 },
      { transform: "translateX(0)", opacity: 1 },
    ], timing);
    old.forEach((p) => {
      p.classList.add("leaving");
      p.animate([
        { transform: "translateX(0)", opacity: 1 },
        { transform: `translateX(${dir * -35}%)`, opacity: 0 },
      ], { ...timing, fill: "forwards" });
      setTimeout(() => p.remove(), timing.duration + 50); // timer, not .finished: always cleans up
    });
  }

  function showSettingsPage(dir) {
    const node = settingsStack[settingsStack.length - 1];
    settingsTitleEl.textContent = node.title;
    settingsCrumbsEl.textContent = settingsStack.slice(0, -1).map((n) => n.title).join(" › ");
    settingsBackBtn.style.visibility = settingsStack.length > 1 ? "visible" : "hidden";
    swapSettingsPage(buildSettingsPage(node), dir);
  }

  function openSettingsNode(node) {
    settingsStack.push(node);
    settingsSearchEl.value = "";
    showSettingsPage(1);
  }

  function settingsBack() {
    if (settingsStack.length < 2) return false;
    settingsStack.pop();
    showSettingsPage(-1);
    return true;
  }

  function showSettingsSearch(query) {
    const q = query.trim().toLowerCase();
    if (!q) return showSettingsPage(0);
    const page = settingsEl("div", "ul-set-page");
    const results = settingsEl("div", "ul-set-group");
    const walk = (node, path) => node.children.forEach((c) => {
      if (c.children) return walk(c, [...path, c.title]);
      const haystack = `${c.label} ${c.desc || ""} ${path.join(" ")}`.toLowerCase();
      if (haystack.includes(q)) results.appendChild(buildSettingControl(c, path.join(" › ")));
    });
    walk(SETTINGS_TREE, []);
    page.appendChild(results.children.length ? results : settingsEl("p", "ul-set-intro", "No settings match. Try a shorter word."));
    settingsTitleEl.textContent = "Search";
    settingsCrumbsEl.textContent = "";
    settingsBackBtn.style.visibility = "hidden";
    swapSettingsPage(page, 0);
  }

  // Falling potatoes (Alan Walker easter egg by default).
  function updatePotatoes(track) {
    const potatoLayer = overlayEl?.querySelector("#ul-potato-layer");
    if (!potatoLayer) return;
    potatoLayer.innerHTML = "";
    const mode = S("potatoMode");
    const show = mode === "always" || (mode === "walker" && (track?.artists || "").toLowerCase().includes("alan walker"));
    if (!show) return;
    const varyPotato = (p) => {
      const dirSetting = S("potatoSpinDir");
      const dir = dirSetting === "cw" ? 1 : dirSetting === "ccw" ? -1 : Math.random() < 0.5 ? -1 : 1;
      const swayMax = S("potatoSway");
      p.style.setProperty("--drift", `${Math.round((Math.random() - 0.5) * S("potatoDrift"))}px`);
      p.style.setProperty("--spin", `${dir * Math.round(S("potatoSpin") * (0.25 + Math.random() * 0.75))}deg`);
      p.style.setProperty("--sway", `${Math.round(Math.random() < 0.25 ? Math.min(4, swayMax) : Math.min(10, swayMax) + Math.random() * Math.max(0, swayMax - 10))}px`);
    };
    const speed = S("potatoSpeed");
    const size = S("potatoSize");
    for (let i = 0; i < S("potatoCount"); i++) {
      const p = document.createElement("div");
      p.className = "ul-potato";
      p.textContent = S("potatoEmoji") || "🥔";
      p.style.left = `${Math.random() * 96}%`;
      p.style.fontSize = `${size * (0.6875 + Math.random() * 0.625)}px`;
      p.style.animationDuration = `${(6 + Math.random() * 6) / speed}s, ${1.4 + Math.random() * 2}s`;
      p.style.animationDelay = `${(-Math.random() * 8) / speed}s, ${-Math.random() * 3}s`;
      varyPotato(p);
      // New path each fall; changed at the loop point, where the potato is invisible.
      p.addEventListener("animationiteration", (e) => {
        if (e.animationName === "ul-potato-fall") varyPotato(p);
      });
      potatoLayer.appendChild(p);
    }
  }

  // ============================================================================
  // STYLES
  // ============================================================================
  const STYLE_ID = "upgraded-lyrics-styles";
  function injectStyles() {
    if (document.getElementById(STYLE_ID)) return;
    const style = document.createElement("style");
    style.id = STYLE_ID;
    style.textContent = `
      #upgraded-lyrics-overlay {
        position: fixed;
        inset: 0;
        z-index: 9999;
        background: var(--ul-bg-color, #0b0b0f);
        color: #ffffff;
        display: flex;
        flex-direction: column;
        font-family: var(--font-family, "CircularSp", "Inter", system-ui, sans-serif);
        overflow: hidden;
        /* visibility (not display) so the opacity transition actually runs */
        visibility: hidden;
        pointer-events: none;
        opacity: 0;
        transition: opacity var(--ul-fade, 0.25s) ease, visibility 0s linear var(--ul-fade, 0.25s);
      }

      #upgraded-lyrics-overlay.open {
        visibility: visible;
        pointer-events: auto;
        opacity: 1;
        transition: opacity var(--ul-fade, 0.25s) ease;
      }

      .ul-bg-art {
        position: absolute;
        inset: -12%;
        background-size: cover;
        background-position: center;
        filter: blur(var(--ul-bg-blur, 70px)) saturate(var(--ul-bg-sat, 1.8)) brightness(var(--ul-bg-bright, 0.45))
          hue-rotate(var(--ul-bg-hue, 0deg)) grayscale(var(--ul-bg-gray, 0)) contrast(var(--ul-bg-contrast, 1));
        transform: scale(var(--ul-bg-zoom, 1.15));
        will-change: transform; /* own layer: the 70px blur is rastered once, not on every scroll frame */
        transition: background-image var(--ul-art-fade, 0.9s) ease;
        z-index: 0;
        pointer-events: none;
      }

      #ul-potato-layer {
        position: absolute;
        inset: 0;
        overflow: hidden;
        pointer-events: none;
        z-index: 1;
      }

      .ul-potato {
        position: absolute;
        top: -48px;
        font-size: 28px;
        opacity: 0.75;
        /* fall drives transform, sway drives translate: they stack */
        animation: ul-potato-fall linear infinite, ul-potato-sway ease-in-out infinite alternate;
        will-change: transform;
      }

      @keyframes ul-potato-fall {
        0% { transform: translate(0, -60px) rotate(0deg); opacity: 0; }
        10% { opacity: 0.8; }
        90% { opacity: 0.8; }
        100% { transform: translate(var(--drift, 0px), 110vh) rotate(var(--spin, 360deg)); opacity: 0; }
      }

      @keyframes ul-potato-sway {
        from { translate: calc(var(--sway, 0px) * -1) 0; }
        to { translate: var(--sway, 0px) 0; }
      }

      .ul-bg-vignette {
        position: absolute;
        inset: 0;
        /* radial vignette + an even dark wash so lyrics keep contrast on bright art */
        background:
          radial-gradient(circle at var(--ul-vig-x, 30%) 50%, transparent 0%, rgba(0, 0, 0, var(--ul-vig-edge, 0.55)) 100%),
          linear-gradient(180deg, rgba(0, 0, 0, calc(0.18 * var(--ul-wash, 1))) 0%,
            rgba(0, 0, 0, calc(0.32 * var(--ul-wash, 1))) 50%, rgba(0, 0, 0, calc(0.18 * var(--ul-wash, 1))) 100%);
        z-index: 1;
        pointer-events: none;
        will-change: opacity; /* beat reaction changes opacity every frame */
      }

      .ul-topbar {
        position: relative;
        z-index: 3;
        display: flex;
        align-items: center;
        justify-content: space-between;
        padding: 18px 28px;
      }

      /* Product skin: layers lit from above. Raised = lighter top edge + drop shadow;
         recessed wells = inner shadow. Static gradients only (nothing re-blurs per frame). */
      #upgraded-lyrics-overlay,
      #ul-settings-modal {
        --ul-ink: #f4f7f5;
        --ul-ink-2: rgba(236, 242, 239, 0.64);
        --ul-accent: #1ed760;
        --ul-accent-deep: #169c46;
        --ul-edge: rgba(255, 255, 255, 0.1);
        --ul-raised: linear-gradient(180deg, rgba(255, 255, 255, 0.15), rgba(255, 255, 255, 0.05));
        --ul-raised-hover: linear-gradient(180deg, rgba(255, 255, 255, 0.22), rgba(255, 255, 255, 0.08));
        --ul-raised-shadow: inset 0 1px 0 rgba(255, 255, 255, 0.2), inset 0 -1px 0 rgba(0, 0, 0, 0.25),
          0 1px 2px rgba(0, 0, 0, 0.35), 0 8px 18px -8px rgba(0, 0, 0, 0.55);
        --ul-pressed-shadow: inset 0 2px 4px rgba(0, 0, 0, 0.35);
        --ul-well: rgba(0, 0, 0, 0.22);
        --ul-well-shadow: inset 0 2px 5px rgba(0, 0, 0, 0.4), inset 0 -1px 0 rgba(255, 255, 255, 0.06);
      }

      .ul-brand {
        display: flex;
        align-items: center;
        gap: 14px;
        font-size: 14px;
        font-weight: 700;
        letter-spacing: -0.01em;
        color: var(--ul-ink);
      }

      .ul-brand-name {
        display: flex;
        align-items: center;
        gap: 10px;
      }

      .ul-brand-mark {
        width: 28px;
        height: 28px;
        border-radius: 9px;
        display: grid;
        place-items: center;
        color: #04140a;
        background: linear-gradient(145deg, #3cea7e, #13a048);
        box-shadow: inset 0 1px 0 rgba(255, 255, 255, 0.45), inset 0 -1px 0 rgba(0, 0, 0, 0.2),
          0 6px 14px -6px rgba(30, 215, 96, 0.7);
      }

      .ul-brand-mark svg {
        width: 15px;
        height: 15px;
      }

      .ul-badge {
        display: inline-flex;
        align-items: center;
        gap: 7px;
        font-size: 11.5px;
        font-weight: 600;
        padding: 4px 11px 4px 9px;
        border-radius: 999px;
        color: var(--ul-ink-2);
        background: var(--ul-well);
        box-shadow: var(--ul-well-shadow);
      }

      .ul-badge::before {
        content: "";
        width: 7px;
        height: 7px;
        border-radius: 50%;
        background: rgba(255, 255, 255, 0.4);
      }

      .ul-badge[data-state="ok"]::before {
        background: var(--ul-accent);
        box-shadow: 0 0 8px var(--ul-accent);
      }

      .ul-badge[data-state="loading"]::before {
        background: #f5c451;
        animation: ul-badge-pulse 1.2s ease-in-out infinite;
      }

      .ul-badge[data-state="error"]::before {
        background: #ff6b6b;
      }

      @keyframes ul-badge-pulse {
        50% { opacity: 0.3; }
      }

      .ul-actions {
        display: flex;
        align-items: center;
        gap: 10px;
      }

      /* Settings + Refresh under the sliders; moved to the top bar when the panel is hidden. */
      .ul-panel-actions {
        display: flex;
        gap: 10px;
        width: 100%;
        max-width: var(--ul-cover-size, 340px);
      }
      .ul-track-panel .ul-panel-actions .ul-btn {
        flex: 1;
        justify-content: center;
      }

      .ul-song-edit {
        display: flex;
        flex-direction: column;
        gap: 8px;
        width: 100%;
        max-width: var(--ul-cover-size, 340px);
      }
      .ul-song-edit[hidden] {
        display: none;
      }
      .ul-song-edit input[type="text"] {
        box-sizing: border-box;
        width: 100%;
        background: var(--ul-well);
        box-shadow: var(--ul-well-shadow);
        border: none;
        border-radius: 14px;
        padding: 9px 14px;
        font: inherit;
        font-size: 13px;
        color: var(--ul-ink);
      }

      .ul-timing-wrap {
        display: flex;
        align-items: center;
        gap: 10px;
        width: 100%;
        max-width: var(--ul-cover-size, 340px);
        box-sizing: border-box;
        background: var(--ul-well);
        box-shadow: var(--ul-well-shadow);
        border-radius: 14px;
        padding: 9px 14px;
        font-size: 12px;
        font-weight: 600;
        color: var(--ul-ink-2);
      }

      .ul-timing-wrap > span:first-child {
        width: 34px;
        color: var(--ul-ink);
      }

      #ul-timing-val,
      #ul-beat-val {
        min-width: 54px;
        text-align: right;
        font-variant-numeric: tabular-nums;
      }

      .ul-timing-wrap input[type="range"] {
        flex: 1;
        min-width: 0;
      }

      /* Sliders: recessed track filled with green up to a raised thumb (--fill set by paintRange). */
      #upgraded-lyrics-overlay input[type="range"],
      #ul-settings-modal input[type="range"] {
        -webkit-appearance: none;
        appearance: none;
        height: 18px;
        margin: 0;
        background: transparent;
        cursor: pointer;
      }

      #upgraded-lyrics-overlay input[type="range"]::-webkit-slider-runnable-track,
      #ul-settings-modal input[type="range"]::-webkit-slider-runnable-track {
        height: 5px;
        border-radius: 999px;
        background: linear-gradient(90deg, var(--ul-accent) var(--fill, 50%), rgba(255, 255, 255, 0.14) var(--fill, 50%));
        box-shadow: inset 0 1px 2px rgba(0, 0, 0, 0.45);
      }

      #upgraded-lyrics-overlay input[type="range"]::-webkit-slider-thumb,
      #ul-settings-modal input[type="range"]::-webkit-slider-thumb {
        -webkit-appearance: none;
        width: 16px;
        height: 16px;
        margin-top: -5.5px;
        border-radius: 50%;
        background: radial-gradient(circle at 50% 30%, #ffffff, #dde3e0);
        box-shadow: 0 1px 2px rgba(0, 0, 0, 0.45), 0 4px 10px -2px rgba(0, 0, 0, 0.5), inset 0 -1px 1px rgba(0, 0, 0, 0.12);
        transition: transform 0.15s ease;
      }

      #upgraded-lyrics-overlay input[type="range"]:active::-webkit-slider-thumb,
      #ul-settings-modal input[type="range"]:active::-webkit-slider-thumb {
        transform: scale(1.15);
      }

      #upgraded-lyrics-overlay :is(button, input, select, textarea):focus-visible,
      #ul-settings-modal :is(button, input, select, textarea):focus-visible {
        outline: 2px solid var(--ul-accent);
        outline-offset: 2px;
      }

      .ul-controls {
        display: flex;
        align-items: center;
        gap: 12px;
        margin-top: 4px;
      }

      .ul-ctrl-btn {
        width: 42px;
        height: 42px;
        border-radius: 50%;
        border: 1px solid var(--ul-edge);
        background: var(--ul-raised);
        color: var(--ul-ink);
        display: flex;
        align-items: center;
        justify-content: center;
        cursor: pointer;
        box-shadow: var(--ul-raised-shadow);
        transition: background 0.18s ease, transform 0.18s cubic-bezier(0.22, 1, 0.36, 1), box-shadow 0.18s ease;
      }

      .ul-ctrl-btn:hover {
        background: var(--ul-raised-hover);
        transform: translateY(-1px);
      }

      .ul-ctrl-btn:active {
        transform: translateY(1px) scale(0.97);
        box-shadow: var(--ul-pressed-shadow);
      }

      .ul-ctrl-btn.play {
        width: 54px;
        height: 54px;
        color: #0b0d0c;
        border-color: rgba(255, 255, 255, 0.9);
        background: radial-gradient(circle at 50% 28%, #ffffff, #dfe5e2 72%);
        box-shadow: inset 0 1px 0 #ffffff, inset 0 -3px 6px rgba(0, 0, 0, 0.12),
          0 2px 3px rgba(0, 0, 0, 0.35), 0 14px 28px -10px rgba(0, 0, 0, 0.6);
      }

      .ul-ctrl-btn svg {
        display: block;
        pointer-events: none;
      }

      .ul-ctrl-btn.play svg {
        width: 20px;
        height: 20px;
      }

      .ul-ctrl-btn.play:hover {
        background: radial-gradient(circle at 50% 28%, #ffffff, #eef2f0 72%);
        box-shadow: inset 0 1px 0 #ffffff, inset 0 -3px 6px rgba(0, 0, 0, 0.1),
          0 2px 3px rgba(0, 0, 0, 0.35), 0 16px 30px -10px rgba(0, 0, 0, 0.6), 0 0 0 6px rgba(30, 215, 96, 0.14);
      }

      .ul-btn {
        display: inline-flex;
        align-items: center;
        justify-content: center;
        gap: 7px;
        background: var(--ul-raised);
        border: 1px solid var(--ul-edge);
        color: var(--ul-ink);
        border-radius: 999px;
        padding: 8px 15px;
        font: inherit;
        font-size: 12.5px;
        font-weight: 650;
        box-shadow: var(--ul-raised-shadow);
        cursor: pointer;
        transition: background 0.18s ease, transform 0.18s cubic-bezier(0.22, 1, 0.36, 1), box-shadow 0.18s ease;
      }

      .ul-btn svg {
        width: 15px;
        height: 15px;
        flex: none;
      }

      .ul-btn.ul-icon-only {
        width: 36px;
        height: 36px;
        padding: 0;
      }

      .ul-btn:hover {
        background: var(--ul-raised-hover);
        transform: translateY(-1px);
      }

      .ul-btn:active {
        transform: translateY(1px);
        box-shadow: var(--ul-pressed-shadow);
      }

      .ul-main {
        position: relative;
        z-index: 2;
        flex: 1;
        display: grid;
        grid-template-columns: minmax(260px, var(--ul-panel-w, 380px)) 1fr;
        gap: var(--ul-main-gap, 48px);
        padding: 12px 56px 48px;
        min-height: 0;
        align-items: center;
      }

      @media (max-width: 900px) {
        .ul-main {
          grid-template-columns: 1fr;
          padding: 12px 24px 32px;
          gap: 20px;
        }
        .ul-track-panel {
          flex-direction: row !important;
          align-items: center !important;
          text-align: left !important;
        }
        .ul-cover {
          width: 72px !important;
          height: 72px !important;
        }
        .ul-cover-wrap {
          width: 72px;
          flex: none;
        }
      }

      .ul-track-panel {
        display: flex;
        flex-direction: column;
        align-items: flex-start;
        gap: 18px;
        padding: 20px;
        border-radius: 26px;
        background: linear-gradient(165deg, rgba(255, 255, 255, 0.09), rgba(255, 255, 255, 0.025) 60%);
        border: 1px solid rgba(255, 255, 255, 0.08);
        box-shadow: inset 0 1px 0 rgba(255, 255, 255, 0.12), 0 40px 80px -30px rgba(0, 0, 0, 0.65);
      }

      /* Cover as a physical card: tilts toward the pointer with a moving sheen. */
      .ul-cover-wrap {
        position: relative;
        width: 100%;
        max-width: var(--ul-cover-size, 340px);
        border-radius: var(--ul-cover-radius, 16px);
        transform: perspective(900px) rotateX(var(--ul-tilt-x, 0deg)) rotateY(var(--ul-tilt-y, 0deg));
        transition: transform 0.6s cubic-bezier(0.22, 1, 0.36, 1);
      }

      .ul-cover-wrap.tilting {
        transition: transform 0.1s linear;
        will-change: transform;
      }

      .ul-cover-wrap .ul-cover {
        display: block;
      }

      .ul-cover-wrap::before,
      .ul-cover-wrap::after {
        content: "";
        position: absolute;
        inset: 0;
        border-radius: inherit;
        pointer-events: none;
      }

      .ul-cover-wrap::before {
        box-shadow: inset 0 0 0 1px rgba(255, 255, 255, 0.1), inset 0 1px 0 rgba(255, 255, 255, 0.22);
        z-index: 1;
      }

      .ul-cover-wrap::after {
        background: radial-gradient(circle at var(--ul-glint-x, 50%) var(--ul-glint-y, 0%), rgba(255, 255, 255, 0.24), transparent 55%);
        opacity: 0;
        transition: opacity 0.4s ease;
      }

      .ul-cover-wrap.tilting::after {
        opacity: 1;
      }

      .ul-cover {
        width: 100%;
        max-width: var(--ul-cover-size, 340px);
        aspect-ratio: 1 / 1;
        border-radius: var(--ul-cover-radius, 16px);
        object-fit: cover;
        box-shadow: var(--ul-cover-shadow, 0 var(--ul-cover-shadow-y, 24px) var(--ul-cover-shadow-blur, 60px) rgba(0, 0, 0, var(--ul-cover-shadow-a, 0.55)));
        background: rgba(255, 255, 255, 0.06);
        transition: opacity var(--ul-cover-fade, 0.35s) ease, transform calc(var(--ul-cover-fade, 0.35s) * 1.3) cubic-bezier(0.22, 1, 0.36, 1);
      }

      .ul-cover.swapping {
        opacity: 0;
        transform: scale(0.97);
      }

      .ul-track-meta {
        display: flex;
        flex-direction: column;
        gap: 6px;
        max-width: var(--ul-cover-size, 340px);
      }

      .ul-track-title {
        font-size: var(--ul-title-size, 26px);
        font-weight: 800;
        line-height: 1.15;
        letter-spacing: -0.02em;
      }

      .ul-track-artist {
        font-size: 16px;
        font-weight: 500;
        color: rgba(255, 255, 255, 0.72);
      }

      .ul-lyrics-scroll {
        height: 100%;
        max-height: var(--ul-lyrics-h, 78vh);
        overflow-y: auto;
        padding: 25vh 16px 35vh 0;
        scrollbar-width: none;
      }

      .ul-lyrics-scroll::-webkit-scrollbar {
        display: none;
      }

      .ul-line {
        font-size: var(--ul-font-size, clamp(24px, 3vw, 38px));
        font-family: var(--ul-font-family, inherit);
        font-weight: var(--ul-font-weight, 650);
        line-height: var(--ul-line-height, 1.32);
        letter-spacing: var(--ul-letter-spacing, -0.02em);
        text-transform: var(--ul-text-transform, none);
        text-align: var(--ul-align, left);
        margin: 0 0 var(--ul-line-gap, 22px) 0;
        color: rgba(255, 255, 255, var(--ul-upcoming-a, 0.34));
        transform: translateY(var(--ul-upcoming-y, 6px)) scale(var(--ul-upcoming-scale, 0.97));
        transform-origin: left center;
        transition: color calc(0.4s * var(--ul-anim-speed, 1)) cubic-bezier(0.22, 1, 0.36, 1),
          transform calc(0.55s * var(--ul-anim-speed, 1)) cubic-bezier(0.22, 1, 0.36, 1),
          text-shadow calc(0.4s * var(--ul-anim-speed, 1)) ease;
        cursor: pointer;
        user-select: none;
      }

      .ul-line:hover {
        color: rgba(255, 255, 255, var(--ul-hover-a, 0.7));
      }

      .ul-no-seek .ul-line {
        cursor: default;
      }

      .ul-blur-lines .ul-line:not(.active) {
        filter: blur(var(--ul-line-blur, 0px));
      }

      .ul-line.active {
        color: #ffffff;
        transform: translateY(0px) scale(var(--ul-active-scale, 1.03));
        text-shadow: var(--ul-active-glow, 0 0 var(--ul-al-core-r, 10px) rgba(255, 255, 255, var(--ul-al-core-a, 0.16)),
          0 0 var(--ul-al-halo-r, 24px) color-mix(in srgb, var(--ul-al-halo, #1db954) calc(100% * var(--ul-al-halo-a, 0.12)), transparent));
        animation: ul-line-reveal var(--ul-reveal-dur, 0.5s) cubic-bezier(0.22, 1, 0.36, 1) forwards;
      }

      @keyframes ul-line-reveal {
        /* starts from the inactive pose, so the line glides up instead of jumping */
        0% { transform: translateY(var(--ul-upcoming-y, 6px)) scale(var(--ul-upcoming-scale, 0.97)); opacity: 0.7; }
        100% { transform: translateY(0px) scale(var(--ul-active-scale, 1.03)); opacity: 1; }
      }

      .ul-line.past {
        color: rgba(255, 255, 255, var(--ul-past-a, 0.45));
        transform: translateY(var(--ul-past-y, -4px)) scale(var(--ul-past-scale, 0.98));
      }

      /* Background vocals: tucked inside the line, pop out while sung */
      .ul-bg {
        display: block;
        font-size: var(--ul-bgv-size, 0.62em);
        max-height: 0;
        opacity: 0;
        margin-top: 0;
        transform: translateY(-0.8em) scale(0.8);
        transform-origin: left top;
        transition: max-height 0.35s cubic-bezier(0.22, 1, 0.36, 1),
          opacity 0.3s ease,
          margin-top 0.35s cubic-bezier(0.22, 1, 0.36, 1),
          transform 0.35s cubic-bezier(0.22, 1, 0.36, 1);
        pointer-events: none;
      }

      .ul-bg.open {
        max-height: 3em;
        opacity: 1;
        margin-top: 6px;
        transform: translateY(0) scale(1);
      }

      .ul-singer-2 .ul-bg { transform-origin: right top; }
      .ul-singer-3 .ul-bg { transform-origin: center top; }

      /* Instrumental break (>= 5 s): three dots that fill as the break plays out. */
      .ul-gap {
        display: flex;
        gap: var(--ul-dot-gap, 0.35em);
        max-height: 0;
        opacity: 0;
        overflow: hidden;
        margin: 0;
        transform: scale(0.6);
        transform-origin: left center;
        transition: max-height 0.35s ease, opacity 0.35s ease, transform 0.35s ease, margin 0.35s ease;
        pointer-events: none;
      }
      .ul-gap.open {
        max-height: 1.2em;
        opacity: 1;
        margin: 0.3em 0;
        transform: scale(1);
      }
      .ul-singer-2 .ul-gap { justify-content: flex-end; transform-origin: right center; }
      .ul-singer-3 .ul-gap { justify-content: center; transform-origin: center center; }
      .ul-gap-dot {
        width: var(--ul-dot-size, 0.32em);
        height: var(--ul-dot-size, 0.32em);
        margin: 0.2em 0;
        border-radius: var(--ul-dot-radius, 50%);
        background: var(--ul-dot-color, #ffffff);
        box-shadow: 0 0 var(--ul-dot-glow-r, 0px) color-mix(in srgb, var(--ul-dot-color, #ffffff) calc(100% * var(--ul-dot-glow-a, 0.6)), transparent);
        opacity: 0.35;
      }

      /* Duets/trios: singer 1 left (default), singer 2 right, singer 3 centre */
      .ul-line.ul-singer-2 {
        text-align: var(--ul-singer2-align, right);
        transform-origin: right center;
      }

      .ul-line.ul-singer-3 {
        text-align: var(--ul-singer3-align, center);
        transform-origin: center center;
      }

      .ul-no-duet .ul-line.ul-singer-2,
      .ul-no-duet .ul-line.ul-singer-3 {
        text-align: var(--ul-align, left);
      }

      .ul-word {
        display: inline-block; /* inline elements ignore translate; needed for the lift */
        white-space: pre-wrap;
        background-image: linear-gradient(90deg, var(--ul-sung-color, #ffffff) var(--ul-stop-a, 42%), rgba(255, 255, 255, var(--ul-unsung-a, 0.35)) var(--ul-stop-b, 58%));
        background-size: 300% 100%; /* soft wipe edge; keyframes use wipePos() */
        background-position: 100% 0;
        -webkit-background-clip: text;
        background-clip: text;
        -webkit-text-fill-color: transparent;
        transition: transform 0.14s cubic-bezier(0.22, 1, 0.36, 1);
      }

      /* No filter on past words: hundreds of drop-shadows made scrolling repaint-heavy. */
      .ul-word.sung {
        background-position: 0% 0;
        transform: translateY(-1px);
      }

      .ul-word.singing {
        transform: translateY(-2px) scale(var(--ul-singing-scale, 1.03));
        /* current word: unsung part brighter than other upcoming words */
        background-image: linear-gradient(90deg, var(--ul-sung-color, #ffffff) var(--ul-stop-a, 42%), rgba(255, 255, 255, var(--ul-current-a, 0.55)) var(--ul-stop-b, 58%));
		filter: drop-shadow(0 0 var(--ul-glow-r, 10px) color-mix(in srgb, var(--ul-glow-color, #1db954) calc(55% * var(--ul-glow-a, 1)), transparent))
				drop-shadow(0 0 calc(var(--ul-glow-r, 10px) * 1.8) color-mix(in srgb, var(--ul-glow-color, #1db954) calc(30% * var(--ul-glow-a, 1)), transparent));
      }

      .ul-no-word-glow .ul-word.singing {
        filter: none;
      }

      /* .held: letter-split words always colour via their letters, never the gradient;
         otherwise gradient + letter colour stack and unsung held words look lighter */
      .ul-word.held,
      .ul-word.long-dance {
        background-image: none;
        -webkit-background-clip: border-box;
        background-clip: border-box;
        -webkit-text-fill-color: rgba(255, 255, 255, var(--ul-unsung-a, 0.35));
        color: rgba(255, 255, 255, var(--ul-unsung-a, 0.35));
      }

      .ul-letter {
        display: inline-block; /* transform needs inline-block; top snaps to whole px */
        position: relative;
        white-space: pre;
		letter-spacing: normal;
        /* Same left-to-right white wipe as whole words, per letter. */
        background-image: linear-gradient(90deg, var(--ul-sung-color, #ffffff) var(--ul-stop-a, 42%), rgba(255, 255, 255, var(--ul-unsung-a, 0.35)) var(--ul-stop-b, 58%));
        background-size: 300% 100%; /* soft wipe edge; keyframes use wipePos() */
        background-position: 100% 0;
        -webkit-background-clip: text;
        background-clip: text;
        -webkit-text-fill-color: transparent;
        /* no will-change: one GPU layer per letter made scrolling laggy; running animations promote anyway */
      }

      .ul-word.singing .ul-letter,
      .ul-word.sung .ul-letter {
        background-position: 0% 0;
      }

      .ul-word.singing .ul-letter {
        background-image: linear-gradient(90deg, var(--ul-sung-color, #ffffff) var(--ul-stop-a, 42%), rgba(255, 255, 255, var(--ul-current-a, 0.55)) var(--ul-stop-b, 58%));
      }

      .ul-status {
        font-size: 18px;
        font-weight: 600;
        color: rgba(255, 255, 255, 0.72);
        display: flex;
        flex-direction: column;
        gap: 14px;
        align-items: flex-start;
      }

      /* Show/hide toggles from Settings */
      .ul-hide-art .ul-bg-art,
      .ul-hide-panel .ul-track-panel,
      .ul-hide-cover .ul-cover-wrap,
      .ul-hide-meta .ul-track-meta,
      .ul-hide-controls .ul-controls,
      .ul-hide-sliders .ul-timing-wrap,
      .ul-hide-brand .ul-brand > span:first-child,
      .ul-hide-badge .ul-badge {
        display: none !important;
      }

      .ul-hide-panel .ul-main {
        grid-template-columns: 1fr;
      }

      #upgraded-lyrics-overlay.ul-cursor-hidden,
      #upgraded-lyrics-overlay.ul-cursor-hidden * {
        cursor: none !important;
      }

      .ul-reduce-motion,
      .ul-reduce-motion * {
        transition-duration: 0s !important;
        animation: none !important;
      }

      /* Settings menu: a floating sheet with drill-down pages */
      #ul-settings-modal {
        position: fixed;
        inset: 0;
        z-index: 10000;
        background: rgba(4, 6, 5, 0.55);
        backdrop-filter: blur(10px);
        display: none;
        align-items: center;
        justify-content: center;
        font-family: var(--font-family, "CircularSp", "Inter", system-ui, sans-serif);
      }

      #ul-settings-modal.open {
        display: flex;
      }

      .ul-set-card {
        width: min(580px, 92vw);
        height: min(720px, 86vh);
        background: linear-gradient(180deg, #202329, #16181c);
        border: 1px solid rgba(255, 255, 255, 0.09);
        border-radius: 22px;
        color: var(--ul-ink);
        box-shadow: inset 0 1px 0 rgba(255, 255, 255, 0.1), 0 2px 4px rgba(0, 0, 0, 0.3), 0 40px 100px -20px rgba(0, 0, 0, 0.75);
        display: flex;
        flex-direction: column;
        overflow: hidden;
      }

      #ul-settings-modal.open .ul-set-card {
        animation: ul-sheet-in 0.28s cubic-bezier(0.22, 1, 0.36, 1);
      }

      @keyframes ul-sheet-in {
        from { opacity: 0; transform: translateY(12px) scale(0.97); }
      }

      @media (prefers-reduced-motion: reduce) {
        #ul-settings-modal.open .ul-set-card { animation: none; }
      }

      .ul-set-head {
        display: flex;
        align-items: center;
        gap: 12px;
        padding: 18px 18px 12px;
      }

      .ul-set-titles {
        flex: 1;
        min-width: 0;
      }

      .ul-set-crumbs {
        font-size: 11.5px;
        color: var(--ul-ink-2);
        white-space: nowrap;
        overflow: hidden;
        text-overflow: ellipsis;
        min-height: 15px;
      }

      .ul-set-title {
        margin: 1px 0 0;
        font-size: 21px;
        font-weight: 700;
        letter-spacing: -0.015em;
      }

      .ul-set-icon-btn {
        width: 36px;
        height: 36px;
        flex: none;
        border-radius: 50%;
        border: 1px solid var(--ul-edge);
        background: var(--ul-raised);
        box-shadow: var(--ul-raised-shadow);
        color: var(--ul-ink);
        cursor: pointer;
        display: flex;
        align-items: center;
        justify-content: center;
        transition: background 0.18s ease, transform 0.18s cubic-bezier(0.22, 1, 0.36, 1);
      }

      .ul-set-icon-btn svg {
        width: 16px;
        height: 16px;
      }

      .ul-set-icon-btn:hover {
        background: var(--ul-raised-hover);
        transform: translateY(-1px);
      }

      .ul-set-icon-btn:active {
        transform: translateY(1px);
        box-shadow: var(--ul-pressed-shadow);
      }

      .ul-set-search {
        margin: 0 18px 12px;
        background-color: var(--ul-well);
        background-image: url("data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 16 16' fill='none' stroke='%23a9b3ae' stroke-width='1.6' stroke-linecap='round'%3E%3Ccircle cx='7' cy='7' r='4.5'/%3E%3Cpath d='M10.5 10.5 14 14'/%3E%3C/svg%3E");
        background-repeat: no-repeat;
        background-position: 12px 50%;
        background-size: 15px;
        box-shadow: var(--ul-well-shadow);
        border: 1px solid transparent;
        border-radius: 12px;
        padding: 10px 12px 10px 36px;
        color: var(--ul-ink);
        font: inherit;
        font-size: 13px;
        outline: none;
      }

      .ul-set-search::placeholder {
        color: rgba(236, 242, 239, 0.45);
      }

      .ul-set-search:focus,
      .ul-set-text:focus,
      .ul-set-json:focus,
      .ul-set-select:focus {
        border-color: rgba(30, 215, 96, 0.7);
      }

      .ul-set-viewport {
        position: relative;
        flex: 1;
        overflow: hidden;
        border-top: 1px solid rgba(0, 0, 0, 0.35);
        box-shadow: inset 0 1px 0 rgba(255, 255, 255, 0.04);
      }

      .ul-set-page {
        position: absolute;
        inset: 0;
        overflow-y: auto;
        padding: 14px 18px 24px;
        display: flex;
        flex-direction: column;
        gap: 12px;
        scrollbar-width: thin;
        scrollbar-color: rgba(255, 255, 255, 0.18) transparent;
      }

      .ul-set-intro {
        margin: 0;
        font-size: 12.5px;
        line-height: 1.5;
        color: var(--ul-ink-2);
      }

      /* Rows sit in inset groups, like a native settings app. */
      .ul-set-group {
        flex: none;
        background: rgba(255, 255, 255, 0.035);
        border: 1px solid rgba(255, 255, 255, 0.06);
        border-radius: 16px;
        box-shadow: inset 0 1px 0 rgba(255, 255, 255, 0.04), 0 1px 0 rgba(0, 0, 0, 0.3);
        overflow: hidden;
      }

      .ul-set-group > * + * {
        border-top: 1px solid rgba(255, 255, 255, 0.06);
      }

      .ul-set-nav {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: 12px;
        width: 100%;
        text-align: left;
        padding: 13px 14px 13px 16px;
        border: none;
        background: transparent;
        color: var(--ul-ink);
        font: inherit;
        cursor: pointer;
        transition: background 0.15s ease;
      }

      .ul-set-nav:hover {
        background: rgba(255, 255, 255, 0.05);
      }

      .ul-set-nav:active {
        background: rgba(255, 255, 255, 0.08);
      }

      .ul-set-nav-text {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .ul-set-nav-title {
        font-size: 14px;
        font-weight: 650;
      }

      .ul-set-chev {
        font-size: 22px;
        line-height: 1;
        color: rgba(236, 242, 239, 0.4);
        transition: transform 0.18s ease, color 0.18s ease;
      }

      .ul-set-nav:hover .ul-set-chev {
        color: var(--ul-ink);
        transform: translateX(2px);
      }

      .ul-set-row {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: 14px;
        padding: 12px 14px 12px 16px;
      }

      .ul-set-label {
        font-size: 13.5px;
        font-weight: 600;
        min-width: 0;
      }

      .ul-set-desc,
      .ul-set-crumb {
        display: block;
        font-size: 11.5px;
        font-weight: 500;
        line-height: 1.4;
        color: var(--ul-ink-2);
        margin-top: 2px;
      }

      .ul-set-crumb {
        color: rgba(30, 215, 96, 0.85);
      }

      .ul-set-ctl {
        display: flex;
        align-items: center;
        gap: 8px;
        flex: none;
      }

      .ul-set-ctl input[type="range"] {
        width: 150px;
      }

      .ul-set-val {
        min-width: 72px;
        font-size: 12px;
        color: var(--ul-ink-2);
        text-align: right;
        font-variant-numeric: tabular-nums;
      }

      .ul-set-select,
      .ul-set-text {
        background: var(--ul-well);
        box-shadow: var(--ul-well-shadow);
        border: 1px solid transparent;
        border-radius: 10px;
        padding: 8px 10px;
        color: var(--ul-ink);
        font: inherit;
        font-size: 12.5px;
        outline: none;
        max-width: 220px;
      }

      .ul-set-select option {
        background: #1b1d22;
      }

      .ul-set-color {
        width: 42px;
        height: 30px;
        padding: 3px;
        border: 1px solid var(--ul-edge);
        border-radius: 9px;
        background: var(--ul-raised);
        box-shadow: var(--ul-raised-shadow);
        cursor: pointer;
      }

      .ul-switch {
        width: 44px;
        height: 26px;
        flex: none;
        border-radius: 999px;
        border: none;
        background: rgba(0, 0, 0, 0.35);
        box-shadow: inset 0 2px 4px rgba(0, 0, 0, 0.45), inset 0 -1px 0 rgba(255, 255, 255, 0.06);
        position: relative;
        cursor: pointer;
        transition: background 0.2s ease, box-shadow 0.2s ease;
      }

      .ul-switch::after {
        content: "";
        position: absolute;
        top: 3px;
        left: 3px;
        width: 20px;
        height: 20px;
        border-radius: 50%;
        background: radial-gradient(circle at 50% 30%, #ffffff, #d9dfdc);
        box-shadow: 0 1px 2px rgba(0, 0, 0, 0.4), 0 3px 8px -2px rgba(0, 0, 0, 0.45);
        transition: transform 0.22s cubic-bezier(0.22, 1, 0.36, 1);
      }

      .ul-switch[aria-checked="true"] {
        background: linear-gradient(180deg, #1ec95a, #17a64a);
        box-shadow: inset 0 2px 4px rgba(0, 0, 0, 0.25), 0 0 12px -2px rgba(30, 215, 96, 0.5);
      }

      .ul-switch[aria-checked="true"]::after {
        transform: translateX(18px);
      }

      .ul-set-reset {
        width: 26px;
        height: 26px;
        border-radius: 50%;
        border: none;
        background: transparent;
        color: rgba(236, 242, 239, 0.5);
        font-size: 14px;
        cursor: pointer;
      }

      .ul-set-reset:hover {
        color: var(--ul-ink);
        background: rgba(255, 255, 255, 0.1);
      }

      .ul-set-actions {
        display: flex;
        flex-wrap: wrap;
        gap: 8px;
      }

      .ul-set-json {
        width: 100%;
        min-height: 300px;
        box-sizing: border-box;
        resize: vertical;
        background: var(--ul-well);
        box-shadow: var(--ul-well-shadow);
        border: 1px solid transparent;
        border-radius: 14px;
        padding: 12px;
        color: var(--ul-ink);
        font: 12px/1.5 "Cascadia Code", Consolas, monospace;
        outline: none;
      }

      .ul-set-danger {
        color: #ff9b9b;
        border-color: rgba(255, 107, 107, 0.35);
      }

      .ul-btn-primary {
        background: linear-gradient(180deg, #2be26f, var(--ul-accent-deep));
        border-color: rgba(30, 215, 96, 0.6);
        color: #04140a;
        box-shadow: inset 0 1px 0 rgba(255, 255, 255, 0.35), 0 1px 2px rgba(0, 0, 0, 0.35), 0 8px 20px -8px rgba(30, 215, 96, 0.55);
      }

      .ul-btn-primary:hover {
        background: linear-gradient(180deg, #46ea83, #1aae50);
      }
    `;
    document.head.appendChild(style);
  }

  // ============================================================================
  // DOM CREATION
  // ============================================================================
  let overlayEl, bgArtEl, coverEl, titleEl, artistEl, badgeEl, scrollEl;
  let modalEl;

  function createUI() {
    injectStyles();

    overlayEl = document.createElement("div");
    overlayEl.id = "upgraded-lyrics-overlay";
    overlayEl.innerHTML = `
      <div class="ul-bg-art"></div>
      <div class="ul-bg-vignette"></div>
      <div id="ul-potato-layer"></div>
      <div class="ul-topbar">
        <div class="ul-brand">
          <span class="ul-brand-name"><span class="ul-brand-mark"><svg viewBox="0 0 16 16" fill="currentColor" aria-hidden="true"><path d="M13.5 1.5a1.5 1.5 0 0 1 1.5 1.5v7.5a2.5 2.5 0 1 1-1.5-2.29V4.56l-7 1.75v6.19a2.5 2.5 0 1 1-1.5-2.29V4.5a1.5 1.5 0 0 1 1.14-1.45l7-1.75a1.5 1.5 0 0 1 .36-.05z"/></svg></span>Upgraded Lyrics</span>
          <span class="ul-badge" id="ul-sync-badge" data-state="idle">Ready</span>
        </div>
        <div class="ul-actions">
          <button class="ul-btn ul-icon-only" id="ul-close-overlay" title="Close (Esc)" aria-label="Close lyrics"><svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" aria-hidden="true"><path d="M4 4l8 8M12 4l-8 8"/></svg></button>
        </div>
      </div>
      <div class="ul-main">
        <div class="ul-track-panel">
          <div class="ul-cover-wrap"><img class="ul-cover" id="ul-cover" src="" alt="Album cover" /></div>
          <div class="ul-track-meta">
            <div class="ul-track-title" id="ul-track-title">No track playing</div>
            <div class="ul-track-artist" id="ul-track-artist"></div>
          </div>
          <div class="ul-controls">
            <button class="ul-ctrl-btn" id="ul-prev-btn" title="Previous" aria-label="Previous">${CTRL_ICONS.prev}</button>
            <button class="ul-ctrl-btn play" id="ul-play-btn" title="Play / Pause" aria-label="Play">${CTRL_ICONS.play}</button>
            <button class="ul-ctrl-btn" id="ul-next-btn" title="Next" aria-label="Next">${CTRL_ICONS.next}</button>
          </div>
          <label class="ul-timing-wrap" title="Positive = earlier, Negative = later">
            <span>Sync</span>
            <input type="range" id="ul-timing-slider" min="-1500" max="1500" step="50" />
            <span id="ul-timing-val">+250ms</span>
          </label>
          <label class="ul-timing-wrap" title="How strongly the instrumental dots pulse to the music">
            <span>Beat</span>
            <input type="range" id="ul-beat-slider" min="0" max="100" step="5" />
            <span id="ul-beat-val">60%</span>
          </label>
          <div class="ul-panel-actions">
            <button class="ul-btn" id="ul-open-settings"><svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" aria-hidden="true"><circle cx="8" cy="8" r="2.2"/><path d="M8 1.5v1.8M8 12.7v1.8M14.5 8h-1.8M3.3 8H1.5M12.6 3.4l-1.3 1.3M4.7 11.3l-1.3 1.3M12.6 12.6l-1.3-1.3M4.7 4.7 3.4 3.4" stroke-linecap="round"/></svg>Settings</button>
            <button class="ul-btn" id="ul-edit-song" title="Search with another title or artist, and set this song's sync"><svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linejoin="round" aria-hidden="true"><path d="M10.5 2.5l3 3L6 13H3v-3z"/></svg>Edit song</button>
            <button class="ul-btn" id="ul-refresh-lyrics"><svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M13.5 8a5.5 5.5 0 1 1-1.6-3.9"/><path d="M13.5 2.5v3.2h-3.2"/></svg>Refresh</button>
          </div>
          <div class="ul-song-edit" id="ul-song-edit" hidden>
            <input type="text" id="ul-edit-title" placeholder="Title" aria-label="Title" spellcheck="false" />
            <input type="text" id="ul-edit-artist" placeholder="Artist" aria-label="Artist" spellcheck="false" />
            <label class="ul-timing-wrap" title="This song only, on top of the Sync slider. Positive = earlier">
              <span>Song</span>
              <input type="range" id="ul-song-slider" min="-3000" max="3000" step="50" />
              <span id="ul-song-val">+0ms</span>
            </label>
            <div class="ul-panel-actions">
              <button class="ul-btn" id="ul-edit-ttml" title="Use your own timed lyrics (.ttml) for this song">Add TTML</button>
              <button class="ul-btn" id="ul-edit-ttml-remove" hidden>Remove TTML</button>
              <input type="file" id="ul-edit-ttml-file" accept=".ttml,.xml,application/ttml+xml" hidden />
            </div>
            <div class="ul-panel-actions">
              <button class="ul-btn" id="ul-edit-save">Search</button>
              <button class="ul-btn" id="ul-edit-reset">Reset song</button>
            </div>
          </div>
        </div>
        <div class="ul-lyrics-scroll" id="ul-lyrics-scroll"></div>
      </div>
    `;
    document.body.appendChild(overlayEl);

    bgArtEl = overlayEl.querySelector(".ul-bg-art");
    coverEl = overlayEl.querySelector("#ul-cover");
    const showCover = () => coverEl.classList.remove("swapping");
    coverEl.addEventListener("load", showCover);
    coverEl.addEventListener("error", showCover);
    titleEl = overlayEl.querySelector("#ul-track-title");
    artistEl = overlayEl.querySelector("#ul-track-artist");
    badgeEl = overlayEl.querySelector("#ul-sync-badge");
    scrollEl = overlayEl.querySelector("#ul-lyrics-scroll");

    overlayEl.querySelector("#ul-close-overlay").addEventListener("click", closeOverlay);
    overlayEl.querySelector("#ul-refresh-lyrics").addEventListener("click", () => {
      currentTrackUri = null;
      loadCurrentTrackLyrics();
    });
    overlayEl.querySelector("#ul-open-settings").addEventListener("click", openSettingsModal);

    // Edit song: the title and artist the sources search for, and this song's own sync, saved per song.
    const songEditEl = overlayEl.querySelector("#ul-song-edit");
    const editTitle = overlayEl.querySelector("#ul-edit-title");
    const editArtist = overlayEl.querySelector("#ul-edit-artist");
    const songSlider = overlayEl.querySelector("#ul-song-slider");
    const songVal = overlayEl.querySelector("#ul-song-val");
    const ttmlFile = overlayEl.querySelector("#ul-edit-ttml-file");
    const ttmlRemove = overlayEl.querySelector("#ul-edit-ttml-remove");
    const showSongOffset = (v) => {
      songVal.textContent = `${v >= 0 ? "+" : ""}${v}ms`;
      paintRange(songSlider);
    };
    fillSongEdit = () => {
      const t = getTrackInfo();
      const fix = getTrackOverride(t?.uri);
      editTitle.value = fix.title || "";
      editArtist.value = fix.artist || "";
      editTitle.placeholder = t?.origTitle || "Title";
      editArtist.placeholder = t?.origArtists || "Artist";
      songSlider.value = String(fix.offsetMs || 0);
      showSongOffset(fix.offsetMs || 0);
      ttmlRemove.hidden = !t || localStorage.getItem(TRACK_TTML_PREFIX + t.uri) === null;
    };
    const searchAgain = () => {
      lyricsCache.delete(currentTrackUri);
      sourceResults.delete(currentTrackUri);
      currentTrackUri = null;
      loadCurrentTrackLyrics();
    };
    overlayEl.querySelector("#ul-edit-song").addEventListener("click", () => {
      songEditEl.hidden = !songEditEl.hidden;
      if (!songEditEl.hidden) fillSongEdit();
    });
    songSlider.addEventListener("input", () => {
      songOffsetMs = Number(songSlider.value);
      setTrackOverride(currentTrackUri, { offsetMs: songOffsetMs });
      showSongOffset(songOffsetMs);
      resetWordAnimations(); // reschedule with the new offset
    });
    const saveSongEdit = () => {
      setTrackOverride(getTrackInfo()?.uri, { title: editTitle.value.trim(), artist: editArtist.value.trim() });
      searchAgain();
    };
    overlayEl.querySelector("#ul-edit-save").addEventListener("click", saveSongEdit);
    for (const input of [editTitle, editArtist])
      input.addEventListener("keydown", (e) => e.key === "Enter" && saveSongEdit());
    const ttmlBtn = overlayEl.querySelector("#ul-edit-ttml");
    const ttmlProblem = (msg) => { // on the button: UBAR has no notification toasts
      ttmlBtn.textContent = msg;
      setTimeout(() => (ttmlBtn.textContent = "Add TTML"), 3000);
    };
    ttmlBtn.addEventListener("click", () => ttmlFile.click());
    ttmlFile.addEventListener("change", async () => {
      const uri = getTrackInfo()?.uri;
      const text = await ttmlFile.files[0]?.text();
      ttmlFile.value = ""; // the same file can be picked again
      if (!uri || !text) return;
      if (!parseTtml(text, "richsync")?.lines?.length) {
        ttmlProblem("No timed lyrics in that file");
        return;
      }
      try {
        localStorage.setItem(TRACK_TTML_PREFIX + uri, text);
      } catch (_) {
        ttmlProblem("Storage full: file not saved");
        return;
      }
      fillSongEdit();
      searchAgain();
    });
    ttmlRemove.addEventListener("click", () => {
      localStorage.removeItem(TRACK_TTML_PREFIX + getTrackInfo()?.uri);
      fillSongEdit();
      searchAgain();
    });
    overlayEl.querySelector("#ul-edit-reset").addEventListener("click", () => {
      localStorage.removeItem(TRACK_TTML_PREFIX + getTrackInfo()?.uri);
      setTrackOverride(getTrackInfo()?.uri, { title: "", artist: "", offsetMs: 0 });
      songOffsetMs = 0;
      fillSongEdit();
      searchAgain();
    });

    overlayEl.querySelector("#ul-prev-btn").addEventListener("click", () => Spicetify.Player.back());
    overlayEl.querySelector("#ul-next-btn").addEventListener("click", () => Spicetify.Player.next());
    const playBtn = overlayEl.querySelector("#ul-play-btn");
    const updatePlayBtn = () => {
      const playing = isTrackPlaying();
      playBtn.innerHTML = playing ? CTRL_ICONS.pause : CTRL_ICONS.play;
      playBtn.setAttribute("aria-label", playing ? "Pause" : "Play");
    };
    playBtn.addEventListener("click", () => {
      Spicetify.Player.togglePlay();
      setTimeout(updatePlayBtn, 50);
    });
    Spicetify.Player.addEventListener("onplaypause", () => {
      // Let Spicetify update Player.data before reading the new pause state.
      setTimeout(() => {
        const playing = isTrackPlaying();
        setLyricsAnimationsPlaying(playing);
        updatePlayBtn();
      }, 0);
    });
    updatePlayBtn();

    const timingSlider = overlayEl.querySelector("#ul-timing-slider");
    const timingVal = overlayEl.querySelector("#ul-timing-val");
    const updateTimingLabel = (val) => {
      timingVal.textContent = `${val >= 0 ? "+" : ""}${val}ms`;
    };
    const initialOffset = getTimingOffsetMs();
    timingSlider.value = String(initialOffset);
    updateTimingLabel(initialOffset);
    timingSlider.addEventListener("input", () => {
      const val = Number(timingSlider.value);
      localStorage.setItem(STORAGE_KEYS.TIMING_OFFSET, String(val));
      updateTimingLabel(val);
      resetWordAnimations(); // reschedule with the new offset
    });

    const beatSlider = overlayEl.querySelector("#ul-beat-slider");
    const beatVal = overlayEl.querySelector("#ul-beat-val");
    beatSlider.value = String(getBeatSensitivity());
    beatVal.textContent = `${beatSlider.value}%`;
    beatSlider.addEventListener("input", () => {
      localStorage.setItem(STORAGE_KEYS.BEAT_SENSITIVITY, beatSlider.value);
      beatVal.textContent = `${beatSlider.value}%`;
    });
    syncHeaderSliders = () => {
      timingSlider.value = String(getTimingOffsetMs());
      updateTimingLabel(getTimingOffsetMs());
      beatSlider.value = String(getBeatSensitivity());
      beatVal.textContent = `${beatSlider.value}%`;
      paintRange(timingSlider);
      paintRange(beatSlider);
    };
    syncHeaderSliders();
    overlayEl.addEventListener("input", (e) => {
      if (e.target.type === "range") paintRange(e.target);
    });

    // Cover tilts toward the pointer (hover only, transform only; skipped with reduced motion).
    const coverWrap = overlayEl.querySelector(".ul-cover-wrap");
    const reducedMotionQuery = window.matchMedia?.("(prefers-reduced-motion: reduce)");
    coverWrap.addEventListener("pointermove", (e) => {
      if (S("reduceMotion") || reducedMotionQuery?.matches) return;
      const r = coverWrap.getBoundingClientRect();
      const x = (e.clientX - r.left) / r.width;
      const y = (e.clientY - r.top) / r.height;
      coverWrap.classList.add("tilting");
      coverWrap.style.setProperty("--ul-tilt-x", `${((0.5 - y) * 10).toFixed(2)}deg`);
      coverWrap.style.setProperty("--ul-tilt-y", `${((x - 0.5) * 12).toFixed(2)}deg`);
      coverWrap.style.setProperty("--ul-glint-x", `${(x * 100).toFixed(1)}%`);
      coverWrap.style.setProperty("--ul-glint-y", `${(y * 100).toFixed(1)}%`);
    });
    coverWrap.addEventListener("pointerleave", () => {
      coverWrap.classList.remove("tilting");
      coverWrap.style.setProperty("--ul-tilt-x", "0deg");
      coverWrap.style.setProperty("--ul-tilt-y", "0deg");
    });

    scrollEl.addEventListener("wheel", () => {
      userScrolling = true;
      clearTimeout(userScrollTimeout);
      userScrollTimeout = setTimeout(() => {
        userScrolling = false;
      }, S("manualPauseSec") * 1000);
    });

    // Settings menu (drill-down pages; see SETTINGS)
    modalEl = document.createElement("div");
    modalEl.id = "ul-settings-modal";
    modalEl.innerHTML = `
      <div class="ul-set-card" role="dialog" aria-modal="true" aria-label="Upgraded Lyrics settings">
        <div class="ul-set-head">
          <button class="ul-set-icon-btn" id="ul-set-back" aria-label="Back"><svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M10 3.5 5.5 8l4.5 4.5"/></svg></button>
          <div class="ul-set-titles">
            <div class="ul-set-crumbs" id="ul-set-crumbs"></div>
            <h3 class="ul-set-title" id="ul-set-title">Settings</h3>
          </div>
          <button class="ul-set-icon-btn" id="ul-set-close" aria-label="Close settings"><svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" aria-hidden="true"><path d="M4 4l8 8M12 4l-8 8"/></svg></button>
        </div>
        <input class="ul-set-search" id="ul-set-search" type="search" placeholder="Search settings" aria-label="Search settings" />
        <div class="ul-set-viewport" id="ul-set-viewport"></div>
      </div>
    `;
    document.body.appendChild(modalEl);

    settingsViewport = modalEl.querySelector("#ul-set-viewport");
    settingsTitleEl = modalEl.querySelector("#ul-set-title");
    settingsCrumbsEl = modalEl.querySelector("#ul-set-crumbs");
    settingsBackBtn = modalEl.querySelector("#ul-set-back");
    settingsSearchEl = modalEl.querySelector("#ul-set-search");
    settingsBackBtn.addEventListener("click", settingsBack);
    modalEl.querySelector("#ul-set-close").addEventListener("click", () => modalEl.classList.remove("open"));
    modalEl.addEventListener("click", (e) => {
      if (e.target === modalEl) modalEl.classList.remove("open"); // click outside the card
    });
    settingsSearchEl.addEventListener("input", () => showSettingsSearch(settingsSearchEl.value));

    // Hide the cursor after it sits still (Settings > Behaviour > Mouse and keyboard).
    let cursorTimer = null;
    overlayEl.addEventListener("mousemove", () => {
      overlayEl.classList.remove("ul-cursor-hidden");
      clearTimeout(cursorTimer);
      if (S("hideCursor")) {
        cursorTimer = setTimeout(() => overlayEl.classList.add("ul-cursor-hidden"), S("hideCursorSec") * 1000);
      }
    });

    applyAllSettings();

    document.addEventListener("keydown", (e) => {
      if (e.key === "Escape") {
        if (modalEl.classList.contains("open")) {
          // Escape steps out: clear search, then go up a level, then close.
          if (settingsSearchEl.value) {
            settingsSearchEl.value = "";
            showSettingsPage(0);
          } else if (!settingsBack()) {
            modalEl.classList.remove("open");
          }
        } else if (isOpen && S("escCloses")) {
          closeOverlay();
        }
        return;
      }
      // Opt-in shortcuts (Settings > Behaviour > Mouse and keyboard > Keyboard > Shortcuts).
      if (!isOpen || modalEl.classList.contains("open") || !S("kbShortcuts")) return;
      if (e.ctrlKey || e.altKey || e.metaKey || e.target?.closest?.("input, textarea, select")) return;
      if (e.code === "Space" && S("kbSpace")) {
        e.preventDefault();
        Spicetify.Player.togglePlay();
      } else if ((e.key === "ArrowLeft" || e.key === "ArrowRight") && S("kbArrows")) {
        e.preventDefault();
        const step = (e.shiftKey ? S("kbFineStep") : S("kbSeekStep")) * 1000;
        Spicetify.Player.seek(Math.max(0, Spicetify.Player.getProgress() + (e.key === "ArrowRight" ? step : -step)));
      } else if ((e.key === "[" || e.key === "]") && S("kbNudge")) {
        e.preventDefault();
        setSetting("timingOffset", getTimingOffsetMs() + (e.key === "]" ? 1 : -1) * S("kbNudgeStep"));
      }
    });
  }

  function openSettingsModal() {
    settingsStack = [SETTINGS_TREE, SETTINGS_TREE.children[0]]; // opens on Quick settings; Back = full menu
    settingsSearchEl.value = "";
    showSettingsPage(0);
    modalEl.classList.add("open");
  }

  // ============================================================================
  // LYRICS FETCHING & NORMALIZATION
  // ============================================================================
  function getTrackInfo() {
    const data = Spicetify.Player.data;
    if (!data || !data.item) return null;
    const item = data.item;
    const uri = item.uri || "";
    const id = uri.split(":").pop();
    const origTitle = item.name || "Unknown Title";
    const origArtists = (item.artists || []).map((a) => a.name).join(", ");
    const fix = getTrackOverride(uri);
    const title = fix.title || origTitle;
    const artists = fix.artist || origArtists;
    const album = item.album?.name || "";
    const durationSec = item.duration?.milliseconds
      ? Math.round(item.duration.milliseconds / 1000)
      : null;
    const images = item.album?.images || [];
    const cover = images[0]?.url || item.metadata?.image_xlarge_url || "";
    return { uri, id, title, artists, album, durationSec, cover, origTitle, origArtists };
  }
  
  function getQueuedTrackInfo(queueEntry) {
    const item = queueEntry?.contextTrack;
    if (!item?.uri) return null;

    const metadata = item.metadata || {};

    return {
      uri: item.uri,
      id: item.uri.split(":").pop(),
      title: metadata.title || "Unknown Title",
      artists: metadata.artist_name || "",
      album: metadata.album_title || "",
      durationSec: metadata.duration
        ? Math.round(Number(metadata.duration) / 1000)
        : null,
      cover: metadata.image_xlarge_url || "",
    };
  }
  
  
  async function preloadNextTrackLyrics() {
    if (!S("preload")) return;
    const queueEntry = Spicetify.Queue?.nextTracks?.[0];
    const track = getQueuedTrackInfo(queueEntry);

    if (!track) return;
    if (lyricsCache.has(track.uri)) return;
    if (preloadPromises.has(track.uri)) return;

    console.log("[Upgraded Lyrics] Preloading:", track.title);
    const promise = fetchLyricsForTrack(track);
    preloadPromises.set(track.uri, promise);

    try {
      const lyrics = await promise;

      // Skip caching if loadCurrentTrackLyrics already took this request over.
      if (preloadPromises.get(track.uri) === promise && lyrics?.lines?.length) {
        lyricsCache.set(track.uri, lyrics);
        console.log("[Upgraded Lyrics] Cached:", track.title);
      }
    } catch (err) {
      console.warn("[Upgraded Lyrics] Preload failed:", track.title, err);
    } finally {
      if (preloadPromises.get(track.uri) === promise) preloadPromises.delete(track.uri);
    }
  }

  function parseLrc(lrcText) {
    if (!lrcText || typeof lrcText !== "string") return [];
    const lines = [];
    const regex = /\[(\d{1,2}):(\d{2})(?:\.(\d{1,3}))?\]\s*(.*)/;
    for (const rawLine of lrcText.split(/\r?\n/)) {
      const match = regex.exec(rawLine.trim());
      if (!match) continue;
      const min = parseInt(match[1], 10);
      const sec = parseInt(match[2], 10);
      const frac = match[3] ? match[3].padEnd(3, "0").slice(0, 3) : "000";
      const ms = min * 60000 + sec * 1000 + parseInt(frac, 10);
      const text = match[4].trim();
      if (text) {
        lines.push({ startTimeMs: ms, text });
      } else if (lines.length) {
        // A blank timestamp ends the previous line; used to spot instrumental breaks.
        lines[lines.length - 1].endTimeMs = ms;
      }
    }
    return lines;
  }

  function normalizeLyricsResponse(raw) {
    if (!raw) return null;
    const body = raw.Body || raw;

    const num = (val) => {
      const n = Number(val ?? 0);
      return Number.isFinite(n) ? n : 0;
    };

    // Background-vocal row for a line, or undefined when there is none.
    const makeBackground = (bgWords) =>
      bgWords.length
        ? {
            startTimeMs: Math.min(...bgWords.map((w) => w.startTimeMs)),
            endTimeMs: Math.max(...bgWords.map((w) => w.endTimeMs)),
            words: bgWords,
          }
        : undefined;

    // Only lay out by singer when a second singer actually appears.
    const clearSingersUnlessDuet = (lines) => {
      if (!lines.some((l) => l.singer === 2)) lines.forEach((l) => { l.singer = 0; });
      return lines;
    };

    // Spicy Lyrics API uses seconds (e.g. 7.357), while some APIs use ms.
    // Decide the unit once per response from the latest timestamp, not per value.
    // shortcut: a whole song shorter than 10 s sent in ms reads as seconds, upgrade if such tracks matter.
    const toMsInPlace = (lines) => {
      let max = 0;
      const timedWords = (l) => [...(l.words || []), ...(l.bg?.words || [])];
      for (const l of lines) {
        max = Math.max(max, l.startTimeMs ?? 0, l.endTimeMs ?? 0);
        for (const w of timedWords(l)) max = Math.max(max, w.startTimeMs, w.endTimeMs);
      }
      const factor = max < 10000 ? 1000 : 1;
      const conv = (n) => (typeof n === "number" ? Math.round(n * factor) : n);
      for (const l of lines) {
        l.startTimeMs = conv(l.startTimeMs);
        l.endTimeMs = conv(l.endTimeMs);
        if (l.bg) {
          l.bg.startTimeMs = conv(l.bg.startTimeMs);
          l.bg.endTimeMs = conv(l.bg.endTimeMs);
        }
        for (const w of timedWords(l)) {
          w.startTimeMs = conv(w.startTimeMs);
          w.endTimeMs = conv(w.endTimeMs);
        }
      }
      return lines;
    };

    // 1. Syllable-synced format (Spicy Lyrics Body.Type === "Syllable" & Body.Content)
    const syllableLines =
      body?.Content ||
      body?.syllables ||
      body?.syllable ||
      (Array.isArray(body?.lines) && body.lines[0]?.words ? body.lines : null);

    if (
      Array.isArray(syllableLines) &&
      syllableLines.length > 0 &&
      (syllableLines[0].Syls || syllableLines[0].Lead || syllableLines[0].words || syllableLines[0].Syllables)
    ) {
      const lines = syllableLines.map((line) => {
        const rawWords = line.Syls || line.Lead?.Syllables || line.Syllables || line.words || [];
        const toWord = (w) => ({
          text: w.Text ?? w.text ?? w.word ?? "",
          startTimeMs: num(w.StartTime ?? w.startTimeMs ?? w.start),
          endTimeMs: num(w.EndTime ?? w.endTimeMs ?? w.end),
          isPartOfWord: Boolean(w.IsPartOfWord ?? w.isPartOfWord),
        });
        const words = rawWords.map(toWord);
        // Spicy: Background = [{ Syllables, StartTime, EndTime }] backing vocals.
        const bgWords = (line.Background || []).flatMap((b) => b.Syllables || []).map(toWord);
        const startTimeMs = num(line.StartTime ?? line.startTimeMs ?? words[0]?.startTimeMs);
        const endRaw = line.EndTime ?? line.endTimeMs ?? words[words.length - 1]?.endTimeMs;
        const endTimeMs = endRaw == null ? null : num(endRaw);
        return {
          startTimeMs,
          endTimeMs,
          words,
          text: line.Text ?? words.map((w) => w.text).join(""),
          singer: line.OppositeAligned ? 2 : 1, // OppositeAligned = second singer
          bg: makeBackground(bgWords),
        };
      });
      toMsInPlace(lines);
      for (const l of lines) l.endTimeMs ??= l.startTimeMs + 3000;
      return { type: "syllable", lines: clearSingersUnlessDuet(lines) };
    }

    // 2. Line-synced format
    const lineArray = body?.Content || body?.lines || body?.Lines || (Array.isArray(body) ? body : null);
    if (Array.isArray(lineArray) && lineArray.length > 0 && typeof lineArray[0] === "object") {
      const lines = lineArray.map((l) => ({
        startTimeMs: num(l.startTimeMs ?? l.StartTime ?? l.time),
        text: l.words ?? l.Text ?? l.text ?? "",
        singer: l.OppositeAligned ? 2 : 1,
      }));
      return { type: "line", lines: clearSingersUnlessDuet(toMsInPlace(lines)) };
    }

    // 3. Static / plain text format
    const staticText = body?.lyrics || body?.Static || body?.text || (typeof body?.Content === "string" ? body.Content : null);
    if (typeof staticText === "string" && staticText.trim().length > 0) {
      const lines = staticText
        .split(/\r?\n/)
        .filter((l) => l.trim().length > 0)
        .map((text) => ({ startTimeMs: null, text }));
      return { type: "static", lines };
    }

    return null;
  }


function parseTtmlTime(value) {
  if (!value) return null;

  const v = String(value).trim();

  // HH:MM:SS.mmm
  const fullClock = /^(\d+):(\d{2}):(\d{2})(?:\.(\d+))?$/.exec(v);

  if (fullClock) {
    const hours = Number(fullClock[1]);
    const minutes = Number(fullClock[2]);
    const seconds = Number(fullClock[3]);
    const fraction = fullClock[4] ? Number(`0.${fullClock[4]}`) : 0;

    return Math.round(
      (hours * 3600 + minutes * 60 + seconds + fraction) * 1000
    );
  }

  // MM:SS.mmm (e.g. 0:13.166)
  const shortClock = /^(\d+):(\d{2})(?:\.(\d+))?$/.exec(v);

  if (shortClock) {
    const minutes = Number(shortClock[1]);
    const seconds = Number(shortClock[2]);
    const fraction = shortClock[3] ? Number(`0.${shortClock[3]}`) : 0;

    return Math.round((minutes * 60 + seconds + fraction) * 1000);
  }

  // Offset timestamps: 13.166s, 500ms, 2m, 1h
  const offset = /^(\d+(?:\.\d+)?)(ms|s|m|h)$/.exec(v);

  if (offset) {
    const amount = Number(offset[1]);
    const multiplier = {
      ms: 1,
      s: 1000,
      m: 60000,
      h: 3600000
    }[offset[2]];

    return Math.round(amount * multiplier);
  }

  return null;
}


  function parseTtml(ttml, syncType) {
    if (typeof ttml !== "string" || !ttml.trim()) return null;

    const xml = new DOMParser().parseFromString(ttml, "application/xml");
    if (xml.querySelector("parsererror")) return null;

    const paragraphs = Array.from(xml.getElementsByTagNameNS("*", "p"));
    if (paragraphs.length === 0) return null;

    const lines = [];
    // ttm:agent -> singer number in order of first appearance (1 left, 2 right, 3+ centre).
    const singerOrder = new Map();
    for (const paragraph of paragraphs) {
      const paragraphStart = parseTtmlTime(paragraph.getAttribute("begin")) ?? 0;
      const agent =
        paragraph.getAttributeNS("http://www.w3.org/ns/ttml#metadata", "agent") ||
        paragraph.getAttribute("ttm:agent");
      if (agent && !singerOrder.has(agent)) singerOrder.set(agent, singerOrder.size + 1);
      const singer = agent ? Math.min(3, singerOrder.get(agent)) : 0;
      const paragraphEnd = parseTtmlTime(paragraph.getAttribute("end"));
      const words = [];
      const bgWords = []; // spans inside ttm:role="x-bg" (backing vocals)

      // TTML has no part-of-word tag: whitespace between spans is a word break, and a
      // span followed directly by another element ("read</span><span>ing") is the
      // same word.
      function joinsNextSyllable(span) {
        for (let node = span; node && node !== paragraph; node = node.parentNode) {
          const next = node.nextSibling;
          if (next) return next.nodeType === Node.ELEMENT_NODE;
        }
        return false;
      }

      function collectTimedSpans(parent, parentStart, inBackground) {
        for (const child of Array.from(parent.children || [])) {
          const role =
            child.getAttributeNS?.("http://www.w3.org/ns/ttml#metadata", "role") ||
            child.getAttribute?.("ttm:role");
          const childInBackground = inBackground || role === "x-bg";
          const childStartValue = parseTtmlTime(child.getAttribute?.("begin"));
          const childEndValue = parseTtmlTime(child.getAttribute?.("end"));
          const childStart = childStartValue === null ? parentStart : childStartValue;
          const nestedSpans = Array.from(child.children || []).some(
            (element) => element.localName?.toLowerCase() === "span"
          );

          if (child.localName?.toLowerCase() === "span" && nestedSpans) {
            collectTimedSpans(child, childStart, childInBackground);
          } else if (child.localName?.toLowerCase() === "span") {
            const rawText = (child.textContent || "").replace(/\s+/g, " ");
            const text = rawText.trim();
            if (text) {
              const startTimeMs = childStart;
              const endTimeMs = childEndValue === null
                ? startTimeMs + 400
                : childEndValue;
              (childInBackground ? bgWords : words).push({
                text,
                startTimeMs,
                endTimeMs: Math.max(startTimeMs + 1, endTimeMs),
                isPartOfWord: !rawText.endsWith(" ") && joinsNextSyllable(child),
              });
            }
          }
        }
      }

      collectTimedSpans(paragraph, paragraphStart, false);
      // A line that is only backing vocals is shown as a normal line.
      if (!words.length && bgWords.length) words.push(...bgWords.splice(0));
      const text = (paragraph.textContent || "").replace(/\s+/g, " ").trim();
      if (!text) continue;

      if (syncType === "richsync" && words.length > 0) {
        words.sort((a, b) => a.startTimeMs - b.startTimeMs);
        bgWords.sort((a, b) => a.startTimeMs - b.startTimeMs);
        lines.push({
          startTimeMs: paragraphStart || words[0].startTimeMs,
          endTimeMs: paragraphEnd ?? words[words.length - 1].endTimeMs,
          words,
          text,
          singer,
          bg: bgWords.length
            ? {
                startTimeMs: bgWords[0].startTimeMs,
                endTimeMs: Math.max(...bgWords.map((w) => w.endTimeMs)),
                words: bgWords,
              }
            : undefined,
        });
      } else {
        lines.push({
          startTimeMs: paragraphStart,
          endTimeMs: paragraphEnd,
          text,
          singer,
        });
      }
    }
    if (singerOrder.size < 2) lines.forEach((line) => { line.singer = 0; });

    if (!lines.length) return null;
    return {
      type: syncType === "richsync" && lines.some((line) => line.words?.length) ? "syllable" : "line",
      lines,
    };
  }

  async function fetchUnisonLyrics(track) {
    if (!track.id) return null;

    const baseUrl = "https://unison.betterlyrics.org/lyrics";
    const lookups = [];
    // Only Spotify tracks have an id Unison can resolve (UBAR's ids are local hashes).
    if (track.uri?.startsWith("spotify:")) lookups.push(new URLSearchParams({ spotify: track.id }));
    // Metadata lookup also works if Unison's Spotify-ID resolver is unavailable. It needs an artist.
    if (track.artists) {
      const metadata = new URLSearchParams({ song: track.title, artist: track.artists });
      if (track.album) metadata.set("album", track.album);
      if (track.durationSec) metadata.set("duration", String(track.durationSec));
      lookups.push(metadata);
      // Unison matches only within ~2 s of its length: retry without it (edits, music videos, YouTube).
      if (track.durationSec) {
        const loose = new URLSearchParams(metadata);
        loose.delete("duration");
        lookups.push(loose);
      }
    }

    let data = null;
    for (const params of lookups) {
      try {
        const response = await fetch(`${baseUrl}?${params.toString()}`);
        if (!response.ok) continue;
        const body = await response.json();
        if (body?.success && body?.data?.lyrics) {
          data = body.data;
          break;
        }
      } catch (_) {
        // Try the metadata lookup if the first request fails.
      }
    }
    if (!data) return null;
    let normalized = null;
    if (data.format === "ttml") {
      normalized = parseTtml(data.lyrics, data.syncType);
    } else if (data.format === "lrc") {
      const lines = parseLrc(data.lyrics);
      if (lines.length) normalized = { type: "line", lines };
    } else if (data.format === "plain") {
      const lines = String(data.lyrics)
        .split(/\r?\n/)
        .filter((line) => line.trim())
        .map((text) => ({ startTimeMs: null, text }));
      if (lines.length) normalized = { type: "static", lines };
    }

    if (!normalized || !normalized.lines?.length) return null;
    return {
      ...normalized,
      provider: "UNISON",
      unisonAttribution: {
        videoId: data.videoId,
        submitterName: data.submitter?.displayName,
        submitterKeyId: data.submitter?.keyId,
      },
    };
  }

  async function fetchSpicyLyrics(track) {
    const apiKey = getApiKey();
    if (!apiKey) return null;

    // Straight to Spicy Lyrics; the local server never had a /v1/lyrics route.
    const data = await directJson(`https://api.spicylyrics.org/v1/lyrics/${encodeURIComponent(track.id)}`, {
      Authorization: `Bearer ${apiKey}`,
    });
    if (!data) return null;
    const normalized = normalizeLyricsResponse(data);
    if (!normalized) return null;
    return { ...normalized, provider: "SPICY LYRICS" };
  }

  async function fetchLrclib(track) {
    const params = new URLSearchParams({
      track_name: track.title,
      artist_name: track.artists,
    });
    if (track.album) params.set("album_name", track.album);
    if (track.durationSec) params.set("duration", String(track.durationSec));

    let res = await fetch(`https://lrclib.net/api/get?${params.toString()}`);
    if (!res.ok) {
      const searchParams = new URLSearchParams({
        track_name: track.title,
        artist_name: track.artists,
      });
      res = await fetch(`https://lrclib.net/api/search?${searchParams.toString()}`);
      if (!res.ok) return null;
      const list = await res.json();
      if (!Array.isArray(list) || list.length === 0) return null;
      const best = list.find((x) => x.syncedLyrics) || list[0];
      if (best?.syncedLyrics) {
        const lines = parseLrc(best.syncedLyrics);
        if (lines.length > 0) return { type: "line", lines, provider: "LRCLIB" };
      }
      if (best?.plainLyrics) {
        const lines = best.plainLyrics.split(/\r?\n/).filter((l) => l.trim()).map((text) => ({ startTimeMs: null, text }));
        if (lines.length > 0) return { type: "static", lines, provider: "LRCLIB" };
      }
      return null;
    }

    const data = await res.json();
    if (data?.syncedLyrics) {
      const lines = parseLrc(data.syncedLyrics);
      if (lines.length > 0) return { type: "line", lines, provider: "LRCLIB" };
    }
    if (data?.plainLyrics) {
      const lines = data.plainLyrics.split(/\r?\n/).filter((l) => l.trim()).map((text) => ({ startTimeMs: null, text }));
      if (lines.length > 0) return { type: "static", lines, provider: "LRCLIB" };
    }
    return null;
  }

  async function fetchLyricsOvh(track) {
    const res = await fetch(
      `https://api.lyrics.ovh/v1/${encodeURIComponent(track.artists)}/${encodeURIComponent(track.title)}`
    );
    if (!res.ok) return null;
    const data = await res.json();
    if (typeof data?.lyrics === "string" && data.lyrics.trim()) {
      const lines = data.lyrics.split(/\r?\n/).filter((l) => l.trim()).map((text) => ({ startTimeMs: null, text }));
      if (lines.length > 0) return { type: "static", lines, provider: "LYRICS.OVH" };
    }
    return null;
  }

  async function fetchCSharpServer(track) {
    const base = getApiBaseUrl().replace(/\/v1$/, "");
    const params = new URLSearchParams({
      title: track.title,
      artist: track.artists,
      album: track.album || "",
      spotifyTrackId: track.id || "",
    });
    if (track.durationSec) params.set("duration", String(track.durationSec));

    const res = await fetch(`${base}/lyrics?${params.toString()}`);
    if (!res.ok) return null;
    const data = await res.json();
    if (!Array.isArray(data?.words) || data.words.length === 0) return null;

    return karaokeToLyrics(data, (data.provider || data.source || "UBAR").toUpperCase());
  }

  // Server-style KaraokeWord list -> { type, lines }. Times in seconds; words grouped by lineIndex.
  function karaokeToLyrics(data, provider) {
    if (data.isUnsynchronized) {
      return {
        type: "static",
        provider,
        lines: data.words.map((w) => ({ startTimeMs: null, text: w.text })),
      };
    }

    if (data.isWordSynced) {
      // Group KaraokeWords into lines using w.lineIndex; isBackground words become
      // that line's backing-vocal row.
      const byLine = new Map();
      for (const w of data.words) {
        const lineIdx = w.lineIndex ?? 0;
        if (!byLine.has(lineIdx)) byLine.set(lineIdx, { words: [], bgWords: [] });
        const group = byLine.get(lineIdx);
        (w.isBackground ? group.bgWords : group.words).push({
          text: (w.text ?? "").replace(/\r?\n/g, ""),
          startTimeMs: Math.round((w.startTime ?? 0) * 1000),
          endTimeMs: Math.round((w.endTime ?? 0) * 1000),
          isPartOfWord: Boolean(w.isPartOfWord),
          singer: w.singer || 0,
        });
      }
      // QQ/KuGou carry spaces inside the syllable text (" " tokens or "word "), not as
      // isPartOfWord. Turn that into trimmed syllables + isPartOfWord so the renderer spaces them.
      const spaceSyllables = (list) => {
        if (!list.some((w) => /\s/.test(w.text))) return list;
        const out = [];
        for (const w of list) {
          if (/^\s/.test(w.text) && out.length) out[out.length - 1].isPartOfWord = false;
          if (!w.text.trim()) continue;
          out.push({ ...w, text: w.text.trim(), isPartOfWord: !/\s$/.test(w.text) });
        }
        if (out.length) out[out.length - 1].isPartOfWord = false;
        return out;
      };
      const lines = [];
      for (const group of byLine.values()) {
        if (!group.words.length) group.words.push(...group.bgWords.splice(0)); // backing-only line
        const text = group.words.map((x) => x.text).join("").trim();
        const words = spaceSyllables(group.words);
        const bgWords = spaceSyllables(group.bgWords);
        if (!words.length) continue;
        lines.push({
          startTimeMs: words[0].startTimeMs,
          endTimeMs: words[words.length - 1].endTimeMs,
          words,
          text,
          singer: words[0].singer,
          bg: bgWords.length
            ? {
                startTimeMs: bgWords[0].startTimeMs,
                endTimeMs: Math.max(...bgWords.map((x) => x.endTimeMs)),
                words: bgWords,
              }
            : undefined,
        });
      }
      return { type: "syllable", provider, lines };
    }

    return {
      type: "line",
      provider,
      lines: data.words.map((w) => ({
        startTimeMs: Math.round((w.startTime ?? 0) * 1000),
        text: w.text,
        singer: w.singer || 0,
      })),
    };
  }

  // Queries every provider in parallel. onUpdate(lyrics) fires as soon as one
  // answers and again whenever a later answer is better, so lyrics show early and
  // upgrade when a slower word-synced provider responds. Resolves with the best.
  // ---- credit stripping (begin) ----
  // Every word of a "Label: value" label must be one of these for the line to count as a credit.
  const CREDIT_WORDS = new Set((
    "lyrics lyric lyricist lyricists words word written writer writers songwriter songwriters " +
    "composer composers composed composition music arranger arrangers arranged arrangement " +
    "producer producers produced production co-producer executive mix mixed mixing mixer " +
    "master mastered mastering record recorded recording engineer engineers engineering assistant " +
    "vocal vocals backing guitar guitars bass drums drum keyboard keyboards piano synth " +
    "strings programming programmer publisher publishers published label op sp isrc original " +
    "artist artists singer title album performed performer feat featuring " +
    "作词 作詞 作曲 词 詞 曲 词曲 詞曲 编曲 編曲 制作 製作 制作人 製作人 监制 監製 混音 母带 母帶 " +
    "录音 錄音 和声 和聲 吉他 贝斯 貝斯 鼓 键盘 鍵盤 弦乐 弦樂 出品 发行 發行 企划 企劃 统筹 統籌 " +
    "演唱 原唱 翻唱 歌手 制作公司 版权 版權 " +
    "作詞者 作曲者 編曲者 歌 " +
    "작사 작곡 편곡 프로듀서 노래"
  ).split(" "));

  function isCreditLine(text, track) {
    const t = text.trim();
    const lc = t.toLowerCase();
    // "Label: value" (ASCII or full-width colon) whose label is only credit words.
    const m = t.match(/^([^:：]{1,32})[:：]\s*\S/);
    if (m) {
      const tokens = m[1].toLowerCase().replace(/\bby\b/g, " ")
        .split(/[\s\/&、,，+]+|\band\b/).filter(Boolean);
      if (tokens.length && tokens.length <= 4 && tokens.every((w) => CREDIT_WORDS.has(w))) return true;
    }
    // "Produced by X", "Lyrics and music by X"
    if (/^(lyrics|music|words|written|composed|produced|arranged|mixed|mastered|recorded)( (and|&) \w+)? by\s+\S/i.test(t)) return true;
    // Platform copyright notices (e.g. Tencent Music's)
    if (S("creditNotices") && /著作权|著作權|版权所有|未经.{0,12}许可|歌词贡献/.test(t)) return true;
    // "Song Title - Artist" header built from this track's own title
    const title = (track?.title || "").toLowerCase().trim();
    if (S("creditTitleLine") && title && lc.includes(title) && /\s[-–—]\s/.test(lc)) return true;
    return false;
  }

  // Drops credit/metadata lines from the top of the lyrics, stopping at the first sung
  // line. Lines are kept as-is (timing, syllables, singers untouched); blank lines stay.
  function stripCredits(lyrics, track) {
    if (!lyrics?.lines?.length) return lyrics;
    const textOf = (l) => (l.text ?? allWords(l).map((w) => w.text).join("")).trim();
    let end = 0;
    const scanLimit = S("creditScanLines");
    while (end < lyrics.lines.length && end < scanLimit) {
      const t = textOf(lyrics.lines[end]);
      if (t && !isCreditLine(t, track)) break;
      end++;
    }
    // Nothing removable, or everything looks like a credit (then trust the provider).
    if (end === 0 || end === lyrics.lines.length) return lyrics;
    const lines = lyrics.lines.filter((l, i) => i >= end || !textOf(l));
    return lines.length === lyrics.lines.length ? lyrics : { ...lyrics, lines };
  }
  // ---- credit stripping (end) ----

  // ---- Chinese line removal (begin) ----
  // Han characters mark Chinese; a line that also has kana is Japanese and stays.
  const HAN_RE = /\p{Script=Han}/u;
  const KANA_RE = /[\p{Script=Hiragana}\p{Script=Katakana}]/u;
  const isChineseText = (t) => HAN_RE.test(t) && !KANA_RE.test(t);

  // Drops Chinese lines (and Chinese backing vocals). Returns null when every sung line was Chinese.
  function removeChineseLines(lyrics) {
    if (!lyrics?.lines?.length) return lyrics;
    const textOf = (part) => (part?.text ?? (part?.words || []).map((w) => w.text).join("")).trim();
    let changed = false;
    const lines = [];
    for (const line of lyrics.lines) {
      if (isChineseText(textOf(line))) {
        changed = true;
        continue;
      }
      if (line.bg && isChineseText(textOf(line.bg))) {
        changed = true;
        const { bg, ...rest } = line;
        lines.push(rest);
        continue;
      }
      lines.push(line);
    }
    if (!changed) return lyrics;
    if (!lines.some((l) => textOf(l))) return null;
    return { ...lyrics, lines };
  }
  // ---- Chinese line removal (end) ----

  // ---- direct sources (begin) ----
  // The lookups the local C# LyricsServer used to do, run inside the extension.
  // Most of these sites send no CORS header, so a plain fetch is blocked; then the
  // request goes through Spicetify.CosmosAsync (Spotify's own network layer, no CORS).
  async function directText(url, headers) {
    try {
      const res = await fetch(url, { headers }); // browsers drop forbidden ones like Referer
      return res.ok ? await res.text() : null;
    } catch (_) {
      if (!Spicetify?.CosmosAsync?.get) return null;
      const body = await Spicetify.CosmosAsync.get(url, undefined, headers);
      return typeof body === "string" ? body : JSON.stringify(body);
    }
  }
  async function directJson(url, headers) {
    const text = await directText(url, headers);
    try {
      return text ? JSON.parse(text) : null;
    } catch (_) {
      return null;
    }
  }

  const enc = encodeURIComponent;
  const normKey = (s) => String(s || "").normalize("NFKC").toLowerCase().replace(/[^\p{L}\p{N}]/gu, "");
  const sameText = (a, b) => {
    a = normKey(a);
    b = normKey(b);
    return !!a && !!b && (a === b || a.includes(b) || b.includes(a));
  };
  const base64Bytes = (s) => Uint8Array.from(atob(s.replace(/\s+/g, "")), (c) => c.charCodeAt(0));
  const utf8 = (bytes) => new TextDecoder().decode(bytes);

  // zlib inflate. QQ pads the stream to 8 bytes; the padding makes the decoder throw at
  // the very end, so keep whatever was inflated before that.
  async function inflateText(bytes) {
    const reader = new Blob([bytes]).stream().pipeThrough(new DecompressionStream("deflate")).getReader();
    const parts = [];
    try {
      for (;;) {
        const { done, value } = await reader.read();
        if (done) break;
        parts.push(value);
      }
    } catch (_) {
      if (!parts.length) return null;
    }
    return utf8(new Uint8Array(await new Blob(parts).arrayBuffer()));
  }

  const lrcLyrics = (text, provider) => {
    const lines = parseLrc(text);
    return lines.length ? { type: "line", lines, provider } : null;
  };
  const plainLyrics = (text, provider) => {
    const lines = String(text || "").split(/\r?\n/).map((t) => t.trim()).filter(Boolean).map((text) => ({ startTimeMs: null, text }));
    return lines.length ? { type: "static", lines, provider } : null;
  };
  const lrclibItemLyrics = (item, provider) =>
    lrcLyrics(item?.syncedLyrics || item?.synced_lyrics || "", provider) ||
    plainLyrics(item?.plainLyrics || item?.plain_lyrics || "", provider);

  // First lyrics-looking string in a JSON reply (lyrics / lyric / lrc / content / text / data / result).
  function extractLyricsText(v) {
    if (typeof v === "string") return v;
    if (!v || typeof v !== "object" || Array.isArray(v)) return "";
    const get = (name) => v[Object.keys(v).find((k) => k.toLowerCase() === name)];
    for (const name of ["lyrics", "lyric", "lrc", "content", "text", "data"]) {
      const x = get(name);
      if (typeof x === "string") return x;
      const nested = extractLyricsText(x);
      if (nested.trim()) return nested;
    }
    return extractLyricsText(get("result"));
  }

  // "Pure music, please enjoy" style stand-ins for instrumentals.
  const NO_WORDS_RE = /纯音乐|純音樂|请欣赏|請欣賞|没有填词|沒有填詞|无歌词|暫無歌詞|暂无歌词|^\W*instrumental\W*$|^\W*no lyrics\W*$/i;
  function rejectPlaceholder(lyrics, track) {
    if (!lyrics?.lines?.length) return null;
    const textOf = (l) => (l.text ?? (l.words || []).map((w) => w.text).join("")).trim();
    const lines = lyrics.lines.map(textOf).filter((t) => t && !isCreditLine(t, track) && !/^~+\s*end\s*~+$/i.test(t));
    return lines.length >= 1 && lines.length <= 3 && NO_WORDS_RE.test(lines.join(" ")) ? null : lyrics;
  }

  // ---- AMLL LRCLIB mirror, lrc.cx, Better Lyrics ----
  // (The server's AMLL /lyrics/search route answers 400 to every query, so it is left out.)
  async function fetchAmllLrclib(track) {
    let url = `https://api.amll.dev/v1/lrclib/search?track_name=${enc(track.title)}&artist_name=${enc(track.artists)}`;
    if (track.durationSec) url += `&duration=${track.durationSec}`;
    const root = await directJson(url);
    for (const item of Array.isArray(root) ? root : [root]) {
      const lyrics = lrclibItemLyrics(item, "AMLL LRCLIB");
      if (lyrics) return rejectPlaceholder(lyrics, track);
    }
    return null;
  }

  async function fetchLrcCx(track) {
    // The server's /api/v1/lyrics/advance route now 404s; /lyrics returns plain LRC text.
    const text = await directText(`https://api.lrc.cx/lyrics?title=${enc(track.title)}&artist=${enc(track.artists)}`);
    return rejectPlaceholder(lrcLyrics(text, "LRC.CX"), track);
  }

  async function fetchBetterLyricsTtml(track) {
    // Title + artist only: extra album/duration params make it an uncached query, which needs an API key.
    const text = await directText(`https://api.betterlyrics.org/ttml/getLyrics?s=${enc(track.title)}&a=${enc(track.artists)}`);
    if (!text?.trim()) return null;
    // The reply is TTML, sometimes wrapped in JSON.
    let ttml = text;
    if (/^\s*[{[]/.test(text)) {
      try {
        ttml = extractLyricsText(JSON.parse(text));
      } catch (_) {}
    }
    const parsed = parseTtml(ttml, "richsync");
    const lyrics = parsed?.lines?.length ? { ...parsed, provider: "BETTER LYRICS" } : lrcLyrics(ttml, "BETTER LYRICS");
    return rejectPlaceholder(lyrics, track);
  }

  async function fetchBetterLyricsKugou(track) {
    const root = await directJson(`https://api.betterlyrics.org/kugou/getLyrics?s=${enc(track.title)}&a=${enc(track.artists)}`);
    return rejectPlaceholder(lrcLyrics(extractLyricsText(root), "BETTER LYRICS KUGOU"), track);
  }

  async function fetchBetterLyricsQq(track) {
    const root = await directJson(`https://api.betterlyrics.org/qq/getLyrics?s=${enc(track.title)}&a=${enc(track.artists)}`);
    const text = extractLyricsText(root);
    const words = parseQrcWords(text);
    const lyrics = words.length
      ? karaokeToLyrics({ words, isWordSynced: true }, "BETTER LYRICS QQ")
      : lrcLyrics(text, "BETTER LYRICS QQ");
    return rejectPlaceholder(lyrics, track);
  }

  // ---- QQ Music ----
  const QQ_HEADERS = { Referer: "https://y.qq.com/" };
  const qqCall = (payload) => directJson(`https://u.y.qq.com/cgi-bin/musicu.fcg?data=${enc(JSON.stringify(payload))}`, QQ_HEADERS);
  const qqArtists = (song) => (song.singer || []).map((s) => s.name).join(" ");

  async function qqSearch(query) {
    const root = await qqCall({
      req_1: { module: "music.search.SearchCgiService", method: "DoSearchForQQMusicDesktop", param: { num_per_page: 8, page_num: 1, query, search_type: 0 } },
    });
    const list = root?.req_1?.data?.body?.song?.list;
    if (list?.length) return list;
    // The main search is sometimes throttled; the suggestion box still answers.
    const box = await directJson(`https://c.y.qq.com/splcloud/fcgi-bin/smartbox_new.fcg?key=${enc(query)}&format=json`, QQ_HEADERS);
    const mids = [...new Set((box?.data?.song?.itemlist || []).map((i) => i.mid).filter(Boolean))];
    if (!mids.length) return [];
    const details = await qqCall({
      comm: { ct: "19", cv: "1859", uin: "0" },
      req_1: { module: "music.trackInfo.UniformRuleCtrl", method: "CgiGetTrackInfo", param: { types: mids.map(() => 0), mids } },
    });
    return details?.req_1?.data?.tracks || [];
  }

  async function fetchQQ(track) {
    for (const song of await qqSearch(`${track.artists} ${track.title}`)) {
      if (!song.mid || normKey(song.name) !== normKey(track.title) || !sameText(qqArtists(song), track.artists)) continue;
      const info = await qqCall({
        comm: { ct: "19", cv: "1873", uin: "0" },
        req: { module: "music.musichallSong.PlayLyricInfo", method: "GetPlayLyricInfo", param: { songMID: song.mid, qrc: 1, qrc_t: 0, trans: 1, roma: 1, crypt: 1 } },
      });
      const encrypted = info?.req?.data?.lyric || "";
      if (encrypted) {
        const qrc = encrypted.trimStart().startsWith("[") ? encrypted : await qrcDecrypt(encrypted);
        const words = qrc ? parseQrcWords(qrc) : [];
        if (words.length) return rejectPlaceholder(karaokeToLyrics({ words, isWordSynced: true }, "QQ MUSIC"), track);
      }
      const res = await directJson(`https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid=${enc(song.mid)}&format=json&nobase64=1`, QQ_HEADERS);
      let lrc = res?.lyric || "";
      if (lrc && !lrc.trimStart().startsWith("[")) {
        try {
          const decoded = utf8(base64Bytes(lrc));
          if (decoded.includes("[")) lrc = decoded;
        } catch (_) {}
      }
      const lyrics = lrcLyrics(lrc, "QQ MUSIC");
      if (lyrics) return rejectPlaceholder(lyrics, track);
    }
    return null;
  }

  const htmlDecode = (s) =>
    s.replace(/&(#x[0-9a-f]+|#\d+|amp|lt|gt|quot|apos);/gi, (m, e) => {
      const named = { amp: "&", lt: "<", gt: ">", quot: '"', apos: "'" }[e.toLowerCase()];
      if (named) return named;
      return String.fromCodePoint(e[1] === "x" || e[1] === "X" ? parseInt(e.slice(2), 16) : parseInt(e.slice(1), 10));
    });

  // QRC: [lineStart,lineDur]word(start,dur)word(start,dur)... in ms, optionally inside LyricContent="...".
  function parseQrcWords(raw) {
    if (!raw) return [];
    const m = /LyricContent="([\s\S]*?)"\s*\/>/i.exec(raw);
    const content = m ? htmlDecode(m[1]) : raw;
    const words = [];
    let offset = 0;
    let lineIndex = 0;
    for (const source of content.split("\n")) {
      const row = source.trim();
      const off = /^\[offset:(-?\d+)]/i.exec(row);
      if (off) {
        offset = Number(off[1]);
        continue;
      }
      const line = /^\[(\d+),(\d+)](.*)$/.exec(row);
      if (!line) continue;
      for (const t of line[3].matchAll(/(.*?)\((\d+),(\d+)\)/g)) {
        const text = htmlDecode(t[1]);
        const start = Math.max(0, Number(t[2]) + offset);
        const dur = Number(t[3]);
        const prev = words[words.length - 1];
        // Zero-length tokens carry the spaces/commas; keep their text on the previous syllable.
        if (text && dur <= 0 && prev?.lineIndex === lineIndex) prev.text += text;
        else if (text && dur > 0) words.push({ text, startTime: start / 1000, endTime: (start + dur) / 1000, lineIndex });
      }
      lineIndex++;
    }
    return words.sort((a, b) => a.startTime - b.startTime);
  }

  // QQ's QRC files use triple DES with modified S-boxes (not standard DES), then zlib.
  const QRC_KEY = new TextEncoder().encode("!@#)(*$%123ZXC!@!@#)(NHL");
  const QRC_SHIFTS = [1, 1, 2, 2, 2, 2, 2, 2, 1, 2, 2, 2, 2, 2, 2, 1];
  const QRC_KEYC = [56, 48, 40, 32, 24, 16, 8, 0, 57, 49, 41, 33, 25, 17, 9, 1, 58, 50, 42, 34, 26, 18, 10, 2, 59, 51, 43, 35];
  const QRC_KEYD = [62, 54, 46, 38, 30, 22, 14, 6, 61, 53, 45, 37, 29, 21, 13, 5, 60, 52, 44, 36, 28, 20, 12, 4, 27, 19, 11, 3];
  const QRC_KEYCOMP = [
    13, 16, 10, 23, 0, 4, 2, 27, 14, 5, 20, 9, 22, 18, 11, 3, 25, 7, 15, 6, 26, 19, 12, 1,
    40, 51, 30, 36, 46, 54, 29, 39, 50, 44, 32, 47, 43, 48, 38, 55, 33, 52, 45, 41, 49, 35, 28, 31,
  ];
  const QRC_IPL = [57, 49, 41, 33, 25, 17, 9, 1, 59, 51, 43, 35, 27, 19, 11, 3, 61, 53, 45, 37, 29, 21, 13, 5, 63, 55, 47, 39, 31, 23, 15, 7];
  const QRC_IPR = [56, 48, 40, 32, 24, 16, 8, 0, 58, 50, 42, 34, 26, 18, 10, 2, 60, 52, 44, 36, 28, 20, 12, 4, 62, 54, 46, 38, 30, 22, 14, 6];
  const QRC_PAIRS = [
    [15, 0], [6, 1], [19, 2], [20, 3], [28, 4], [11, 5], [27, 6], [16, 7], [0, 8], [14, 9], [22, 10], [25, 11], [4, 12], [17, 13], [30, 14], [9, 15],
    [1, 16], [7, 17], [23, 18], [13, 19], [31, 20], [26, 21], [2, 22], [8, 23], [18, 24], [12, 25], [29, 26], [5, 27], [21, 28], [10, 29], [3, 30], [24, 31],
  ];
  const QRC_INV = [3, 2, 1, 0, 7, 6, 5, 4];
  const QRC_SBOX = [
    [14,4,13,1,2,15,11,8,3,10,6,12,5,9,0,7,0,15,7,4,14,2,13,1,10,6,12,11,9,5,3,8,4,1,14,8,13,6,2,11,15,12,9,7,3,10,5,0,15,12,8,2,4,9,1,7,5,11,3,14,10,0,6,13],
    [15,1,8,14,6,11,3,4,9,7,2,13,12,0,5,10,3,13,4,7,15,2,8,15,12,0,1,10,6,9,11,5,0,14,7,11,10,4,13,1,5,8,12,6,9,3,2,15,13,8,10,1,3,15,4,2,11,6,7,12,0,5,14,9],
    [10,0,9,14,6,3,15,5,1,13,12,7,11,4,2,8,13,7,0,9,3,4,6,10,2,8,5,14,12,11,15,1,13,6,4,9,8,15,3,0,11,1,2,12,5,10,14,7,1,10,13,0,6,9,8,7,4,15,14,3,11,5,2,12],
    [7,13,14,3,0,6,9,10,1,2,8,5,11,12,4,15,13,8,11,5,6,15,0,3,4,7,2,12,1,10,14,9,10,6,9,0,12,11,7,13,15,1,3,14,5,2,8,4,3,15,0,6,10,10,13,8,9,4,5,11,12,7,2,14],
    [2,12,4,1,7,10,11,6,8,5,3,15,13,0,14,9,14,11,2,12,4,7,13,1,5,0,15,10,3,9,8,6,4,2,1,11,10,13,7,8,15,9,12,5,6,3,0,14,11,8,12,7,1,14,2,13,6,15,0,9,10,4,5,3],
    [12,1,10,15,9,2,6,8,0,13,3,4,14,7,5,11,10,15,4,2,7,12,9,5,6,1,13,14,0,11,3,8,9,14,15,5,2,8,12,3,7,0,4,10,1,13,11,6,4,3,2,12,9,5,15,10,11,14,1,7,6,0,8,13],
    [4,11,2,14,15,0,8,13,3,12,9,7,5,10,6,1,13,0,11,7,4,9,1,10,14,3,5,12,2,15,8,6,1,4,11,13,12,3,7,14,10,15,6,8,0,5,9,2,6,11,13,8,1,4,10,7,9,5,0,15,14,2,3,12],
    [13,2,8,4,6,15,11,1,10,9,3,14,5,0,12,7,1,15,13,8,10,3,7,4,12,5,6,11,0,14,9,2,7,11,4,1,9,12,14,2,0,6,10,13,15,3,5,8,2,1,14,7,4,10,8,13,15,12,9,0,3,5,6,11],
  ];
  const bitNum = (b, bit, to) => ((b[((bit / 32) | 0) * 4 + 3 - (((bit % 32) / 8) | 0)] >> (7 - (bit % 8))) & 1) << to;
  const bitR = (v, bit, to) => ((v >>> (31 - bit)) & 1) << to;
  const bitL = (v, bit, to) => ((v << bit) & 0x80000000) >>> to;
  const sboxBit = (v) => (v & 0x20) | ((v & 0x1f) >> 1) | ((v & 1) << 4);

  function qrcSchedule(key, encrypt) {
    const sched = Array.from({ length: 16 }, () => new Uint8Array(6));
    let c = 0;
    let d = 0;
    for (let i = 0; i < 28; i++) {
      c |= bitNum(key, QRC_KEYC[i], 31 - i);
      d |= bitNum(key, QRC_KEYD[i], 31 - i);
    }
    for (let r = 0; r < 16; r++) {
      const s = QRC_SHIFTS[r];
      c = ((c << s) | (c >>> (28 - s))) & 0xfffffff0;
      d = ((d << s) | (d >>> (28 - s))) & 0xfffffff0;
      const t = encrypt ? r : 15 - r;
      for (let j = 0; j < 24; j++) sched[t][j >> 3] |= bitR(c, QRC_KEYCOMP[j], 7 - (j & 7));
      for (let j = 24; j < 48; j++) sched[t][j >> 3] |= bitR(d, QRC_KEYCOMP[j] - 27, 7 - (j & 7));
    }
    return sched;
  }

  function qrcF(st, k) {
    const t1 = bitL(st, 31, 0) | ((st & 0xf0000000) >>> 1) | bitL(st, 4, 5) | bitL(st, 3, 6) | ((st & 0x0f000000) >>> 3) | bitL(st, 8, 11) |
      bitL(st, 7, 12) | ((st & 0x00f00000) >>> 5) | bitL(st, 12, 17) | bitL(st, 11, 18) | ((st & 0x000f0000) >>> 7) | bitL(st, 16, 23);
    const t2 = bitL(st, 15, 0) | ((st & 0x0000f000) << 15) | bitL(st, 20, 5) | bitL(st, 19, 6) | ((st & 0x00000f00) << 13) | bitL(st, 24, 11) |
      bitL(st, 23, 12) | ((st & 0x000000f0) << 11) | bitL(st, 28, 17) | bitL(st, 27, 18) | ((st & 0x0000000f) << 9) | bitL(st, 0, 23);
    const b = [(t1 >>> 24) ^ k[0], (t1 >>> 16) ^ k[1], (t1 >>> 8) ^ k[2], (t2 >>> 24) ^ k[3], (t2 >>> 16) ^ k[4], (t2 >>> 8) ^ k[5]].map((x) => x & 0xff);
    const S = QRC_SBOX;
    const boxed =
      (S[0][sboxBit(b[0] >>> 2)] << 28) | (S[1][sboxBit(((b[0] & 3) << 4) | (b[1] >>> 4))] << 24) |
      (S[2][sboxBit(((b[1] & 15) << 2) | (b[2] >>> 6))] << 20) | (S[3][sboxBit(b[2] & 63)] << 16) |
      (S[4][sboxBit(b[3] >>> 2)] << 12) | (S[5][sboxBit(((b[3] & 3) << 4) | (b[4] >>> 4))] << 8) |
      (S[6][sboxBit(((b[4] & 15) << 2) | (b[5] >>> 6))] << 4) | S[7][sboxBit(b[5] & 63)];
    let out = 0;
    for (const [from, to] of QRC_PAIRS) out |= bitL(boxed, from, to);
    return out;
  }

  function qrcCrypt(input, key, encrypt) {
    const keys = qrcSchedule(key, encrypt);
    const out = new Uint8Array(input.length);
    for (let o = 0; o < input.length; o += 8) {
      const blk = input.subarray(o, o + 8);
      let l = 0;
      let r = 0;
      for (let i = 0; i < 32; i++) {
        l |= bitNum(blk, QRC_IPL[i], 31 - i);
        r |= bitNum(blk, QRC_IPR[i], 31 - i);
      }
      for (let n = 0; n < 15; n++) {
        const prev = r;
        r = qrcF(r, keys[n]) ^ l;
        l = prev;
      }
      l = qrcF(r, keys[15]) ^ l;
      for (let k = 0; k < 8; k++) {
        const base = 7 - k;
        let v = 0;
        for (let t = 0; t < 4; t++) {
          v |= bitR(r, base + 8 * t, 7 - 2 * t);
          v |= bitR(l, base + 8 * t, 6 - 2 * t);
        }
        out[o + QRC_INV[k]] = v;
      }
    }
    return out;
  }

  async function qrcDecrypt(hex) {
    const clean = hex.replace(/\s+/g, "");
    if (!clean || clean.length % 16 || /[^0-9a-f]/i.test(clean)) return null;
    let data = Uint8Array.from(clean.match(/../g), (h) => parseInt(h, 16));
    data = qrcCrypt(data, QRC_KEY.subarray(16, 24), false);
    data = qrcCrypt(data, QRC_KEY.subarray(8, 16), true);
    data = qrcCrypt(data, QRC_KEY.subarray(0, 8), false);
    return inflateText(data);
  }

  // ---- KuGou ----
  const KRC_KEY = [0x40, 0x47, 0x61, 0x77, 0x5e, 0x32, 0x74, 0x47, 0x51, 0x36, 0x31, 0x2d, 0xce, 0xd2, 0x6e, 0x69];
  async function krcDecode(encoded) {
    const raw = base64Bytes(encoded);
    if (raw.length <= 4) return null;
    // 4-byte "krc1" header, then XOR-scrambled zlib data.
    return inflateText(raw.subarray(4).map((b, i) => b ^ KRC_KEY[i % KRC_KEY.length]));
  }

  // KRC: [lineStart,lineDur]<offset,dur,0>word<offset,dur,0>word... (word offsets relative to the line).
  function parseKrcWords(krc) {
    const words = [];
    let lineIndex = 0;
    for (const raw of krc.split(/\r?\n|\r/)) {
      const line = /^\[(\d+),(\d+)\](.*)$/.exec(raw.trim());
      if (!line) continue;
      const lineStart = Number(line[1]);
      let added = false;
      for (const m of line[3].matchAll(/<(\d+),(\d+)(?:,\d+)?>([^<]*)/g)) {
        const start = lineStart + Number(m[1]);
        const dur = Number(m[2]);
        const prev = words[words.length - 1];
        // Zero-length tokens carry the spaces/commas; keep their text on the previous syllable.
        if (m[3] && dur <= 0 && added) prev.text += m[3];
        if (!m[3] || dur <= 0) continue;
        words.push({ text: m[3], startTime: start / 1000, endTime: (start + dur) / 1000, lineIndex });
        added = true;
      }
      if (added) lineIndex++; // metadata rows have no timed words
    }
    return words.sort((a, b) => a.startTime - b.startTime);
  }

  async function fetchKugou(track) {
    const keyword = `${track.artists} ${track.title}`;
    const search = await directJson(`https://mobileservice.kugou.com/api/v3/search/song?format=json&keyword=${enc(keyword)}&page=1&pagesize=8`);
    for (const song of search?.data?.info || []) {
      if (!song.hash || !sameText(song.songname, track.title) || !sameText(song.singername, track.artists)) continue;
      let duration = Number(song.duration) || 0;
      if (duration <= 0 && track.durationSec) duration = track.durationSec;
      if (track.durationSec && duration > 0 && Math.abs(duration - track.durationSec) > 15) continue; // a different recording
      const found = await directJson(
        `https://krcs.kugou.com/search?ver=1&man=yes&client=mobi&keyword=${enc(keyword)}&duration=${duration * 1000}&hash=${enc(song.hash)}`
      );
      for (const c of found?.candidates || []) {
        if (!c.id || !c.accesskey) continue;
        const download = (fmt) =>
          directJson(`https://lyrics.kugou.com/download?ver=1&client=pc&id=${enc(c.id)}&accesskey=${enc(c.accesskey)}&fmt=${fmt}&charset=utf8`);
        const krc = (await download("krc"))?.content;
        if (krc) {
          const text = await krcDecode(krc).catch(() => null);
          const words = text ? parseKrcWords(text) : [];
          if (words.length) return rejectPlaceholder(karaokeToLyrics({ words, isWordSynced: true }, "KUGOU"), track);
        }
        const lrc = (await download("lrc"))?.content;
        if (lrc) {
          try {
            const lyrics = lrcLyrics(utf8(base64Bytes(lrc)), "KUGOU");
            if (lyrics) return rejectPlaceholder(lyrics, track);
          } catch (_) {}
        }
      }
    }
    return null;
  }

  // ---- Kuwo ----
  // Word sync (LRCX) comes from newlyric.kuwo.cn as zlib binary, which a text request mangles; it
  // works where the host decodes it (UBAR's proxy). Elsewhere it parses to nothing and line sync is used.
  const KUWO_KEY = "yeelion";
  const kuwoLrcxUrl = (id) => "https://newlyric.kuwo.cn/newlyric.lrc?" +
    btoa(String.fromCharCode(...[...`user=12345,web,web,web&requester=localhost&req=1&rid=MUSIC_${id}&lrcx=1`]
      .map((c, i) => c.charCodeAt(0) ^ KUWO_KEY.charCodeAt(i % KUWO_KEY.length)))); // raw: escaped Base64 is refused
  // [kuwo:<octal>] gives k1,k2; a word <a,b> starts (a+b)/2k1 ms into its line and lasts |a-b|/2k2 ms.
  function parseKuwoLrcx(text) {
    const key = /\[kuwo:([0-7]+)\]/.exec(text || "");
    const v = key ? parseInt(key[1], 8) : 0;
    const k1 = Math.floor(v / 10), k2 = v % 10;
    if (!k1 || !k2) return [];
    const words = [];
    let lineIndex = 0;
    for (const raw of text.split(/\r?\n/)) {
      const t = /^\[(\d+):(\d+)(?:\.(\d+))?\](.*)$/.exec(raw.trim());
      if (!t) continue;
      const lineStart = (Number(t[1]) * 60 + Number(`${t[2]}.${t[3] || 0}`)) * 1000;
      const line = [];
      for (const m of t[4].matchAll(/<(-?\d+),(-?\d+)>([^<]*)/g)) {
        const a = Number(m[1]), b = Number(m[2]);
        const start = lineStart + Math.abs(a + b) / (2 * k1);
        const dur = Math.abs(a - b) / (2 * k2);
        if (!m[3].trim() || dur <= 0) continue; // <0,0> rows are translations
        line.push({ text: m[3], startTime: start / 1000, endTime: (start + dur) / 1000, lineIndex });
      }
      // Title/credit rows are timed a few ms per word; sung words last 100 ms and more.
      if (line.length && line.reduce((s, w) => s + w.endTime - w.startTime, 0) / line.length >= 0.06) {
        words.push(...line);
        lineIndex++;
      }
    }
    return words;
  }
  const KUWO_CUT = /伴奏|片段|现场|翻唱|铃声|DJ版|试听/;
  const kuwoText = (s) => String(s || "").replace(/&nbsp;/gi, " ").replace(/&amp;/gi, "&").trim();
  async function fetchKuwo(track) {
    const q = new URLSearchParams({
      vipver: "1", client: "kt", ft: "music", cluster: "0", strategy: "2012", encoding: "utf8", rformat: "json",
      mobi: "1", issubtitle: "1", show_copyright_off: "1", pn: "0", rn: "8", all: `${track.artists} ${track.title}`,
    });
    const search = await directJson(`https://www.kuwo.cn/search/searchMusicBykeyWord?${q}`);
    const songs = (search?.abslist || []).filter((s) => {
      const title = kuwoText(s.SONGNAME || s.NAME);
      return normKey(title) === normKey(track.title) && sameText(kuwoText(s.ARTIST), track.artists) && !(KUWO_CUT.test(title) && !KUWO_CUT.test(track.title));
    });
    for (const song of songs.slice(0, 3)) {
      const id = String(song.MUSICRID || song.DC_TARGETID || "").replace(/^MUSIC_/i, "");
      if (!id) continue;
      const words = parseKuwoLrcx(await directText(kuwoLrcxUrl(id)).catch(() => null));
      if (words.length) return rejectPlaceholder(karaokeToLyrics({ words, isWordSynced: true }, "KUWO"), track);
      const data = await directJson(`https://m.kuwo.cn/newh5/singles/songinfoandlrc?musicId=${enc(id)}&httpsStatus=1`);
      const lines = (data?.data?.lrclist || [])
        .map((l) => ({ startTimeMs: Math.round(Number(l.time) * 1000), text: kuwoText(l.lineLyric) }))
        .filter((l) => l.text && Number.isFinite(l.startTimeMs) && !/歌词翻译由.{0,24}提供/.test(l.text));
      if (lines.length) return rejectPlaceholder({ type: "line", lines, provider: "KUWO" }, track);
    }
    return null;
  }
  // ---- direct sources (end) ----


  async function fetchLyricsForTrack(track, onUpdate) {
    const own = parseTtml(localStorage.getItem(TRACK_TTML_PREFIX + track.uri), "richsync");
    if (own?.lines?.length) return { ...own, provider: "MY TTML" }; // the user's file beats every source
    const rank = { syllable: 3, line: 2, static: 1 };
    // Tie order for equal sync types: Unison (community lyrics), Spicy Lyrics,
    // the Chinese word-sync services, then the line-sync mirrors.
    const providers = [
      ["unison", fetchUnisonLyrics],
      ["spicy", fetchSpicyLyrics],
      ["qq", fetchQQ],
      ["kugou", fetchKugou],
      ["kuwo", fetchKuwo],
      ["blttml", fetchBetterLyricsTtml],
      ["blqq", fetchBetterLyricsQq],
      ["blkugou", fetchBetterLyricsKugou],
      ["amlllrclib", fetchAmllLrclib],
      ["lrccx", fetchLrcCx],
      ["csharp", fetchCSharpServer],
      ["lrclib", fetchLrclib],
      ["ovh", fetchLyricsOvh],
    ].filter(([id]) => S(`src_${id}`)).map(([, fetchProvider]) => fetchProvider);
    // Better sync type always wins; on a tie, the earlier provider wins.
    const score = (lyrics, order) => (rank[lyrics.type] || 0) * 10 - order;

    let best = null;
    let bestScore = -Infinity;
    const found = []; // every source's usable result, for the Source picker in Quick settings
    sourceResults.set(track.uri, found);
    if (sourceResults.size > 4) sourceResults.delete(sourceResults.keys().next().value); // oldest songs
    const limitMs = S("providerTimeoutSec") * 1000; // 0 = wait as long as it takes
    const fetchWithLimit = (fetchProvider) => (limitMs
      ? Promise.race([fetchProvider(track), new Promise((resolve) => setTimeout(() => resolve(null), limitMs))])
      : fetchProvider(track));
    // A failed provider (offline server, missing key, no match) is just skipped.
    await Promise.allSettled(providers.map(async (fetchProvider, order) => {
      const raw = await fetchWithLimit(fetchProvider);
      const cleaned = S("stripCredits") ? stripCredits(raw, track) : raw;
      const lyrics = S("removeChinese") ? removeChineseLines(cleaned) : cleaned;
      if (!lyrics?.lines?.length) return;
      found.push(lyrics);
      const s = score(lyrics, order);
      if (s <= bestScore) return;
      best = lyrics;
      bestScore = s;
      if (S("progressive")) onUpdate?.(lyrics);
    }));

    if (!best) throw new Error("NOT_FOUND");
    return best;
  }

  // ============================================================================
  // RENDERING & SYNC LOOP
  // ============================================================================
  function renderStatus(message) {
    scrollEl.innerHTML = "";
    const statusDiv = document.createElement("div");
    statusDiv.className = "ul-status";
    statusDiv.textContent = message;
    scrollEl.appendChild(statusDiv);
  }
  
  function createLetterAnimations(w) {
    if (w._anims?.length || !w._letters?.length) return;

    const count = w._letters.length;
    // Travelling wave: each letter's bump spans WAVE_SPREAD steps and starts one step
    // after the previous letter's, so several neighbours are up at once and form a
    // slope. (count - 1 + WAVE_SPREAD) steps fill the word, so the last letter lands
    // exactly when the word ends.
    const WAVE_SPREAD = S("waveSpread");
    const WAVE_PEAK_PX = S("waveHeight");
    const glow = S("letterGlow");
    const [restR, restA, peakR, peakA] = ["letterGlowRestR", "letterGlowRestA", "letterGlowPeakR", "letterGlowPeakA"].map(S);
    const step = w._danceDuration / (count - 1 + WAVE_SPREAD);
    const waveDuration = WAVE_SPREAD * step;

    for (let li = 0; li < count; li++) {
      const letterSpan = w._letters[li];
      const letterDelay = li * step;

      const anim = letterSpan.animate(
        Array.from({ length: 31 }, (_, i) => {
          const t = i / 30;
          // sin² bell: flat at both ends, so neighbours blend into a slope, not spikes.
          const y = -WAVE_PEAK_PX * Math.sin(3.1415926535897932384626433832795028841971693993751058209749445923078164062862089986280348253421170679 * t) ** 2;
          const bump = Math.sin(3.1415926535897932384626433832795028841971693993751058209749445923078164062862089986280348253421170679 * t);
          const fill = Math.min(1, 2 * t);

          return {
            offset: t,
            // transform moves in sub-pixels on the GPU; top snapped to whole pixels.
            transform: `translateY(${y}px)`,
            // White wipes left -> right across the letter during the rise, then stays.
            backgroundPosition: wipePos(fill),
            // Lit letters glow: brighter at the peak, settling to the sung-word glow.
            ...(glow ? { filter: `drop-shadow(0 0 ${restR + peakR * bump}px rgba(255, 255, 255, ${restA * fill + peakA * bump}))` } : {}),
          };
        }),
        {
          duration: waveDuration,
          delay: letterDelay,
          easing: "linear",
          fill: "forwards",
        }
      );

      anim._baseDelay = letterDelay;
      anim.cancel(); // idle until scheduled, so it can't override CSS colour
      w._anims.push(anim);
    }
  }

  const normalizeToken = (text) => text.toLowerCase().replace(/[^\p{L}\p{N}]/gu, "");

  // "Shape of You (feat. X) - Remastered 2011" -> ["shape", "of", "you"]
  function getTitleTokens(title) {
    return String(title || "")
      .replace(/\s*[([].*?[)\]]/g, "")
      .split(" - ")[0]
      .split(/\s+/)
      .map(normalizeToken)
      .filter(Boolean);
  }

  // Indexes (into words) of the syllables that spell the song title in this line.
  // Syllables are joined into whole words via isPartOfWord before matching.
  function findTitleSyllables(words, titleTokens) {
    const found = new Set();
    if (!titleTokens.length) return found;

    const groups = [];
    let current = [];
    words.forEach((w, i) => {
      current.push(i);
      if (!w.isPartOfWord) {
        groups.push(current);
        current = [];
      }
    });
    if (current.length) groups.push(current);

    const groupTokens = groups.map((g) => normalizeToken(g.map((i) => words[i].text).join("")));
    for (let g = 0; g + titleTokens.length <= groups.length; g++) {
      if (titleTokens.every((token, k) => groupTokens[g + k] === token)) {
        for (let k = 0; k < titleTokens.length; k++) groups[g + k].forEach((i) => found.add(i));
      }
    }
    return found;
  }

  // Builds one span per syllable (with letter-wave and fill/lift animations) into container.
  function appendWordSpans(container, words, titleSyllables) {
    words.forEach((w, wIdx) => {
      const span = document.createElement("span");
      span.className = "ul-word";
      span.dataset.wordIndex = String(wIdx);
      const dur = (w.endTimeMs || w.startTimeMs + 400) - w.startTimeMs;
      w._letters = [];
      w._anims = [];
      // Held words, and the song title wherever it's sung, get the letter wave.
      const motion = !S("reduceMotion");
      const isHeld = S("letterWave") && dur >= S("heldMinMs") && w.text.trim().length > 1;
      if (motion && (isHeld || (S("titleDance") && titleSyllables.has(wIdx)))) {
        span.classList.add("held");
        const letters = Array.from(w.text);
			const count = letters.length;
        for (let li = 0; li < count; li++) {
          const ch = letters[li];
          const letterSpan = document.createElement("span");
          letterSpan.className = "ul-letter";
          letterSpan.textContent = ch;
          span.appendChild(letterSpan);
          w._letters.push(letterSpan);
          w._danceDuration = dur;
        }
      } else {
        span.textContent = w.text;
      }
      w._el = span;
      // Colour fill over the word plus a quick, eased rise; the word stays up until
      // the next word (or a break) starts, then settles. One animation for both, so
      // they share scheduling/pause/reset.
      const WORD_LIFT_PX = motion ? S("wordLift") : 0; // peak lift while sung
      const fillDur = Math.max(dur, 100);
      // The last word of a line settles when it ends; others hold until the next word.
      const nextStart = words[wIdx + 1]?.startTimeMs;
      w._settleMs = typeof nextStart === "number" ? Math.max(w.startTimeMs + fillDur, nextStart) : w.startTimeMs + fillDur;
      const animDur = w._settleMs - w.startTimeMs;
      const ease = Math.min(S("wordSettleMs"), animDur / 2);
      const fallStart = animDur - ease;
      const offsets = holdOffsets(ease, fallStart, animDur);
      if (!offsets.includes(fillDur)) offsets.push(fillDur); // exact fill-complete keyframe
      offsets.sort((a, b) => a - b);
      w._colorAnim = span.animate(
        offsets.map((x) => {
          const lift = smoothstep(Math.min(1, x / ease, (animDur - x) / ease));
          return {
            offset: Math.min(1, x / animDur),
            backgroundPosition: wipePos(Math.min(1, x / fillDur)),
            // `translate` (not transform) so it stacks with class transforms like .sung
            translate: `0 ${-WORD_LIFT_PX * lift}px`,
          };
        }),
        {
          duration: animDur,
          easing: "linear",
          fill: "forwards",
        }
      );
      w._colorAnim.cancel(); // idle until scheduled, so it can't override CSS colour
		  container.appendChild(span);
      // isPartOfWord: this syllable joins the next one ("e" + "nough"), no space.
      if (wIdx < words.length - 1 && !w.isPartOfWord) {
		    container.appendChild(document.createTextNode(" "));
		  }
    });
  }

  function renderLyrics() {
    if (isLoading) {
      badgeEl.textContent = "Loading";
      badgeEl.dataset.state = "loading";
      renderStatus("Fetching lyrics...");
      return;
    }

    if (lastError) {
      badgeEl.textContent = lastError === "NOT_FOUND" ? "No lyrics" : "Error";
      badgeEl.dataset.state = "error";
      if (lastError === "NOT_FOUND") {
        renderStatus("No lyrics found for this track.");
      } else {
        renderStatus(`Could not load lyrics (${lastError}).`);
      }
      return;
    }

    if (!currentLyrics || currentLyrics.lines.length === 0) {
      badgeEl.textContent = "No lyrics";
      badgeEl.dataset.state = "idle";
      renderStatus("No lyrics available.");
      return;
    }

    const syncLabel = { syllable: "word sync", line: "line sync", static: "not synced" }[currentLyrics.type] || currentLyrics.type;
    badgeEl.textContent = `${currentLyrics.provider || "Lyrics"}, ${syncLabel}`;
    badgeEl.dataset.state = currentLyrics.type === "static" ? "idle" : "ok";
    scrollEl.innerHTML = "";
    lastActiveLineIndex = -1;
    bgRows = [];
    gapRows = [];
    const titleTokens = getTitleTokens(getTrackInfo()?.title);
    const timed = currentLyrics.type !== "static";
    const showDots = timed && S("dotsOn");
    const minGapMs = S("dotsMinGapSec") * 1000;

    currentLyrics.lines.forEach((line, idx) => {
      const lineEl = document.createElement("div");
      lineEl.className = "ul-line";
      lineEl.dataset.index = String(idx);
      if (line.singer) lineEl.classList.add(`ul-singer-${line.singer}`);

      // Gap rows live inside line elements so lineEls[i] stays lines[i].
      const nextStart = currentLyrics.lines[idx + 1]?.startTimeMs;
      // A blank line marks a break from its own start; otherwise the break starts when the line ends.
      const gapStart = isBlankLine(line) ? line.startTimeMs : lineEndMs(line);
      const gapAfter = showDots && typeof gapStart === "number" && typeof nextStart === "number" && nextStart - gapStart >= minGapMs;
      if (showDots && idx === 0 && line.startTimeMs >= minGapMs) {
        lineEl.appendChild(createGapRow(0, line.startTimeMs)); // intro
      }

      if (currentLyrics.type === "syllable" && Array.isArray(line.words)) {
        const words = shownWords(line);
        appendWordSpans(lineEl, words, findTitleSyllables(words, titleTokens));
        // Background vocals: a smaller row that pops out of this line while sung.
        if (S("bgVocals") && line.bg?.words?.length) {
          const bgEl = document.createElement("div");
          bgEl.className = "ul-bg";
          appendWordSpans(bgEl, shownWords(line.bg), new Set());
          lineEl.appendChild(bgEl);
          bgRows.push({ el: bgEl, startTimeMs: line.bg.startTimeMs, endTimeMs: line.bg.endTimeMs, open: false });
        }
      } else if (!(gapAfter && isBlankLine(line))) {
        // append (not textContent) so an intro gap row above survives
        lineEl.appendChild(document.createTextNode(line.text || "♪"));
      }

      if (gapAfter) lineEl.appendChild(createGapRow(gapStart, nextStart));

      if (line.startTimeMs !== null && !Number.isNaN(line.startTimeMs)) {
        lineEl.addEventListener("click", () => {
          if (S("clickSeek")) Spicetify.Player.seek(line.startTimeMs);
        });
      }

      scrollEl.appendChild(lineEl);
    });

    // Unison requires visible, clickable credit for both the database and submitter.
    if (currentLyrics.unisonAttribution) {
      const credit = document.createElement("div");
      credit.className = "ul-unison-credit";
      credit.style.cssText = "padding:18px 12px 24px;text-align:center;font-size:11px;opacity:.65;line-height:1.6;";

      const unisonLink = document.createElement("a");
      unisonLink.textContent = "Lyrics from Unison";
      unisonLink.href = `https://unison.betterlyrics.org/song/${encodeURIComponent(currentLyrics.unisonAttribution.videoId || "")}`;
      unisonLink.target = "_blank";
      unisonLink.rel = "noopener noreferrer";
      unisonLink.style.cssText = "color:inherit;text-decoration:underline;";
      credit.appendChild(unisonLink);

      if (currentLyrics.unisonAttribution.submitterName && currentLyrics.unisonAttribution.submitterKeyId) {
        credit.appendChild(document.createTextNode(" · submitted by "));
        const submitterLink = document.createElement("a");
        submitterLink.textContent = currentLyrics.unisonAttribution.submitterName;
        submitterLink.href = `https://unison.betterlyrics.org/curator/${encodeURIComponent(currentLyrics.unisonAttribution.submitterKeyId)}`;
        submitterLink.target = "_blank";
        submitterLink.rel = "noopener noreferrer";
        submitterLink.style.cssText = "color:inherit;text-decoration:underline;";
        credit.appendChild(submitterLink);
      }
      scrollEl.appendChild(credit);
    }
  }

  function resetWordAnimations() {
    currentLyrics?.lines?.forEach((line) => {
      allWords(line).forEach((w) => {
        w._played = false;
        // cancel(), not pause()+currentTime=0: a paused fill:forwards animation can
        // keep painting its old colour depending on its delay; cancel removes all effect.
        w._colorAnim?.cancel();
        w._anims?.forEach((anim) => anim.cancel());
        w._el?.classList.remove("sung", "singing", "long-dance");
      });
    });
    // -2 forces the line-class refresh even when the new position is before the first line (-1).
    lastActiveLineIndex = -2;
  }

  let lastSyncFrame = 0;
  let lastLineKey = "";
  function updateSync() {
    if (!isOpen) return;
    const fpsCap = Number(S("fpsCap"));
    if (fpsCap) {
      const now = performance.now();
      if (now - lastSyncFrame < 1000 / fpsCap - 1) {
        rafId = requestAnimationFrame(updateSync);
        return;
      }
      lastSyncFrame = now;
    }
    updateBeatReaction(getSmoothProgressMs());

    if (currentLyrics && currentLyrics.type !== "static") {
      const lines = currentLyrics.lines;
      const progressMs = getSmoothProgressMs();
      // Any seek (either direction) invalidates already-scheduled word animations.
      if (lastSyncProgressMs !== null && Math.abs(progressMs - lastSyncProgressMs) > 500) {
        resetWordAnimations();
      }
      lastSyncProgressMs = progressMs;

      // Background vocals pop out just before they're sung and tuck back in after.
      for (const row of bgRows) {
        const open = progressMs >= row.startTimeMs - S("bgLeadMs") && progressMs <= row.endTimeMs + S("bgLingerMs");
        if (open !== row.open) {
          row.open = open;
          row.el.classList.toggle("open", open);
        }
      }
      updateGapRows(progressMs);

      let activeIdx = -1;
      for (let i = 0; i < lines.length; i++) {
        if (progressMs >= lines[i].startTimeMs) {
          activeIdx = i;
        } else {
          break;
        }
      }

      // Duets: an earlier line whose words are still being sung stays active, not past.
      // shortcut: only checks the 8 lines before the active one; enough for real overlaps.
      const stillSinging = new Set();
      for (let i = activeIdx - 1; i >= 0 && i >= activeIdx - 8; i--) {
        if ((lines[i]._endMs ??= lineEndMs(lines[i]) ?? -Infinity) > progressMs) stillSinging.add(i);
      }
      const lineKey = `${activeIdx}:${[...stillSinging]}`;
      const linesChanged = activeIdx !== lastActiveLineIndex || lineKey !== lastLineKey;
      lastLineKey = lineKey;

      const lineEls = scrollEl.children;
      if (linesChanged) {
        for (let i = 0; i < lineEls.length; i++) {
          const el = lineEls[i];
          if (i === activeIdx || stillSinging.has(i)) {
            el.classList.add("active");
            el.classList.remove("past");
          } else if (i < activeIdx) {
            el.classList.remove("active");
            el.classList.add("past");
          } else {
            el.classList.remove("active", "past");
          }
        }
      }

      if (linesChanged) {
        for (let i = 0; i < lineEls.length; i++) {
          if (i < activeIdx && !stillSinging.has(i)) {
            // Drop finished fill-forwards animations (and the letter glow filters they hold)
            // on past lines; the .sung CSS state looks the same without the per-letter cost.
            if (S("cancelPast")) allWords(lines[i]).forEach((w) => {
              if ((w._settleMs ?? Infinity) > progressMs) return; // backing vocals may still be playing
              w._colorAnim?.cancel();
              w._anims?.forEach((anim) => anim.cancel());
            });
            lineEls[i].querySelectorAll(".ul-word").forEach((wEl) => {
              wEl.style.setProperty("--ul-progress", "100%");
              wEl.classList.add("sung");
              wEl.classList.remove("singing", "long-dance");
            });
          } else if (i > activeIdx) {
            lineEls[i].querySelectorAll(".ul-word").forEach((wEl) => {
              wEl.style.setProperty("--ul-progress", "0%");
              wEl.classList.remove("sung", "singing", "long-dance");
            });
          }
        }
      }
      if (currentLyrics.type === "syllable" && activeIdx !== lastActiveLineIndex && activeIdx >= 0) {
        // Overlapping duet lines first (needed after a seek), then the lines ahead.
        const targets = [...stillSinging].map((i) => lines[i]);
        for (let k = 0, ahead = S("lookahead"); k <= ahead && lines[activeIdx + k]; k++) targets.push(lines[activeIdx + k]);
        targets.forEach((targetLine) => allWords(targetLine).forEach((w) => {
            if (w._played) return;
            createLetterAnimations(w);
            w._played = true;
            const delay = Math.max(0, w.startTimeMs - progressMs);
            if (w._colorAnim) {
              w._colorAnim.effect.updateTiming({ delay });
              w._colorAnim.currentTime = Math.max(0, progressMs - w.startTimeMs);
              if (isTrackPlaying()) w._colorAnim.play();
              else w._colorAnim.pause();
            }
            if (w._anims?.length) {
              w._el?.classList.add("long-dance");
              w._anims.forEach((anim) => {
                const baseDelay = anim._baseDelay || 0;
                anim.effect.updateTiming({ delay: delay + baseDelay });
                anim.currentTime = Math.max(0, progressMs - w.startTimeMs);
                if (isTrackPlaying()) anim.play();
                else anim.pause();
              });
            }
          }));
      }

      if (activeIdx !== lastActiveLineIndex) {
        lastActiveLineIndex = activeIdx;

        if (activeIdx >= 0 && !userScrolling && S("autoScroll")) {
          const target = lineEls[activeIdx];

          if (target) {
            scrollEl.scrollTo({
              top: target.offsetTop - scrollEl.offsetTop + target.offsetHeight / 2 - scrollEl.clientHeight * (S("scrollPos") / 100),
              behavior: S("smoothScroll") ? "smooth" : "auto"
            });
          }
        }
      }
    }

    rafId = requestAnimationFrame(updateSync);
  }

  async function loadCurrentTrackLyrics() {
    const requestId = ++lyricsRequestId;
    const track = getTrackInfo();
    if (!track) {
      isLoading = false;
      lastError = null;
      currentTrackUri = null;
      lastSyncProgressMs = null;
      titleEl.textContent = "No track playing";
      artistEl.textContent = "";
      coverEl.src = "";
      bgArtEl.style.backgroundImage = "";
      currentLyrics = null;
      renderLyrics();
      return;
    }

    if (track.uri === currentTrackUri && currentLyrics) {
      return;
    }
    loadAudioEnvelope(track.uri); // async; dots breathe until it arrives

    currentTrackUri = track.uri;
    songOffsetMs = getTrackOverride(track.uri).offsetMs || 0;
    fillSongEdit?.();
    lastSpotifyProgress = 0;
    lastSpotifyPerfTime = 0;
    lastSyncProgressMs = null;
    lastActiveLineIndex = -1;
    titleEl.textContent = track.title;
    artistEl.textContent = track.artists;
    if (coverEl.getAttribute("src") !== track.cover) {
      coverEl.classList.add("swapping"); // fades back in on load (see createUI)
      coverEl.src = track.cover;
    }
    bgArtEl.style.backgroundImage = track.cover ? `url("${track.cover}")` : "";

    updatePotatoes(track);

    const cachedLyrics = lyricsCache.get(track.uri);

    if (cachedLyrics) {
      console.log("[Upgraded Lyrics] Using cached lyrics:", track.title);

      lyricsCache.delete(track.uri);
      currentLyrics = cachedLyrics;
      isLoading = false;
      lastError = null;
      renderLyrics();
      return;
    }

    isLoading = true;
    lastError = null;
    currentLyrics = null;
    renderLyrics();

    // Reuse an in-flight preload for this track instead of fetching twice.
    const pending = preloadPromises.get(track.uri);
    preloadPromises.delete(track.uri);

    // Show the first lyrics that arrive, then swap in better ones as they come.
    const showLyrics = (lyrics) => {
      if (requestId !== lyricsRequestId || lyrics === currentLyrics) return;
      currentLyrics = lyrics;
      isLoading = false;
      lastError = null;
      renderLyrics();
    };

    try {
      showLyrics(await (pending || fetchLyricsForTrack(track, showLyrics)));
    } catch (err) {
      if (requestId !== lyricsRequestId) return;
      lastError = err?.message || "UNKNOWN_ERROR";
      isLoading = false;
      renderLyrics();
    }
  }

  // Quick settings › Source: show another source's lyrics for this song.
  function pickLyricsSource(lyrics) {
    if (!lyrics || lyrics === currentLyrics) return;
    lyricsRequestId++; // a slower source arriving later must not swap it back
    resetWordAnimations(); // stop the old source's animations
    currentLyrics = lyrics;
    isLoading = false;
    lastError = null;
    resetWordAnimations(); // clear state left from an earlier showing of this source
    renderLyrics();
  }

  // ============================================================================
  // OVERLAY & SPICETIFY INTEGRATION
  // ============================================================================
  // Spotify draws minimise/maximise/close natively on Windows, so CSS cannot hide them: ask the desktop shell.
  const WINDOW_BUTTONS_HIDDEN_KEY = "upgraded-lyrics:WINDOW_BUTTONS_HIDDEN";
  function setWindowButtons(show) {
    try {
      const platform = Spicetify.Platform || {};
      const api = Object.values(platform).find((v) => typeof v?.setWindowButtonsVisibility === "function");
      const call = api
        ? api.setWindowButtonsVisibility(show)
        : platform.ControlMessageAPI?._updateUiClient?.setButtonsVisibility?.({ showButtons: show });
      Promise.resolve(call).catch((err) => console.warn("[Upgraded Lyrics] window buttons:", err));
      if (show) localStorage.removeItem(WINDOW_BUTTONS_HIDDEN_KEY);
      else localStorage.setItem(WINDOW_BUTTONS_HIDDEN_KEY, "1");
    } catch (err) {
      console.warn("[Upgraded Lyrics] window buttons:", err);
    }
  }
  // Spotify reloaded while lyrics were open: bring the buttons back.
  if (localStorage.getItem(WINDOW_BUTTONS_HIDDEN_KEY)) setWindowButtons(true);
  window.addEventListener("beforeunload", () => isOpen && setWindowButtons(true));

  function openOverlay() {
    isOpen = true;
    overlayEl.classList.add("open");
    if (S("hideWindowButtons")) setWindowButtons(false);
    loadCurrentTrackLyrics();
    cancelAnimationFrame(rafId);
    rafId = requestAnimationFrame(updateSync);
  }

  function closeOverlay() {
    isOpen = false;
    overlayEl.classList.remove("open");
    if (localStorage.getItem(WINDOW_BUTTONS_HIDDEN_KEY)) setWindowButtons(true);
    cancelAnimationFrame(rafId);
  }

  function toggleOverlay() {
    if (isOpen) {
      closeOverlay();
    } else {
      openOverlay();
    }
  }

  createUI();

  // Add Playbar button in Spotify
  new Spicetify.Playbar.Button(
    "Upgraded Lyrics",
    `<svg role="img" height="16" width="16" viewBox="0 0 16 16" fill="currentColor"><path d="M13.5 1.5a1.5 1.5 0 0 1 1.5 1.5v7.5a2.5 2.5 0 1 1-1.5-2.29V4.56l-7 1.75v6.19a2.5 2.5 0 1 1-1.5-2.29V4.5a1.5 1.5 0 0 1 1.14-1.45l7-1.75a1.5 1.5 0 0 1 .36-.05z"/></svg>`,
    toggleOverlay,
    false
  );

  // Listen for track changes
  Spicetify.Player.addEventListener("songchange", () => {
    if (isOpen) {
      loadCurrentTrackLyrics();
    } else {
      lyricsRequestId++;
      currentTrackUri = null;
    }
    
    setTimeout(preloadNextTrackLyrics, S("preloadDelayMs"));
  });
  setTimeout(preloadNextTrackLyrics, S("preloadStartupMs"));
})();