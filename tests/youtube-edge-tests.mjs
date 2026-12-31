import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { setImmediate } from "node:timers/promises";
import vm from "node:vm";

const load = name => readFile(new URL("../extension/" + name, import.meta.url), "utf8");
const script = await load("youtube-edge.js");
const task = { id: "ABCDEFGHIJK", key: 1, height: 0, audio: false };
const root = "https://www.youtube.com";
const url = "https://rr1.example.googlevideo.com/videoplayback?itag=";
const tracks = [
  { itag: 18, mimeType: 'video/mp4; codecs="avc1, mp4a.40.2"', width: 640, height: 360, url: url + 18 },
  { itag: 401, mimeType: 'video/mp4; codecs="av01.0.12M.08"', width: 3840, height: 2160, fps: 60, url: url + 401 },
  { itag: 137, mimeType: 'video/mp4; codecs="avc1"', width: 1920, height: 1080, fps: 30, url: url + 137 },
  { itag: 140, mimeType: 'audio/mp4; codecs="mp4a.40.2"', bitrate: 130000, url: url + 140 },
  { itag: 251, mimeType: 'audio/webm; codecs="opus"', bitrate: 150000, url: url + 251 }
];
function page(overrides = {}) {
  return "var ytInitialPlayerResponse = " + JSON.stringify({
    responseContext: { mainAppWebResponseContext: { loggedOut: false }, privateMetadata: "never-send" },
    videoDetails: { title: 'sample " } ; { ', videoId: task.id, lengthSeconds: "23" },
    playabilityStatus: { status: "OK" },
    streamingData: { adaptiveFormats: tracks },
    ...overrides
  }) + "; var unrelated = {};";
}
const { select, mediaUrl } = vm.runInNewContext(script + "\nSavePopYouTube", { chrome: {}, URL });
test("Edge session is optional, YouTube-only and does not grant access to cookies", async () => {
  const manifest = JSON.parse(await load("manifest.json"));
  assert.deepEqual(manifest.optional_host_permissions, [root + "/*"]);
  assert.ok(![...manifest.permissions, ...manifest.optional_permissions].includes("cookies"));
  assert.ok(!manifest.host_permissions);
  assert.doesNotMatch(script, /document\.cookie|chrome\.cookies|localStorage|runtime\.onMessage/);
});
test("Edge selects the best MP4 and default m4a, preserves caps, audio and muxed fallback", () => {
  const chosen = (options, items = tracks) => Array.from(
    select(page({ streamingData: { formats: items } }), { ...task, ...options }).tracks, f => f.itag);
  assert.deepEqual(chosen({}), [401,140]);
  assert.deepEqual(chosen({ height: 1080 }), [137,140]);
  assert.deepEqual(chosen({ audio: true }), [251]);
  assert.deepEqual(chosen({}, [tracks[0]]), [18]);
  assert.deepEqual(chosen({}, [...tracks, { ...tracks[3], audioTrack: { audioIsDefault: false }, itag: 141, bitrate: 990000 }]), [401,140]);
  assert.ok(!JSON.stringify(select(page(), task)).includes("never-send"));
});
test("a different video, unverifiable session, blocked playback and missing top URL are not accepted", () => {
  assert.equal(select(page(), { ...task, id: "abcdefghijk" }).state, "unavailable");
  assert.equal(select(page({ responseContext: {} }), task).state, "unknown");
  assert.equal(select(page({ responseContext: { mainAppWebResponseContext: { loggedOut: true } } }), task).state, "signedOut");
  assert.equal(select(page({ playabilityStatus: { status: "LOGIN_REQUIRED" } }), task).state, "verify");
  assert.equal(select(page({ playabilityStatus: { status: "UNPLAYABLE" } }), task).state, "restricted");
  const partial = [tracks[0], { ...tracks[1], url: null }, tracks[3]];
  assert.equal(select(page({ streamingData: { adaptiveFormats: partial } }), task).state, "unavailable");
  assert.equal(select("var ytInitialPlayerResponse = {oops}", task).state, "unknown");
  for (const link of ["http://x.googlevideo.com/videoplayback?a=1", "https://x.googlevideo.com.evil.test/videoplayback?a=1",
    "https://x.googlevideo.com:8000/videoplayback?a=1","https://user@x.googlevideo.com/videoplayback?a=1",
    "https://x.googlevideo.com/redirect?file", url+"4#bad", "file:///tmp/test.mp4"]) assert.equal(mediaUrl(link), null);
});

function bridge(player = null) {
  const listener = () => ({
    addListener(fn) { this.emit = fn; },
    removeListener(fn) { if (this.emit === fn) delete this.emit; }
  });
  const changed = listener(), removed = listener(), messages = [], calls = [];
  const channel = { onMessage: listener(), onDisconnect: listener(), postMessage(msg) { messages.push(msg); },
    disconnect() { this.closed = true; } };
  const view = { enabled: false, allowed: false, messages, channel, calls, changed, removed,
    shortTimers: [], alarms: [] };
  const chrome = {
    storage: { onChanged: changed, local: { get: async () => ({ youtubeEdgeEnabled: view.enabled }),
      remove: async () => { view.enabled = false; } }, session: { set: async data => { view.state = data; }, remove: async () => {} } },
    runtime: { id: "test-extension", onStartup: listener(), onInstalled: listener(), connectNative: () => channel,
      onConnect: listener() },
    permissions: { contains: async () => view.allowed, onRemoved: removed },
    alarms: { onAlarm: listener(), clear: async () => {}, create: async name => view.alarms.push(name) }
  };
  const fetch = async (address, opts) => {
    calls.push({ address, opts });
    if (view.hold) await new Promise(resolve => opts.signal.addEventListener("abort", resolve));
    return new Response(page(player?.body), { headers: { "content-type": "text/html" } });
  };
  if (player) {
    player.raised = 0;
    Object.assign(player.tab, { active: true, mutedInfo: { muted: true } });
    chrome.windows = {
      create: async options => {
        player.popup = options;
        return { id: 36, tabs: [{ id: 25 }] };
      },
      get: async (id, options) => {
        assert.equal(id, 36);
        assert.equal(options.populate, true);
        return { type: "popup", focused: false, state: "normal", tabs: [player.tab], ...player.window };
      },
      update: async (id, options) => {
        assert.equal(id, 36);
        if (options.focused) player.raised++;
      }
    };
    chrome.tabs = {
      update: async (id, data) => { assert.equal(id, 25); Object.assign(player.tab, data); },
      get: async () => player.tab,
      remove: async id => { player.closed.push(id); }
    };
    player.connect = (sender = {}, name = "savepop-player:" + player.marker) => {
      const client = {
        name, sender: { id: chrome.runtime.id, tab: player.tab, frameId: 0, url: player.tab.url, ...sender },
        onMessage: listener(), onDisconnect: listener(), postMessage(plan) { this.plan = plan; },
        disconnect() { this.closed = true; }
      };
      chrome.runtime.onConnect.emit?.(client);
      return client;
    };
  }
  const schedule = (fn, ms) => {
    if (player && ms === 4000) { player.wake = fn; return 0; }
    return ms <= 1000 ? view.shortTimers.push(fn) : setTimeout(fn, ms);
  };
  vm.runInNewContext(script, { chrome, fetch, URL, TextDecoder, TextEncoder, AbortController,
    crypto: { randomUUID: () => player.marker },
    setInterval: fn => { player.heartbeat = fn; return 1; }, clearInterval: () => { delete player.heartbeat; },
    setTimeout: schedule, clearTimeout, requests: 0 });
  return view;
}
test("no automatic permission or network access, even with pre-existing host permission", async () => {
  const view = bridge();
  view.allowed = true;
  await setImmediate();
  assert.equal(view.messages.length, 0);
  view.enabled = true;
  view.changed.emit({ youtubeEdgeEnabled: {} }, "local");
  await setImmediate();
  assert.equal(view.messages[0].action, "youtube-edge");
  view.channel.onMessage.emit({ ...task, id: "bad_url" });
  await setImmediate();
  assert.equal(view.calls.length, 0);
  view.channel.onMessage.emit({ ...task, url: "https://example.invalid" });
  await setImmediate();
  assert.equal(view.calls[0].address, root + "/watch?v=" + task.id);
  assert.equal(view.calls[0].opts.credentials, "include");
  assert.equal(view.calls[0].opts.redirect, "error");
  assert.equal(view.messages[1].state, "signedIn");
  assert.equal(view.messages[1].key, task.key);
  assert.deepEqual(Object.keys(view.state), ["youtubeEdgeState"]);
});
test("revoking Edge access aborts a pending page read and invalidates its result", async () => {
  const view = bridge();
  view.allowed = view.enabled = view.hold = true;
  view.changed.emit({ youtubeEdgeEnabled: {} }, "local");
  await setImmediate();
  view.channel.onMessage.emit(task);
  await setImmediate();
  view.removed.emit({ origins: [root + "/*"] });
  await setImmediate();
  assert.ok(view.channel.closed && !view.enabled);
  assert.ok(view.calls[0].opts.signal.aborted);
  assert.equal(view.messages.length, 1);
});

test("a cancelled native job reconnects once without replaying the website request or overriding revocation", async () => {
  for (const revoke of [false, true]) {
    const view = bridge();
    view.enabled = view.allowed = view.hold = true;
    view.changed.emit({ youtubeEdgeEnabled: {} }, "local");
    await setImmediate();
    view.channel.onMessage.emit({ ready: true });
    view.channel.onMessage.emit(task);
    await setImmediate();
    view.channel.onDisconnect.emit();
    assert.equal(view.calls[0].opts.signal.aborted, true);
    assert.equal(view.shortTimers.length, 1);
    if (revoke) view.removed.emit({ origins: [root + "/*"] });
    view.shortTimers.shift()();
    await setImmediate();
    assert.equal(view.messages.filter(m => m.action === "youtube-edge").length, revoke ? 1 : 2);
    assert.equal(view.calls.length, 1);
    if (!revoke) view.channel.onDisconnect.emit();
    assert.equal(view.shortTimers.length, 0);
    assert.equal(view.alarms.length, 0);
  }
});

test("idle native disconnects still allow an in-place app upgrade", async () => {
  const view = bridge();
  view.enabled = view.allowed = true;
  view.changed.emit({ youtubeEdgeEnabled: {} }, "local");
  await setImmediate();
  view.channel.onMessage.emit({ ready: true });
  view.channel.onDisconnect.emit();
  assert.equal(view.shortTimers.length, 0);
  assert.equal(view.alarms.length, 1);
  assert.equal(view.calls.length, 0);
});

test("SABR requires a matching logged-in player and a playback-aware desktop", () => {
  const formats = [tracks[0], { ...tracks[1], url: null, quality: "hd2160" }, { ...tracks[2], url: null, quality: "hd1080" }];
  const stream = { serverAbrStreamingUrl: "not-for-the-desktop", adaptiveFormats: formats };
  const body = page({ streamingData: stream });
  const request = { ...task, acceptsPlayback: true };
  assert.equal(select(body, task).state, "unavailable");
  const plan = select(body, request);
  assert.equal(plan.state, "player");
  assert.equal(plan.height, 2160);
  assert.equal(select(body, { ...request, height: 1080 }).height, 1080);
  assert.ok(!JSON.stringify(plan).includes("not-for-the-desktop"));
  assert.equal(select(page({ streamingData: { ...stream, adaptiveFormats: [
    { ...formats[1], drmFamilies: ["protected"] }] } }), request).state, "unavailable");
});

async function openPlayback() {
  const player = { marker: "12345678-1234-1234-1234-123456789012", tab: { id: 25 }, closed: [],
    body: { streamingData: { serverAbrStreamingUrl: "not-for-the-desktop",
      adaptiveFormats: [tracks[0], { ...tracks[1], url: null, quality: "hd2160" }] } } };
  const view = bridge(player);
  view.allowed = view.enabled = true;
  view.changed.emit({ youtubeEdgeEnabled: {} }, "local");
  await setImmediate();
  view.channel.onMessage.emit({ ...task, acceptsPlayback: true });
  await setImmediate();
  assert.equal(view.messages[1].state, "player");
  assert.equal(view.state.youtubeEdgeState, "waiting");
  assert.equal(player.popup.focused, false);
  assert.equal(player.tab.muted, true);
  assert.equal(player.tab.url, root + "/watch?v=" + task.id + "&t=1s#savepop-" + player.marker);
  return { view, player };
}

test("only a still-waiting, muted and untouched SavePop popup can be brought forward", async () => {
  for (const reason of ["waiting", "arrived", "closed", "moved", "unmuted", "minimized", "focused", "revoked", "extra"]) {
    const { view, player } = await openPlayback();
    const client = player.connect();
    if (reason === "arrived") client.onMessage.emit({ kind: "video", data: "AA==" });
    if (reason === "closed") client.onDisconnect.emit();
    if (reason === "moved") player.tab.url = root + "/watch?v=other";
    if (reason === "unmuted") player.tab.mutedInfo.muted = false;
    if (reason === "minimized") player.window = { state: "minimized" };
    if (reason === "focused") player.window = { focused: true };
    if (reason === "revoked") view.removed.emit({ origins: [root + "/*"] });
    if (reason === "extra") player.window = { tabs: [player.tab, { id: 18 }] };
    player.wake();
    await setImmediate();
    assert.equal(player.raised, reason === "waiting" ? 1 : 0, reason);
    assert.equal(view.calls.length, 1);
    client.onDisconnect.emit();
  }
});

test("only the exact top-level tab can stream, and one job has one ordered terminal frame", async () => {
  const { view, player } = await openPlayback();
  for (const sender of [{ id: "other" }, { frameId: 1 }, { tab: { id: 26 } },
    { tab: { id: 25, incognito: true } }, { url: root + "/watch?v=another" }])
    assert.equal(player.connect(sender).plan, undefined);
  assert.equal(player.connect({}, "savepop-player:other").plan, undefined);
  const client = player.connect();
  assert.equal(client.plan.height, 2160);
  assert.equal(player.connect().plan, undefined);
  client.onMessage.emit({ kind: "video", data: "AA==" });
  client.onMessage.emit({ kind: "audio", data: "AQ==" });
  assert.equal(view.state.youtubeEdgeState, "player");
  client.onMessage.emit({ kind: "progress", seconds: 20 });
  player.heartbeat();
  client.onMessage.emit({ kind: "done", seconds: 23 });
  client.onDisconnect.emit();
  await setImmediate();
  assert.deepEqual(view.messages.slice(2).map(m => [m.kind, m.seq, m.key, !!m.end]),
    [["video", 0, 1, false], ["audio", 1, 1, false], ["progress", 2, 1, false], ["done", 3, 1, true]]);
  assert.deepEqual(player.closed, [25]);
  assert.equal(view.state.youtubeEdgeState, "played");
  assert.equal(player.heartbeat, undefined);
  assert.ok(client.closed);
});

test("revocation stops forwarding and never closes a playback tab subsequently used for another page", async () => {
  const { view, player } = await openPlayback();
  const client = player.connect();
  player.tab.url = "https://example.invalid/";
  view.removed.emit({ origins: [root + "/*"] });
  await setImmediate();
  client.onMessage.emit({ kind: "audio", data: "AA==" });
  assert.equal(view.messages.length, 2);
  assert.equal(view.enabled, false);
  assert.ok(view.channel.closed && client.closed);
  assert.equal(player.heartbeat, undefined);
  assert.deepEqual(player.closed, []);
});

test("an invalid frame or unexpected playback disconnect cannot report a completed video", async () => {
  for (const reason of ["closed", "protected", "invalid", "stalled", "quality", "blocked", "verify"]) {
    const { view, player } = await openPlayback();
    const client = player.connect();
    if (reason === "closed") client.onDisconnect.emit();
    else if (reason === "invalid") client.onMessage.emit({ kind: "video", data: "a".repeat(245761) });
    else client.onMessage.emit({ kind: reason });
    client.onMessage.emit({ kind: "done", seconds: 23 });
    await setImmediate();
    assert.equal(view.state.youtubeEdgeState, ["closed", "invalid"].includes(reason) ? "incomplete" : reason);
    assert.equal(view.messages.length, 3);
    assert.equal(view.messages.at(-1).kind, reason);
    assert.equal(view.messages.at(-1).end, true);
  }
});

test("normal YouTube tabs do not install player listeners or open a stream", async () => {
  for (const file of ["youtube-player.js", "youtube-stream.js"]) {
    const content = await load(file);
    for (const hash of ["", "#t=20", "#savepop-invalid"])
      vm.runInNewContext(content, { location: { hash } });
  }
});

test("playback checks the first buffered frame after metadata and rejects a resumed recording", async () => {
  const script = await load("youtube-player.js");
  for (const start of [0, 250]) {
    const marker = "12345678-1234-1234-1234-123456789012";
    const location = new URL(root + "/watch?v=" + task.id + "&t=1s#savepop-" + marker);
    const frames = [], events = {};
    const video = { currentTime: 0, duration: NaN, videoHeight: 1080, buffered: { length: 0 } };
    const player = { classList: { contains: () => false }, querySelector: () => video,
      getVideoData: () => ({ video_id: task.id }) };
    const window = { addEventListener(k, fn) { events[k] = fn; }, removeEventListener() {} };
    vm.runInNewContext(script, {
      MediaSource: class {}, SourceBuffer: class {}, URL, location, window, self: window, top: window,
      document: { ...window, getElementById: () => player },
      setInterval(fn) { events.tick = fn; return 1; }, clearInterval() {}
    });
    const plan = { id: task.id, seconds: 2763, height: 1080 };
    events.message({ source: window, origin: root, data: { plan, savePopPlayer: marker },
      ports: [{ postMessage(m) { frames.push(m); }, close() {} }] });
    events.tick();
    video.duration = plan.seconds;
    video.currentTime = start + 1;
    video.buffered = { length: 1, start: () => start, end: () => start + 6 };
    events.tick();
    assert.equal(video.muted, true);
    if (start === 0) {
      assert.equal(video.currentTime, 0);
      assert.equal(video.playbackRate, 2);
      assert.ok(frames.every(m => m.kind === "progress"));
    } else {
      assert.equal(frames.at(-1).kind, "invalid");
      assert.equal(video.currentTime, 251);
    }
  }
});

test("a short fully buffered preview waits for the requested frames and never finishes at lower quality", async () => {
  const script = await load("youtube-player.js");
  for (const switches of [true, false]) {
    let now = 10000;
    const events = {}, frames = [], changes = [], marker = "12345678-1234-1234-1234-123456789012";
    const location = new URL(root + "/watch?v=" + task.id + "&t=1s#savepop-" + marker);
    const v = { currentTime: 1, duration: 24, videoHeight: 1080, buffered: { length: 1, start: () => 0, end: () => 24 } };
    const player = { querySelector: () => v, classList: { contains: () => false },
      getVideoData: () => ({ video_id: task.id }), getAvailableQualityLevels: () => ["hd2160", "hd1080"],
      setPlaybackQualityRange: (lo, hi) => changes.push([lo,hi]), setPlaybackQuality: q => changes.push(q) };
    const window = { addEventListener(k, fn) { events[k] = fn; }, removeEventListener() {} };
    const doc = { ...window, title: "Video", getElementById: () => player };
    class SourceBuffer { appendBuffer() {} }
    class MediaSource { addSourceBuffer() { return new SourceBuffer(); } }
    vm.runInNewContext(script, {
      MediaSource, SourceBuffer, URL, location, window, self: window, top: window, document: doc,
      Date: { now: () => now }, setInterval(fn) { events.tick = fn; return 1; }, clearInterval() {}
    });
    const plan = { id: task.id, seconds: 24, height: 2160, quality: "hd2160" };
    events.message({ source: window, origin: root, data: { plan, savePopPlayer: marker },
      ports: [{ postMessage(m) { frames.push(m); }, close() {} }] });
    events.loadedmetadata({ target: v });
    assert.deepEqual(changes, [["hd2160", "hd2160"]]);
    for (const kind of ["video", "audio"]) new MediaSource().addSourceBuffer(kind + "/mp4").appendBuffer(new Uint8Array(4));
    events.tick();
    now += 2000;
    events.tick();
    assert.equal(changes.at(-1), "hd2160");
    assert.equal(v.playbackRate, undefined);
    assert.ok(!frames.some(m => m.kind === "done"));
    if (switches) {
      v.videoHeight = 2160;
      events.tick();
      assert.equal(doc.title, "Video");
      assert.equal(v.currentTime, 0);
      now += 1200;
    } else now += 16000;
    events.tick();
    assert.equal(frames.at(-1).kind, switches ? "done" : "quality");
  }
});

test("a private playback tab only forwards media after matching the job; encryption stops the capture", async () => {
  const events = {}, frames = [], marker = "12345678-1234-1234-1234-123456789012";
  class SourceBuffer { appendBuffer() { return true; } }
  class MediaSource { addSourceBuffer() { return new SourceBuffer(); } }
  const original = SourceBuffer.prototype.appendBuffer;
  const location = new URL(root + "/watch?v=" + task.id + "#savepop-" + marker);
  const window = { addEventListener: (k, fn) => { events[k] = fn; }, removeEventListener: k => { delete events[k]; } };
  const port = { postMessage: m => frames.push(m), close() {} };
  const doc = { ...window, getElementById: () => null };
  vm.runInNewContext(await load("youtube-player.js"), {
    MediaSource, SourceBuffer, URL, location, document: doc, window, self: window, top: window,
    setInterval: () => 1, clearInterval() {}
  });
  const enter = { source: window, origin: root, data: { plan: task, savePopPlayer: marker }, ports: [port] };
  events.message({ ...enter, origin: "https://example.invalid" });
  assert.equal(SourceBuffer.prototype.appendBuffer, original);
  events.message(enter);
  const buf = new MediaSource().addSourceBuffer("video/mp4");
  const sample = new Uint8Array([1, 2, 3, 4, 5]).subarray(1,4);
  assert.equal(buf.appendBuffer(sample), true);
  assert.equal(frames[0].kind, "video");
  assert.deepEqual([...new Uint8Array(frames[0].bytes)], [2,3,4]);
  events.encrypted();
  assert.equal(frames[1].kind, "protected");
  assert.equal(SourceBuffer.prototype.appendBuffer, original);
  buf.appendBuffer(sample);
  assert.equal(frames.length, 2);
});
