"use strict";

// This service worker is the only component making a signed-in request. A native
// task can provide one video ID, never an arbitrary destination, method or header.
const SavePopYouTube = (() => {
  const origin = "https://www.youtube.com";
  const permission = { origins: [origin + "/*"] };
  const alarm = "savepop-youtube-bridge";
  const code = /^[\w-]{11}$/;
  let port, active, revision = 0, reconnectScheduled = false;

  function playerFrom(html) {
    const marker = /\b(?:var\s+)?ytInitialPlayerResponse\s*=\s*(?=\{)/g;
    const start = marker.exec(html);
    if (!start) return null;
    let depth = 0, quoted = false;
    for (let i = marker.lastIndex; i < html.length; i++) {
      const c = html[i];
      if (quoted && c === "\\") { i++; continue; }
      if (c === '"') quoted = !quoted;
      if (quoted) continue;
      if (c === "{") depth++;
      if (c === "}" && --depth === 0) {
        try { return JSON.parse(html.slice(marker.lastIndex, i + 1)); }
        catch { return null; }
      }
    }
    return null;
  }

  function mediaUrl(value) {
    if (typeof value !== "string" || value.length > 6000 || /[\s\\]/.test(value)) return null;
    try {
      const u = new URL(value);
      if (u.protocol === "https:" && !u.port && !u.username && !u.password && !u.hash &&
          u.hostname.endsWith(".googlevideo.com") && u.pathname === "/videoplayback" && u.search) return value;
    } catch { /* Missing, protected or malformed media. */ }
    return null;
  }

  function track(f) {
    if (!f || f.drmFamilies?.length || f.drmTrackType || f.isDrc || f.type === "FORMAT_STREAM_TYPE_OTF" ||
        f.audioTrack?.audioIsDefault === false) return null;
    const audio = /^audio\/(mp4|webm)\b/.test(f.mimeType);
    if (!audio && !/^video\/mp4\b/.test(f.mimeType)) return null;
    const codecs = /codecs="([^"]+)"/.exec(f.mimeType)?.[1].split(",").map(s => s.trim()) || [];
    const videoCodec = codecs.find(c => /^(avc1|av01|vp09|vp9|hvc1|hev1)\b/.test(c));
    const audioCodec = codecs.find(c => /^(mp4a|opus)\b/.test(c));
    const { itag, width = 0, height = 0, fps = 0, bitrate = 0 } = f;
    if (!(audio ? audioCodec : videoCodec && width > 0 && height > 0) ||
        ![itag, width, height, fps, bitrate].every(n => Number.isSafeInteger(n) && n >= 0)) return null;
    const ext = audio ? (f.mimeType.startsWith("audio/mp4") ? "m4a" : "webm") : "mp4";
    return { itag, url: mediaUrl(f.url), ext, width, height, fps, bitrate,
      video: videoCodec || "none", audio: audioCodec || "none" };
  }

  // Return only the requested tracks. No page HTML, account identifiers, cookies
  // or player diagnostics are sent to the native app or persisted by the worker.
  function select(html, task) {
    const player = playerFrom(html);
    const play = player?.playabilityStatus?.status;
    if (play === "LOGIN_REQUIRED" || play === "AGE_CHECK_REQUIRED" ||
        play === "CONTENT_CHECK_REQUIRED") return { state: "verify" };
    if (play && play !== "OK") return { state: "restricted" };
    const loggedOut = player?.responseContext?.mainAppWebResponseContext?.loggedOut;
    if (loggedOut === true || /"LOGGED_IN"\s*:\s*false\b/.test(html)) return { state: "signedOut" };
    if (loggedOut !== false && !/"LOGGED_IN"\s*:\s*true\b/.test(html)) return { state: "unknown" };
    const detail = player?.videoDetails, data = player?.streamingData;
    const seconds = Number(detail?.lengthSeconds);
    if (play !== "OK" || detail?.videoId !== task.id || !data || detail.isLive || !Number.isFinite(seconds) ||
        seconds <= 0 || seconds > 604800) return { state: "unavailable" };
    const formats = [data.adaptiveFormats, data.formats].flatMap(a => Array.isArray(a) ? a.slice(0, 256) : []);
    const tracks = formats.map(track).filter(Boolean);
    const title = typeof detail.title === "string" && !/https?:\/\//i.test(detail.title)
      ? detail.title.replace(/[\u0000-\u001f]/g, " ").trim().slice(0, 200) : "";
    const name = title || "YouTube " + task.id;
    const audio = tracks.filter(t => t.video === "none" && t.url && (task.audio || t.ext === "m4a"))
      .sort((a,b) => b.bitrate - a.bitrate)[0];
    const videos = tracks.filter(t => t.video !== "none" && (!task.height || t.height <= task.height))
      .sort((a,b) => b.height - a.height || b.fps - a.fps || b.bitrate - a.bitrate);
    const video = videos.find(t => t.url && (audio || t.audio !== "none"));
    let chosen;
    if (task.audio && audio) chosen = [audio];
    else {
      // Never silently substitute a lower-quality preview for a protected stream.
      if (!video || video.height !== videos[0].height || video.fps !== videos[0].fps) {
        if (task.acceptsPlayback && data.serverAbrStreamingUrl && !detail.isPrivate && !detail.isLive &&
            !formats.some(f => f?.drmFamilies?.length || f?.drmTrackType)) {
          const top = formats.filter(f => f?.width > 0 && f.height > 0 && (!task.height || f.height <= task.height) &&
            /^video\/(mp4|webm)\b/.test(f.mimeType) && /^(hd\d+|tiny|small|large|medium|highres)$/.test(f.quality))
            .sort((a, b) => b.height - a.height || b.fps - a.fps)[0];
          if (top) return { state: "player", title: name, seconds, width: top.width, height: top.height,
            fps: top.fps || 0, quality: top.quality };
        }
        return { state: "unavailable" };
      }
      chosen = video.audio !== "none" ? [video] : [video, audio];
    }
    return { state: "signedIn", seconds, title: name, tracks: chosen };
  }

  async function readPage(task, signal, inspect = false) {
    const response = await fetch(origin + "/watch?v=" + task.id, {
      method: "GET", credentials: "include", cache: "no-store", redirect: "error",
      referrerPolicy: "no-referrer", signal
    });
    if (response.status === 429) return { state: "limited" };
    if ([401,403].includes(response.status)) return { state: "verify" };
    if (!response.ok || !response.body || !response.headers.get("content-type")?.includes("text/html"))
      return { state: "network" };
    const reader = response.body.getReader(), decoder = new TextDecoder();
    let html = "", bytes = 0;
    try {
      while (true) {
        const { done, value } = await reader.read();
        if (done) break;
        bytes += value.byteLength;
        if (bytes > 8 * 1024 * 1024) return { state: "unavailable" };
        html += decoder.decode(value, { stream: true });
      }
      html += decoder.decode();
      const result = select(html, task);
      if (!inspect) return result;
      const player = playerFrom(html);
      if (player?.videoDetails?.videoId !== task.id || player.playabilityStatus?.status !== "OK")
        return { state: result.state };
      const data = player.streamingData;
      const all = [data?.adaptiveFormats, data?.formats].flatMap(a => Array.isArray(a) ? a.slice(0, 256) : []);
      const direct = all.map(track).filter(t => t?.url);
      return { state: result.state, seconds: Number(player.videoDetails.lengthSeconds),
        height: Math.max(0, ...all.map(t => Number(t?.height) || 0)),
        formats: all.length, video: direct.filter(f => f.video !== "none").length,
        audio: direct.filter(f => f.audio !== "none").length,
        adaptive: Boolean(data?.serverAbrStreamingUrl), playlist: Boolean(data?.hlsManifestUrl) };
    } finally { await reader.cancel().catch(() => {}); }
  }

  async function enabled() {
    return !chrome.extension?.inIncognitoContext &&
      (await chrome.storage.local.get("youtubeEdgeEnabled")).youtubeEdgeEnabled === true &&
      await chrome.permissions.contains(permission);
  }

  function report(state) {
    return chrome.storage.session.set({ youtubeEdgeState: state }).catch(() => {});
  }

  async function respond(source, task) {
    if (source !== port || active || typeof task?.id !== "string" || !code.test(task.id) ||
        !Number.isSafeInteger(task.key) || typeof task.audio !== "boolean" ||
        !Number.isInteger(task.height) || task.height < 0 || task.height > 16384) return;
    const controller = active = new AbortController();
    requests++;
    const timer = setTimeout(() => controller.abort(), 25000);
    try {
      if (!await enabled() || source !== port) return;
      let answer;
      try { answer = await readPage(task, controller.signal); }
      catch { answer = { state: "network" }; }
      if (source !== port || !await enabled()) return;
      let reply = { key: task.key, id: task.id, ...answer };
      if (new TextEncoder().encode(JSON.stringify(reply)).length > 16384)
        reply = { key: task.key, id: task.id, state: "unavailable" };
      source.postMessage(reply);
      clearTimeout(timer);
      await report(reply.state === "player" ? "waiting" : reply.state);
      if (reply.state === "player" && source === port && !controller.signal.aborted)
        await playback(source, reply, controller.signal);
    } finally {
      clearTimeout(timer);
      if (active === controller) active = null;
      requests--;
    }
  }

  // A fresh, muted tab belongs to exactly one task. Ordinary tabs, other
  // extensions and frames cannot send packets on its native connection.
  async function playback(source, plan, signal) {
    const marker = crypto.randomUUID();
    // Explicitly request the first segment. Without a positive timestamp the
    // signed-in player may restore a point halfway through the video.
    const page = origin + "/watch?v=" + plan.id + "&t=1s#savepop-" + marker;
    let tabId, channel, wakeTimer, sequence = 0, stopped = false, receiving = false, end;
    let last = Date.now(), seconds = 0;
    const completion = new Promise(resolve => { end = resolve; });
    function send(fields) {
      if (source === port && !signal.aborted)
        source.postMessage({ key: plan.key, seq: sequence++, ...fields });
    }
    function finish(kind) {
      if (stopped) return;
      stopped = true;
      try { send({ kind, seconds, end: true }); }
      finally { end(kind); }
    }
    function receive(message) {
      if (stopped) return;
      last = Date.now();
      const kind = message?.kind;
      if (kind === "video" || kind === "audio") {
        if (typeof message.data !== "string" || message.data.length > 245760) return finish("invalid");
        if (!receiving) {
          receiving = true;
          void report("player");
        }
        send({ kind, data: message.data });
        return;
      }
      if (kind === "progress" || kind === "done") {
        if (!Number.isFinite(message.seconds) || message.seconds < 0 || message.seconds > plan.seconds + 2)
          return finish("invalid");
        seconds = message.seconds;
        if (kind === "done") finish(kind);
      } else finish(["protected", "verify", "quality", "unsupported", "stalled", "blocked"].includes(kind) ? kind : "invalid");
    }
    function accept(client) {
      const sender = client.sender;
      if (stopped || channel || !Number.isInteger(tabId) || sender?.id !== chrome.runtime.id ||
          sender.tab?.id !== tabId || sender.frameId !== 0 || sender.tab.incognito ||
          client.name !== "savepop-player:" + marker || sender.url?.split("#")[0] !== page.split("#")[0]) return;
      channel = client;
      client.onMessage.addListener(receive);
      client.onDisconnect.addListener(() => { void chrome.runtime.lastError; finish("closed"); });
      client.postMessage({ id: plan.id, seconds: plan.seconds, height: plan.height, quality: plan.quality });
    }
    function stop() { finish("closed"); }
    // Some Edge windows defer initial playback until first shown. Give normal
    // background playback a head start and only ever raise our own popup once.
    async function showIfWaiting(windowId) {
      const waiting = () => !stopped && !receiving && source === port && !signal.aborted;
      if (!waiting() || !Number.isInteger(windowId) || !await enabled()) return;
      const popup = await chrome.windows.get(windowId, { populate: true });
      const tab = popup.tabs?.[0];
      if (!waiting() || popup.type !== "popup" || popup.focused || popup.state !== "normal" ||
          popup.tabs?.length !== 1 || tab?.id !== tabId || !tab.active || !tab.mutedInfo?.muted ||
          tab.url !== page || tab.pendingUrl) return;
      await chrome.windows.update(windowId, { focused: true });
    }
    signal.addEventListener("abort", stop, { once: true });
    chrome.runtime.onConnect.addListener(accept);
    const heartbeat = setInterval(() => {
      if (stopped) return;
      if (Date.now() - last > 35000) finish("stalled");
      else send({ kind: "progress", seconds });
    }, 2500);
    try {
      const win = await chrome.windows.create({ type: "popup", focused: false, url: "about:blank",
        width: 1056, height: 672 });
      tabId = win.tabs?.[0]?.id;
      if (!Number.isInteger(tabId) || stopped || !await enabled()) throw new Error();
      await chrome.tabs.update(tabId, { muted: true });
      await chrome.tabs.update(tabId, { url: page });
      wakeTimer = setTimeout(() => {
        // A window closed or moved by the user no longer belongs to this step.
        void showIfWaiting(win.id).catch(() => {});
      }, 4000);
      const result = await completion;
      if (source === port && !signal.aborted) {
        const state = result === "done" ? "played" : ["closed", "invalid"].includes(result) ? "incomplete" : result;
        await report(state);
      }
    } catch { finish("closed"); }
    finally {
      clearTimeout(wakeTimer);
      clearInterval(heartbeat);
      signal.removeEventListener("abort", stop);
      chrome.runtime.onConnect.removeListener(accept);
      channel?.disconnect();
      if (Number.isInteger(tabId)) {
        const tab = await chrome.tabs.get(tabId).catch(() => null);
        if (tab?.url === page && !tab.pendingUrl) await chrome.tabs.remove(tabId).catch(() => {});
      }
    }
  }

  function close() {
    const old = port;
    port = null;
    active?.abort();
    active = null;
    old?.disconnect();
  }

  async function sync() {
    const now = ++revision;
    const allowed = await enabled().catch(() => false);
    if (now !== revision) return;
    if (!allowed) {
      close();
      await chrome.alarms.clear(alarm);
      await chrome.storage.session.remove("youtubeEdgeState");
      return;
    }
    if (port) return;
    const channel = port = chrome.runtime.connectNative("com.savepop.download");
    channel.onMessage.addListener(task => {
      if (port !== channel) return;
      if (task?.ready === true) { reconnectScheduled = false; void report("connected"); return; }
      void respond(channel, task).catch(() => { if (channel === port) close(); });
    });
    channel.onDisconnect.addListener(() => {
      void chrome.runtime.lastError;
      if (port !== channel) return;
      port = null;
      const interrupted = Boolean(active);
      active?.abort();
      active = null;
      void report("offline");
      // Cancelling a download closes its native relay. Recheck permission and
      // reconnect locally once, without replaying any request to YouTube.
      // An idle disconnect may be an update: keep the binaries unlocked.
      if (!reconnectScheduled) {
        reconnectScheduled = true;
        if (interrupted) {
          setTimeout(() => { if (!port) void sync().catch(() => report("offline")); }, 500);
        } else void chrome.alarms.create(alarm, { delayInMinutes: 1 });
      }
    });
    channel.postMessage({ action: "youtube-edge" });
  }

  function start() {
    const refresh = () => { void sync().catch(() => report("offline")); };
    chrome.storage.onChanged.addListener((changes, area) => {
      if (area === "local" && changes.youtubeEdgeEnabled) refresh();
    });
    chrome.permissions.onRemoved.addListener(removed => {
      if (removed.origins?.includes(permission.origins[0])) {
        close();
        void chrome.storage.local.remove("youtubeEdgeEnabled");
      }
    });
    chrome.runtime.onStartup.addListener(refresh);
    chrome.runtime.onInstalled.addListener(refresh);
    chrome.alarms.onAlarm.addListener(item => { if (item.name === alarm) refresh(); });
    refresh();
  }
  async function inspect(id) {
    if (typeof id !== "string" || !code.test(id) || !await enabled()) return { state: "disabled" };
    return readPage({ id, audio: false, height: 0 }, AbortSignal.timeout(25000), true);
  }
  return { start, select, playerFrom, mediaUrl, inspect };
})();

if (typeof document === "undefined" && chrome.runtime?.connectNative && chrome.permissions?.onRemoved && chrome.storage?.session)
  SavePopYouTube.start();
