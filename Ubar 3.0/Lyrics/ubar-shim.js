// UBAR stand-in for the Spicetify APIs that upgraded-lyrics.js uses.
// Player state comes from UBAR (Windows media session) as chrome.webview messages;
// player commands go back the same way. See LyricsWebWindow.cs for the other side.
(() => {
  const host = window.chrome?.webview;
  const send = (msg) => host?.postMessage(msg);
  const listeners = { songchange: [], onplaypause: [] };
  let state = null;

  // The extension's "C# server" source: UBAR answers /lyrics itself on this origin.
  localStorage.setItem("upgraded-lyrics:API_BASE_URL", `${location.origin}/v1`);

  // Keeps the extension off Spicetify's public CORS proxy: without a {url} placeholder this answers 403,
  // and the extension then uses CosmosAsync below.
  localStorage.setItem("spicetify:corsProxyTemplate", `${location.origin}/proxy`);

  const Player = {
    data: null,
    // The media session reports a position plus when it was taken; extrapolate while playing.
    getProgress() {
      if (!state) return 0;
      let ms = state.positionMs;
      if (!state.isPaused) {
        const since = Date.now() - state.updatedAt;
        if (since > 0 && since < 10000) ms += since;
      }
      return Math.max(0, state.durationMs > 0 ? Math.min(ms, state.durationMs) : ms);
    },
    togglePlay: () => send({ cmd: "toggle" }),
    next: () => send({ cmd: "next" }),
    back: () => send({ cmd: "prev" }),
    seek(ms) {
      ms = Math.max(0, Math.round(ms));
      if (state) { state.positionMs = ms; state.updatedAt = Date.now(); } // until UBAR confirms
      send({ cmd: "seek", ms });
    },
    addEventListener: (type, fn) => listeners[type]?.push(fn),
  };

  const fire = (type) => listeners[type].forEach((fn) => {
    try { fn(); } catch (err) { console.error("[UBAR shim]", type, err); }
  });

  host?.addEventListener("message", (e) => {
    const m = e.data;
    if (m?.type === "loudness") { window.__ubarLoudness = m.value; return; }
    if (m?.type !== "state") return;
    const prev = state;
    state = m;
    if (!m.meter) window.__ubarLoudness = undefined;
    Player.data = m.title
      ? {
          isPaused: m.isPaused,
          item: {
            uri: `ubar:track:${m.id}`,
            name: m.title,
            artists: [{ name: m.artist }],
            album: { name: m.album, images: m.cover ? [{ url: m.cover }] : [] },
            duration: { milliseconds: m.durationMs },
          },
        }
      : null;
    if (prev?.id !== m.id) fire("songchange");
    if (prev?.isPaused !== m.isPaused) fire("onplaypause");
  });

  // Spotify's per-track audio analysis has no Windows equivalent. One flat segment lets the
  // extension's beat code run; loudnessAt (patched) then reads UBAR's live output meter.
  // No meter: null, so the dots use the extension's own breathe animation.
  const getAudioData = async () => (state?.meter
    ? { segments: [{ start: 0, loudness_max_time: 0, loudness_start: -60, loudness_max: 0 }] }
    : null);

  // Provider sites that send no CORS header: the extension falls back to CosmosAsync (Spotify's
  // network layer). UBAR proxies those requests instead: https, lyrics hosts only (LyricsWebWindow).
  const CosmosAsync = {
    async get(url, _body, headers) {
      const q = new URLSearchParams({ url });
      if (headers?.Referer) q.set("referer", headers.Referer);
      const res = await fetch(`${location.origin}/proxy?${q}`);
      if (!res.ok) throw new Error(`UBAR proxy ${res.status} for ${url}`);
      const text = await res.text();
      try { return JSON.parse(text); } catch { return text; }
    },
  };

  // The extension adds a Spotify playbar button that toggles its overlay; UBAR's window is the
  // overlay, so open it straight away.
  class Button {
    constructor(_label, _icon, onClick) { setTimeout(onClick, 0); }
  }

  window.Spicetify = {
    Player,
    Platform: {}, // only used to hide Spotify's own window buttons
    Playbar: { Button },
    Queue: undefined, // Windows does not expose the queue: next-track preload stays off
    showNotification: (text) => console.log("[Upgraded Lyrics]", text),
    getAudioData,
    CosmosAsync,
  };

  // Closing the overlay (its X or Esc) closes UBAR's window.
  window.addEventListener("load", () => {
    const overlay = document.getElementById("upgraded-lyrics-overlay");
    if (!overlay) return;
    new MutationObserver(() => {
      if (!overlay.classList.contains("open")) send({ cmd: "close" });
    }).observe(overlay, { attributes: true, attributeFilter: ["class"] });
  });

  send({ cmd: "ready" });
})();
