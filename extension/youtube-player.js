"use strict";

// Scope: only a visibly separate SavePop playback tab for a specific job.
// Do not inspect requests, account data or protected media. Copy only media
// bytes the player itself successfully submitted to a clear MediaSource.
(() => {
  const marker = /^#savepop-([0-9a-f-]{36})$/.exec(location.hash)?.[1];
  if (!marker || top !== self || location.origin !== "https://www.youtube.com" ||
      location.pathname !== "/watch") return;
  const id = new URL(location.href).searchParams.get("v");
  function begin(event) {
    if (event.source !== window || event.origin !== location.origin || event.data?.savePopPlayer !== marker ||
        event.data.plan?.id !== id || !event.ports?.[0]) return;
    window.removeEventListener("message", begin);
    readPlayback(event.data.plan, event.ports[0]);
  }
  window.addEventListener("message", begin);

  function readPlayback(plan, port) {
    const player = () => document.getElementById("movie_player");
    const media = () => player()?.querySelector("video.html5-main-video") || player()?.querySelector("video");
    const ad = () => player()?.classList.contains("ad-showing") || player()?.classList.contains("ad-interrupting");
    const tracks = new WeakMap();
    const source = MediaSource.prototype, buffer = SourceBuffer.prototype;
    const add = source.addSourceBuffer, append = buffer.appendBuffer;
    let stopped = false, timer, chosen = false, started = false, checkedStart = false, previous = 0;
    let video = false, audio = false, last = Date.now(), lastReport = 0, finishedAt = 0;
    let switchingSince = 0, requestedSwitch = false, waitingTitle = "";
    function stop(kind, seconds) {
      if (stopped) return;
      stopped = true;
      clearInterval(timer);
      if (source.addSourceBuffer === register) source.addSourceBuffer = add;
      if (buffer.appendBuffer === accept) buffer.appendBuffer = append;
      document.removeEventListener("encrypted", protectedContent, true);
      document.removeEventListener("loadedmetadata", selectAtStart, true);
      if (waitingTitle && document.title.startsWith("SavePop · 正在切换画质 ")) document.title = waitingTitle;
      if (kind) port.postMessage({ kind, seconds });
      port.close();
    }
    function protectedContent() { stop("protected"); }
    function register(type) {
      const result = add.apply(this, arguments);
      const kind = /^(audio|video)\/(?:mp4|webm)\b/i.exec(type)?.[1];
      if (kind) tracks.set(result, kind.toLowerCase());
      return result;
    }
    function accept(input) {
      const result = append.apply(this, arguments);
      if (stopped || ad()) return result;
      try {
        const element = media();
        if (element?.mediaKeys) { protectedContent(); return result; }
        const kind = tracks.get(this);
        if (!kind || !input?.byteLength) return result;
        const current = player()?.getVideoData?.()?.video_id;
        if (current && current !== id) return result;
        const contents = ArrayBuffer.isView(input)
          ? new Uint8Array(input.buffer, input.byteOffset, input.byteLength) : new Uint8Array(input);
        if (contents.length > 32 * 1024 * 1024) { stop("unsupported"); return result; }
        const bytes = contents.slice().buffer;
        if (kind === "video") video = true;
        else audio = true;
        port.postMessage({ kind, bytes }, [bytes]);
        last = Date.now();
      } catch { stop("unsupported"); }
      return result;
    }

    // Short clips may be entirely buffered at the automatic preview quality
    // before the first timer tick. Request the target as soon as the player
    // exposes it, then check the actual decoded dimensions before continuing.
    function choose(p, switchNow) {
      if (!p?.getAvailableQualityLevels?.()?.includes(plan.quality)) return;
      if (!chosen || (switchNow && !requestedSwitch)) {
        p.setPlaybackQualityRange?.(plan.quality, plan.quality);
        chosen = true;
      }
      if (switchNow && !requestedSwitch) {
        requestedSwitch = true;
        p.setPlaybackQuality?.(plan.quality);
      }
    }
    function selectAtStart(event) {
      const p = player();
      if (checkedStart || ad() || event.target !== media()) return;
      try {
        if (p?.getVideoData?.()?.video_id === id) choose(p, false);
      } catch { /* A partially initialized player may not yet accept a quality hint. */ }
    }

    function tick() {
      const now = Date.now();
      if (new URL(location.href).searchParams.get("v") !== id) return stop("closed");
      const idleLimit = !audio && !video && !ad() ? 65000 : 95000;
      if (now - last > idleLimit) return stop("stalled");
      if (now - lastReport > 1500) {
        port.postMessage({ kind: "progress", seconds: previous });
        lastReport = now;
      }
      const p = player(), v = media();
      if (!p || !v || ad()) return;
      if (v.mediaKeys) return protectedContent();
      const status = p.getPlayerResponse?.()?.playabilityStatus?.status;
      if (status === "LOGIN_REQUIRED" || status === "AGE_CHECK_REQUIRED") return stop("verify");
      if (status === "UNPLAYABLE" || status === "ERROR") return stop("unsupported");
      const current = p.getVideoData?.()?.video_id;
      if (current && current !== id) return stop("closed");
      if (!chosen && current === id) choose(p, false);
      if (!started && current === id) {
        started = true;
        v.muted = true;
        if (v.paused) v.play().catch(error => {
          if (error?.name === "NotAllowedError" && v.paused && !ad()) stop("blocked");
        });
      }
      if (v.error) return stop("unsupported");
      if (!Number.isFinite(v.duration) || Math.abs(v.duration - plan.seconds) > 1.5 || !v.buffered.length) return;
      if (!checkedStart && v.videoHeight !== plan.height) {
        if (!switchingSince) switchingSince = now;
        if (now - switchingSince > 16000) return stop("quality");
        if (v.videoHeight > 0 && current === id) {
          choose(p, true);
          const label = "SavePop · 正在切换画质 " + v.videoHeight + "p → " + plan.height + "p";
          if (document.title !== label) {
            if (!waitingTitle) waitingTitle = document.title;
            document.title = label;
          }
        }
        return;
      }
      if (!checkedStart) {
        // CurrentTime is often zero before the first ranges arrive. A seek
        // after appending a resumed range would leave the file out of order.
        if (v.buffered.start(0) > 0.5) return stop("invalid");
        if (waitingTitle) document.title = waitingTitle;
        checkedStart = true;
        if (v.currentTime > 0.1) v.currentTime = 0;
        // Only this muted media element, never the account's player settings.
        v.playbackRate = 2;
      }
      const end = v.buffered.end(v.buffered.length - 1);
      if (end > previous) previous = end;
      if (v.currentTime > 12 && (!video || !audio)) return stop("unsupported");
      if (v.currentTime > 18 && v.videoHeight !== plan.height) return stop("quality");
      if (!video || !audio || end < v.duration - 0.22) return;
      if (!finishedAt) finishedAt = now;
      if (now - finishedAt < 900) return;
      if (v.videoHeight !== plan.height) return stop("quality");
      stop("done", v.duration);
    }

    port.onmessage = () => stop(null);
    document.addEventListener("encrypted", protectedContent, true);
    document.addEventListener("loadedmetadata", selectAtStart, true);
    source.addSourceBuffer = register;
    buffer.appendBuffer = accept;
    timer = setInterval(() => {
      try { tick(); } catch { stop("unsupported"); }
    }, 300);
  }
})();
