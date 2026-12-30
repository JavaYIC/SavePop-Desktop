// Offline checks for the Edge extension. No Edge profile, native host or network is used.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { setImmediate } from "node:timers/promises";
import vm from "node:vm";
import "./file-handoff-tests.mjs";
import "./youtube-edge-tests.mjs";

const load = name => readFile(new URL("../extension/" + name, import.meta.url), "utf8");
const [targets, background, popup] = await Promise.all(["media-target.js", "background.js", "popup.js"].map(load));
const floating = await load("floating.js");
const context = { URL };
vm.runInNewContext(targets, context);
vm.runInNewContext(await load("post-page.js"), context);
const { SavePopPost } = context;
const { webUrl, videoPage, downloadAddress } = context.SavePopMedia;
const yt = "https://www.youtube.com/watch?v=abcdefghijk";
const bili = "https://www.bilibili.com/video/BV1234567890";
const page = "https://example.invalid/watch";
const mp4 = "https://example.invalid/movie.mp4?q=x&v=1";

test("YouTube details and Shorts prefer the page over preview media", () => {
  assert.equal(downloadAddress(yt + "&list=other", mp4), yt);
  assert.equal(videoPage("https://www.youtube.com/shorts/abcdefghijk"), yt);
  assert.equal(videoPage("https://youtu.be/abcdefghijk"), yt);
  assert.equal(downloadAddress("https://www.youtube.com/", mp4), null);
});

test("Bilibili detail and embedded pages preserve the video part", () => {
  assert.equal(videoPage(bili + "/?p=2&tracking=extra"), bili + "?p=2");
  assert.equal(videoPage("https://player.bilibili.com/player.html?bvid=BV1234567890&page=3"), bili + "?p=3");
  assert.equal(downloadAddress("https://www.bilibili.com/", mp4), null);
});

// Detail pages can expose a poster and controls before creating a <video>.
// Keep these tests independent of the browser profile and native host.
class TestVideo {
  tagName = "VIDEO";
  isConnected = true;
  currentSrc = "blob:video";
  closest() { return null; }
}

function detailFixture(url, selector, videos = [], pinElements = [], storage = siteStorage(), ancestors = []) {
  const listeners = {};
  let panel;
  const frames = [];
  const downloads = [];
  const listen = (name, fn) => { listeners[name] = fn; };
  const node = () => ({
    style: {}, dataset: {}, isConnected: true, addEventListener: listen,
    append() {}, setAttribute() {}, attachShadow: node,
    querySelector: name => name === "video" ? null : node()
  });
  const player = {
    ...node(),
    getBoundingClientRect: () => ({ left: 40, top: 60, right: 680, bottom: 420, width: 640, height: 360 })
  };
  const poster = { closest: name => name === selector ? player : null };
  const outside = { closest: () => null };
  const document = {
    title: "Test", addEventListener: listen,
    documentElement: { ...node(), clientWidth: 800, clientHeight: 600, append: child => { panel = child; } },
    createElement: node,
    getElementsByTagName: () => videos,
    querySelector: name => name.includes("pin-visual-wrapper") && pinElements.length
      ? { querySelectorAll: () => pinElements } : null,
    elementFromPoint: (x, y) => x >= 40 && x < 680 && y >= 60 && y < 420 ? poster : outside
  };
  const window = {};
  const runtime = {
    id: "test", getURL: name => name, onMessage: { addListener(fn) { listeners.inspect = fn; } },
    sendMessage: async message => { downloads.push(message); return { ok: true }; }
  };
  vm.runInNewContext(floating, {
    chrome: { runtime, storage }, location: Object.assign(new URL(url), { ancestorOrigins: ancestors }),
    SavePopMedia: context.SavePopMedia, SavePopPost,
    top: window, self: window, document, addEventListener: listen,
    requestAnimationFrame: fn => frames.push(fn),
    getComputedStyle: () => ({ visibility: "visible", opacity: "1" }),
    HTMLVideoElement: TestVideo, ResizeObserver: class { observe() {} unobserve() {} },
    MutationObserver: class { observe() {} }, clearTimeout() {}, setTimeout() {}
  });
  function flush() { while (frames.length) frames.shift()(); }
  listeners.load();
  flush();
  return {
    downloads, listeners, flush, player, document,
    inspect() {
      let result;
      listeners.inspect({ action: "inspect" }, { id: runtime.id }, value => { result = value; });
      return result;
    },
    visible: () => panel.style.visibility === "visible",
    move(x, y) {
      listeners.pointermove({ isTrusted: true, pointerType: "mouse", clientX: x, clientY: y });
      flush();
    }
  };
}

for (const [name, url, selector] of [
  ["Bilibili", bili + "?p=2", ".bpx-player-video-area"],
  ["YouTube", yt, "#movie_player"]
]) {
  test(name + " shows the button only over the unplayed player and hides late feedback on leave", async () => {
    const view = detailFixture(url, selector);
    assert.equal(view.visible(), false);
    view.move(50, 20);
    assert.equal(view.visible(), false);
    view.move(200, 100);
    assert.equal(view.visible(), true);
    const pending = view.listeners.click({ isTrusted: true, preventDefault() {}, stopPropagation() {} });
    view.move(740, 100);
    assert.equal(view.visible(), false);
    await pending;
    view.flush();
    assert.equal(view.visible(), false);
    assert.equal(view.downloads.length, 1);
    assert.equal(view.downloads[0].url, url);
    view.move(260, 200);
    assert.equal(view.visible(), true);
    view.listeners.blur();
    assert.equal(view.visible(), false);
  });
}

const article = "https://www.zhihu.com/tardis/zm/art/659354500";
const second = "1692683371455717376";
const fourth = "1692681324257824768";
const lens = id => "https://www.zhihu.com/video/" + id;

// The pin player mounts a video wrapper and a separate, full-size controls layer.
// The two layers share a grandparent, not a parent. Avoid depending on hashed classes.
function pinFixture() {
  const url = "https://www.zhihu.com/pin/2088240063423460530";
  const video = new TestVideo();
  const videos = [video];
  const view = detailFixture(url + "?page=video_pin&scene=share", context.SavePopMedia.zhihuCard, videos);
  const controls = { closest: () => null, contains: () => false };
  const toolbar = { ...controls };
  const link = { href: url, closest: () => post };
  const localVideos = [video];
  const post = {
    contains: () => true,
    getBoundingClientRect: () => ({ left: 40, top: 8, right: 680, bottom: 780, width: 640, height: 772 }),
    querySelectorAll: selector => selector === "video" ? localVideos : [link]
  };
  video.closest = selector => selector === ".PinItem" ? post : null;
  video.getBoundingClientRect = view.player.getBoundingClientRect;
  video.parentElement = { contains: () => false, parentElement: view.player };
  view.player.parentElement = post;
  view.player.contains = item => item === controls || item === video;
  let hit = controls;
  view.document.elementFromPoint = () => hit;
  view.document.elementsFromPoint = () => [hit, controls, video];
  return { ...view, video, videos, localVideos, link, url, controls, toolbar, pointAt(item) { hit = item; } };
}

test("Zhihu pin shows over separate poster controls, stays clickable and uses the canonical pin URL", async () => {
  const view = pinFixture();
  assert.equal(view.visible(), false);
  view.move(225, 120);
  assert.equal(view.visible(), true);
  view.move(610, 90);
  assert.equal(view.visible(), true);
  await view.listeners.click({ isTrusted: true, preventDefault() {}, stopPropagation() {} });
  assert.deepEqual(view.downloads.map(m => m.url), [view.url]);
  view.move(715, 120);
  assert.equal(view.visible(), false);
});

test("Zhihu pin rejects an overlapping post toolbar, unrelated overlays and protected videos", () => {
  const view = pinFixture();
  view.pointAt(view.toolbar);
  view.move(310, 315);
  assert.equal(view.visible(), false);
  view.pointAt(view.controls);
  view.move(310, 315);
  assert.equal(view.visible(), true);
  view.video.mediaKeys = {};
  view.listeners.encrypted();
  view.flush();
  assert.equal(view.visible(), false);
});

test("Zhihu pin distinguishes the main post from another player and rejects recycled or ambiguous pins", async () => {
  const view = pinFixture();
  const recommended = new TestVideo();
  recommended.getBoundingClientRect = () => ({ left: 40, top: 530, right: 680, bottom: 890, width: 640, height: 360 });
  view.videos.push(recommended);
  view.move(200, 140);
  assert.equal(view.visible(), true);
  assert.equal(view.inspect().url, view.url);
  view.link.href = "https://www.zhihu.com/pin/1234567890123456789";
  await view.listeners.click({ isTrusted: true, preventDefault() {}, stopPropagation() {} });
  assert.equal(view.downloads.length, 0);
  view.move(210, 140);
  assert.equal(view.visible(), false);
  view.link.href = view.url;
  view.localVideos.push(new TestVideo());
  view.move(215, 140);
  assert.equal(view.visible(), false);
});

function cardFixture(id, source) {
  const selector = context.SavePopMedia.zhihuCard;
  const view = detailFixture(article, selector);
  const video = source && Object.assign(new TestVideo(), { currentSrc: source });
  const card = view.player;
  card.closest = name => name === selector ? card : null;
  card.dataset.id = id;
  card.getAttribute = key => key === "data-lens-id" ? card.dataset.id : key === "data-name" ? "演示" : null;
  card.querySelector = name => name === "video" ? video : null;
  card.querySelectorAll = () => [];
  return view;
}

test("Zhihu cards target their own lens before playback and ignore blob and lower-quality MP4 previews", async () => {
  for (const [id, src] of [[second, null], [fourth, "blob:player"], [fourth, mp4]]) {
    const view = cardFixture(id, src);
    view.move(20, 20);
    assert.equal(view.visible(), false);
    view.move(230, 105);
    assert.equal(view.visible(), true);
    assert.equal(view.inspect().url, lens(id));
    await view.listeners.click({ isTrusted: true, preventDefault() {}, stopPropagation() {} });
    assert.deepEqual(view.downloads.map(m => m.url), [lens(id)]);
    assert.equal(view.downloads[0].title, "演示");
  }
  assert.equal(downloadAddress(lens(second) + "?tracking=1", mp4), lens(second));
  assert.equal(downloadAddress("https://www.zhihu.com/pin/2088240063423460530", mp4),
    "https://www.zhihu.com/pin/2088240063423460530");
  assert.equal(downloadAddress(page, mp4, cardFixture(second).player), mp4);
});

test("Zhihu cards respond to entry without pointermove and reject touch and synthetic events", () => {
  for (const kind of ["pointerover", "mousemove"]) {
    const view = cardFixture(second);
    const event = { isTrusted: true, clientX: 140, clientY: 120 };
    view.listeners[kind]({ ...event, isTrusted: false });
    view.listeners[kind]({ ...event, sourceCapabilities: { firesTouchEvents: true } });
    view.listeners[kind]({ ...event, pointerType: "touch" });
    view.flush();
    assert.equal(view.visible(), false);
    view.listeners[kind](event);
    view.flush();
    assert.equal(view.visible(), true);
    view.listeners.blur();
    assert.equal(view.visible(), false);
  }
});

test("on one Zhihu page, scrolling from card two to four clears feedback and retargets the same button", async () => {
  const view = cardFixture(second);
  const next = cardFixture(fourth, mp4).player;
  const click = () => view.listeners.click({ isTrusted: true, preventDefault() {}, stopPropagation() {} });
  view.move(200, 120);
  await click();
  view.flush();
  view.document.elementFromPoint = () => next;
  view.listeners.scroll();
  view.flush();
  assert.equal(view.visible(), true);
  await click();
  assert.deepEqual(view.downloads.map(m => m.url), [lens(second), lens(fourth)]);
});

test("Zhihu never guesses clip one, follows an unrelated redirect or submits a recycled card", async () => {
  for (const url of [article, "https://zhuanlan.zhihu.com/p/659354500", "https://www.zhihu.com/question/12/answer/34"]) {
    assert.equal(downloadAddress(url, "blob:player"), null);
    assert.equal(downloadAddress(url, mp4), null);
  }
  const view = cardFixture(second);
  view.move(230, 105);
  const card = view.player;
  card.dataset.id = fourth;
  await view.listeners.click({ isTrusted: true, preventDefault() {}, stopPropagation() {} });
  assert.equal(view.downloads.length, 0);
  card.href = "https://link.zhihu.com/?target=" + encodeURIComponent(lens(second));
  assert.equal(downloadAddress(article, mp4, card), null);
  card.dataset.id = "";
  assert.equal(downloadAddress(article, mp4, card), lens(second));
  card.href = "https://example.invalid/video/" + second;
  assert.equal(downloadAddress(article, mp4, card), null);
  card.querySelectorAll = () => [{href: lens(second)}, {href: lens(fourth)}];
  assert.equal(downloadAddress(article, mp4, card), null);
  card.dataset.id = "1e16";
  assert.equal(downloadAddress(article, mp4, card), null);
  card.getAttribute = name => name === "data-video-playable" ? "false" : second;
  assert.equal(downloadAddress(article, mp4, card), null);
});

test("a Pinterest photo post never offers a recommended video as the current MP4", async () => {
  const url = "https://jp.pinterest.com/pin/858146904010573850/";
  const other = new TestVideo();
  const page = detailFixture(url, null, [other], [{ tagName: "IMG" }]);
  const view = await popupFixture(async () => page.inspect(), { ok: true }, [], url);
  assert.equal(view.download.hidden, true);
  assert.equal(view.choose.hidden, false);
  assert.equal(view.audio.hidden, true);
  assert.equal(view.native.length, 0);
  other.closest = selector => selector === "a[href]" ? { href: "https://www.pinterest.com/pin/123/" } : null;
  assert.equal(detailFixture(url, null, [other]).inspect(), null);
  other.closest = selector => selector.includes("more-like-this") ? {} : null;
  assert.equal(detailFixture(url, null, [other], [other]).inspect(), null);
});

test("a genuine Pinterest player and ordinary video pages retain MP4 discovery", () => {
  const url = "https://jp.pinterest.com/pin/123/";
  const own = new TestVideo();
  const other = new TestVideo();
  other.currentSrc = mp4;
  assert.equal(detailFixture(url, null, [other, own], [own]).inspect().url, url);
  assert.equal(detailFixture(page, null, [other]).inspect().url, mp4);
});

test("direct and generic media keep query parameters and drop fragments", () => {
  assert.equal(downloadAddress(page, mp4 + "#preview"), mp4);
  assert.equal(downloadAddress(page, "blob:https://example.invalid/video"), page);
  assert.equal(downloadAddress(page, "https://example.invalid/video.m3u8"), "https://example.invalid/video.m3u8");
});

test("address validation matches host length after URL normalization", () => {
  assert.equal(webUrl(mp4.padEnd(8192, "a")).href.length, 8192);
  for (const address of [mp4.padEnd(8193, "a"), mp4 + "页".repeat(1000), mp4 + "\n",
    "file:///movie.mp4", "https://user@example.invalid/"]) assert.equal(webUrl(address), null);
});

test("an idle Edge worker reloads once for a newer matching local bundle only", async () => {
  const events = {};
  const listen = name => ({ addListener(fn) { events[name] = fn; } });
  const running = { key: "same", name: "SavePop", version: "1.0.9", manifest_version: 3 };
  let disk = { ...running };
  let alarm, reloads = 0, popup = false, title = "", resolveRequest;
  const chrome = {
    alarms: {
      get: async () => alarm, create: async (name, options) => { alarm = { name, ...options }; },
      onAlarm: listen("alarm")
    },
    action: { setTitle: async value => { title = value.title; } },
    runtime: {
      id: "test", getManifest: () => running, getURL: name => "chrome-extension://test/" + name,
      onInstalled: listen("install"), onStartup: listen("start"), onMessage: listen("message"),
      getContexts: async () => popup ? [{}] : [], reload: () => { reloads++; },
      sendNativeMessage: async (_, msg) => msg.action === "ping" ? { ok: true, desktopVersion: "1.0.9" }
        : new Promise(resolve => { resolveRequest = resolve; })
    }
  };
  const urls = [];
  const fetch = async (url, { cache }) => {
    urls.push([url, cache]);
    return { ok: true, json: async () => disk };
  };
  vm.runInNewContext(background, { chrome, fetch, SavePopMedia: context.SavePopMedia, importScripts() {} });
  events.install();
  await setImmediate();
  assert.ok(title.includes("已与桌面端同步"));
  assert.equal(alarm.periodInMinutes, 1);
  const tick = async () => { events.alarm(alarm); await setImmediate(); };
  for (const change of [{ version: "1.0.8" }, { version: "9.0-beta" },
    { version: "1.1", key: "other" }, { version: "1.1", name: "other" }]) {
    disk = { ...running, ...change };
    await tick();
  }
  disk = { ...running, version: "1.0.10" };
  popup = true;
  await tick();
  popup = false;
  events.message({ action: "download", url: mp4 }, { id: "test" }, () => {});
  await tick();
  assert.equal(reloads, 0);
  resolveRequest({ ok: true });
  await setImmediate();
  await tick();
  await tick();
  assert.equal(reloads, 1);
  assert.ok(urls.every(([url, cache]) => url === "chrome-extension://test/manifest.json" && cache === "no-store"));
});

test("background accepts only its extension and keeps URL titles out of history", async () => {
  const calls = [];
  let receive;
  const runtime = {
    id: "test", onMessage: { addListener: fn => { receive = fn; } },
    sendNativeMessage: async (host, request) => { calls.push({ host, request }); return { ok: true }; }
  };
  vm.runInNewContext(background, { chrome: { runtime }, SavePopMedia: context.SavePopMedia, importScripts() {} });
  const message = { action: "download", url: mp4, title: mp4 };
  assert.equal(receive(message, { id: "other" }, () => assert.fail()), false);
  const response = await new Promise(resolve => receive(message, { id: "test" }, resolve));
  assert.equal(response.ok, true);
  assert.equal(calls.length, 1);
  assert.equal(calls[0].host, "com.savepop.download");
  assert.equal(calls[0].request.url, mp4);
  assert.equal(calls[0].request.title, undefined);
});

test("audio requires an explicit valid action, and discovery discloses only the origin", async () => {
  const calls = [];
  let receive;
  const runtime = {
    id: "test", onMessage: { addListener: fn => { receive = fn; } },
    sendNativeMessage: async (_, request) => {
      calls.push(request);
      return { ok: true, audioFormats: ["mp3", "unknown", "original"], tikTokSound: true };
    }
  };
  vm.runInNewContext(background, { chrome: { runtime }, SavePopMedia: context.SavePopMedia, importScripts() {} });
  const send = message => new Promise(resolve => receive(message, { id: "test" }, resolve));
  const ping = await send({ action: "ping", url: mp4 });
  assert.equal(calls[0].url, "https://example.invalid");
  assert.deepEqual([...ping.audioFormats], ["mp3", "original"]);
  assert.equal(ping.tikTokSound, true);
  for (const request of [
    { action: "download", url: mp4, format: "mp3" }, { action: "audio", url: mp4 },
    { action: "audio", url: mp4, format: "--exec" }, { action: "audio", url: "file:///a.mp4", format: "mp3" }
  ]) assert.equal((await send(request)).ok, false);
  assert.equal(calls.length, 1);
  for (const format of ["mp3", "m4a", "original"]) {
    assert.equal((await send({ action: "audio", format, url: mp4 })).ok, true);
    assert.equal(calls.at(-1).action, "audio");
    assert.equal(calls.at(-1).format, format);
  }
});

async function popupFixture(media, reply = { ok: true }, audioFormats, url = yt, tikTokSound = false, biliVideoOnly = false,
    storage = siteStorage(), permissions) {
  const downloads = [];
  const native = [];
  const button = () => ({ disabled: true, addEventListener(type, fn) { this[type] = fn; }, setAttribute() {}, removeAttribute() {} });
  const choices = ["mp3", "m4a", "original"].map(format => ({ ...button(), dataset: { format }, textContent: format }));
  const elements = {
    media: {}, connection: { dataset: {} },
    youtube: { hidden: true }, allowYouTube: button(), youtubeState: {},
    capture: { hidden: true }, allowDownloads: button(), captureHint: {}, captureActivity: {},
    site: { hidden: true }, hideFloating: button(), siteHost: {}, siteError: {},
    download: button(), videoOnly: button(), choose: button(), sound: button(), audio: { hidden: true, querySelectorAll: () => choices }
  };
  const tab = { id: 10, url, title: "Video" };
  vm.runInNewContext(popup, {
    SavePopPost, TextEncoder,
    document: { getElementById: id => elements[id] },
    SavePopMedia: context.SavePopMedia,
    chrome: {
      storage, permissions, tabs: { query: async () => [tab], get: async () => tab, sendMessage: media },
      runtime: {
        async sendMessage(request) {
          if (request.action === "ping") return { ok: true, audioFormats, tikTokSound, biliVideoOnly };
          downloads.push(request);
          return reply;
        },
        async sendNativeMessage(host, request) {
          native.push({ host, request });
          if (reply instanceof Error) throw reply;
          return reply;
        }
      }
    }
  });
  await setImmediate();
  return { ...elements, downloads, choices, native, tab };
}

test("YouTube switch needs a trusted opt-in, remembers only consent and can be turned off", async () => {
  const storage = siteStorage();
  storage.session = { get: async () => ({ youtubeEdgeState: "connected" }) };
  storage.onChanged = storage.local.onChanged;
  let permission = false, accepted = false, requests = 0;
  const permissions = {
    contains: async p => !!p.origins && permission,
    async request(p) {
      requests++;
      assert.deepEqual([...p.origins], ["https://www.youtube.com/*"]);
      return permission = accepted;
    },
    async remove(p) { assert.ok(p.origins); permission = false; return true; }
  };
  const open = () => popupFixture(async () => ({ url: yt }), { ok: true }, [], yt, false, false, storage, permissions);
  const first = await open();
  assert.equal(first.youtube.hidden, false);
  assert.equal(first.allowYouTube.checked, false);
  first.allowYouTube.checked = true;
  await first.allowYouTube.change({ isTrusted: false });
  assert.equal(requests, 0);
  await first.allowYouTube.change({ isTrusted: true });
  assert.equal(first.allowYouTube.checked, false);
  assert.deepEqual(storage.data, {});
  accepted = first.allowYouTube.checked = true;
  await first.allowYouTube.change({ isTrusted: true });
  assert.deepEqual(storage.data, { youtubeEdgeEnabled: true });
  const second = await open();
  assert.equal(second.allowYouTube.checked, true);
  assert.match(second.youtubeState.textContent, /已连接/);
  assert.equal(requests, 2);
  second.allowYouTube.checked = false;
  await second.allowYouTube.change({ isTrusted: true });
  assert.equal(permission, false);
  assert.deepEqual(storage.data, {});
  assert.equal(second.downloads.length, 0);
});

test("TikTok independent sound uses a clean post URL even without a player", async () => {
  const url = "https://www.tiktok.com/@artist/video/12345";
  const view = await popupFixture(async () => null, { ok: true }, ["original"], url + "?from=share", true);
  assert.equal(view.audio.hidden, false);
  assert.equal(view.sound.hidden, false);
  assert.equal(view.download.hidden, true);
  await view.sound.click({ isTrusted: false });
  assert.equal(view.native.length, 0);
  await Promise.all([view.sound.click({ isTrusted: true }), view.sound.click({ isTrusted: true })]);
  assert.equal(view.native.length, 1);
  assert.deepEqual({ ...view.native[0].request }, { action: "tiktok-sound", url });
  assert.equal(view.sound.disabled, true);
  assert.equal(view.downloads.length, 0);
});

test("Edge submits only matching independent TikTok sound data, never the video or unrelated page data", async () => {
  const url = "https://www.tiktok.com/@artist/video/12345";
  const post = SavePopPost.parse(url);
  const music = { id: "67890", playUrl: "https://v16m.tiktokcdn.com/song", title: "Jazz", authorName: "Artist",
    duration: 60, extra: "irrelevant" };
  const item = { id: "12345", video: { duration: 5, playAddr: "https://v16m.tiktokcdn.com/video" }, music };
  function read(itemStruct) {
    const textContent = JSON.stringify({ __DEFAULT_SCOPE__: {
      "webapp.video-detail": { statusCode: 0, itemInfo: { itemStruct } }
    } });
    return SavePopPost.soundHint(post, { getElementById: id =>
      id === "__UNIVERSAL_DATA_FOR_REHYDRATION__" ? { tagName: "SCRIPT", textContent } : null });
  }
  assert.equal(read({ ...item, id: "98765" }), null);
  assert.equal(read({ ...item, music: undefined }), null);
  assert.equal(read({ ...item, music: { ...music, playUrl: "https://v16m.tiktokcdn.com.invalid/bad" } }), null);
  const view = await popupFixture(async (_, message) => message.action === "inspect-sound" ? read(item) : null,
    { ok: true }, ["original"], url, true);
  await view.sound.click({ isTrusted: true });
  assert.deepEqual({ ...view.native[0].request.sound }, { postId: post.id, musicId: music.id,
    playUrl: music.playUrl, title: music.title, author: music.authorName, duration: 60 });
  assert.match(view.connection.textContent, /60 秒/);
  const changed = await popupFixture(async (_, message) => {
    if (message.action !== "inspect-sound") return null;
    changed.tab.url = url + "6";
    return read(item);
  }, { ok: true }, ["original"], url, true);
  await changed.sound.click({ isTrusted: true });
  assert.equal(changed.native.length, 0);
});

test("sound is never offered for old hosts or non-post assets and refuses a changed tab", async () => {
  const url = "https://www.tiktok.com/@artist/video/12345";
  const old = await popupFixture(async () => ({ url }), { ok: true }, ["original"], url);
  assert.equal(old.sound.hidden, true);
  const cdn = await popupFixture(async () => null, { ok: true }, ["original"], "https://v16m.tiktokcdn.com/test.mp4", true);
  assert.equal(cdn.sound.hidden, true);
  const view = await popupFixture(async () => ({ url }), { ok: true }, ["original"], url, true);
  await view.download.click({ isTrusted: true });
  assert.equal(view.downloads[0].action, "download");
  assert.equal(view.downloads[0].format, undefined);
  view.tab.url = url + "6";
  await view.sound.click({ isTrusted: true });
  assert.equal(view.native.length, 0);
  assert.equal(view.connection.dataset.state, "error");
});

test("Bilibili video-only is explicit, independent of audio plugins and preserves the selected part", async () => {
  const url = bili + "?p=2&tracking=test";
  const view = await popupFixture(async () => ({ url, title: "Part 2" }), { ok: true }, [], url, false, true);
  assert.equal(view.videoOnly.hidden, false);
  assert.equal(view.audio.hidden, true);
  await view.videoOnly.click({ isTrusted: false });
  assert.equal(view.downloads.length, 0);
  await Promise.all([view.videoOnly.click({ isTrusted: true }), view.videoOnly.click({ isTrusted: true })]);
  assert.equal(view.downloads.length, 1);
  assert.deepEqual({ ...view.downloads[0] }, { action: "download", format: "video-only", url: bili + "?p=2", title: "Part 2" });
  await view.download.click({ isTrusted: true });
  assert.deepEqual({ ...view.downloads[1] }, { action: "download", url, title: "Part 2" });
});

test("video-only hides on old hosts or unrelated pages and rejects part changes", async () => {
  const old = await popupFixture(async () => ({ url: bili }), { ok: true }, [], bili);
  assert.equal(old.videoOnly.hidden, true);
  for (const url of [yt, mp4, "https://www.bilibili.com/bangumi/play/ep123", "https://bilibili.com.example/video/BV1234567890"]) {
    const view = await popupFixture(async () => ({ url }), { ok: true }, [], url, false, true);
    assert.equal(view.videoOnly.hidden, true);
  }
  let current = bili;
  const changed = await popupFixture(async () => ({ url: current }), { ok: true }, [], bili, false, true);
  current += "?p=3";
  await changed.videoOnly.click({ isTrusted: true });
  assert.equal(changed.downloads.length, 0);
  assert.match(changed.connection.textContent, /变化/);
});

test("background forwards only a valid explicit Bilibili video-only request", async () => {
  const calls = [];
  let receive;
  const runtime = {
    id: "test", onMessage: { addListener: fn => { receive = fn; } },
    sendNativeMessage: async (_, request) => {
      calls.push(request);
      return { ok: true, audioFormats: [], biliVideoOnly: true };
    }
  };
  vm.runInNewContext(background, { chrome: { runtime }, SavePopMedia: context.SavePopMedia, importScripts() {} });
  const send = message => new Promise(resolve => receive(message, { id: "test" }, resolve));
  assert.equal((await send({ action: "ping", url: bili })).biliVideoOnly, true);
  assert.equal((await send({ action: "download", url: yt, format: "video-only" })).ok, false);
  assert.equal((await send({ action: "audio", url: bili, format: "video-only" })).ok, false);
  const silent = { action: "download", url: bili, format: "video-only" };
  await send(silent);
  await send({ action: "download", url: bili });
  assert.equal(calls.length, 3);
  assert.deepEqual({ ...calls[1] }, silent);
  assert.deepEqual({ ...calls[2] }, { action: "download", url: bili });
});

function siteStorage() {
  const data = {};
  const listeners = [];
  function write(key, value) {
    if (value) data[key] = value;
    else delete data[key];
    for (const listener of listeners) listener({ [key]: { newValue: value } });
  }
  return { data, local: {
    onChanged: { addListener: fn => listeners.push(fn) },
    get(key, cb) { return cb ? cb({ [key]: data[key] }) : Promise.resolve({ [key]: data[key] }); },
    async set(items) { for (const [key, value] of Object.entries(items)) write(key, value); },
    async remove(key) { write(key); }
  } };
}

test("hide on this site updates open players, persists, and leaves popup downloads available", async () => {
  const storage = siteStorage();
  const open = () => popupFixture(async () => view.inspect(), { ok: true }, [], yt, false, false, storage);
  const player = (ancestors = []) => detailFixture(yt, "#movie_player", [], [], storage, ancestors);
  const view = player();
  const other = player(["https://other.example"]);
  const popup = await open();
  assert.equal(popup.siteHost.textContent, "www.youtube.com");
  assert.equal(popup.hideFloating.checked, false);
  view.move(200, 100);
  assert.equal(view.visible(), true);
  popup.hideFloating.checked = true;
  await popup.hideFloating.change();
  assert.deepEqual(storage.data, { "hideFloating:www.youtube.com": true });
  assert.equal(view.visible(), false);
  const fresh = player();
  fresh.move(200, 100);
  assert.equal(fresh.visible(), false);
  other.move(200, 100);
  assert.equal(other.visible(), true);
  const embedded = detailFixture(bili, ".bpx-player-video-area", [], [], storage,
    ["https://player.example", "https://www.youtube.com"]);
  embedded.move(200, 100);
  assert.equal(embedded.visible(), false);
  const again = await open();
  assert.equal(again.hideFloating.checked, true);
  await again.download.click({ isTrusted: true });
  assert.equal(again.downloads[0].url, yt);
  again.hideFloating.checked = false;
  await again.hideFloating.change();
  assert.deepEqual(storage.data, {});
  view.move(200, 100);
  assert.equal(view.visible(), true);
  embedded.move(200, 100);
  assert.equal(embedded.visible(), true);
});

test("site preferences discard paths and reject special pages, and a write error restores the switch", async () => {
  const site = context.SavePopMedia.floatingSite;
  assert.equal(site("https://WWW.Example.org.:8443/a?secret=1").key, site("http://www.example.org/b").key);
  assert.notEqual(site("https://example.org").key, site("https://video.example.org").key);
  assert.equal(site("edge://settings/"), null);
  assert.equal((await popupFixture(async () => null, {}, [], "edge://settings/")).site.hidden, true);
  const storage = siteStorage();
  storage.local.set = async () => { throw new Error("no space"); };
  const popup = await popupFixture(async (_, msg) => msg.action === "site-origin" ? "https://www.example.org" : null,
    {}, [], "", false, false, storage);
  assert.equal(popup.siteHost.textContent, "www.example.org");
  popup.hideFloating.checked = true;
  await popup.hideFloating.change();
  assert.equal(popup.hideFloating.checked, false);
  assert.equal(popup.hideFloating.disabled, false);
  assert.match(popup.siteError.textContent, /未能保存/);
});

test("popup offers only enabled formats and retains the original one-click video action", async () => {
  const view = await popupFixture(async () => ({ url: yt, title: "Clip" }), { ok: true }, ["mp3", "original"]);
  assert.equal(view.audio.hidden, false);
  assert.equal(view.choose.hidden, true);
  assert.deepEqual(view.choices.map(option => option.hidden), [false, true, false]);
  await view.choices[0].click({ isTrusted: false });
  await view.choices[1].click({ isTrusted: true });
  assert.equal(view.downloads.length, 0);
  await view.choices[0].click({ isTrusted: true });
  assert.equal(view.downloads[0].action, "audio");
  assert.equal(view.downloads[0].format, "mp3");
  assert.equal(view.download.disabled, false);
  await view.download.click({ isTrusted: true });
  assert.equal(view.downloads[1].action, "download");
  assert.equal(view.downloads[1].format, undefined);
  const legacy = await popupFixture(async () => ({ url: yt }));
  assert.equal(legacy.audio.hidden, true);
  assert.equal(legacy.download.disabled, false);
});

test("popup respects a negative content-script response", async () => {
  const view = await popupFixture(async () => null);
  assert.equal(view.download.disabled, true);
  assert.equal(view.media.hidden, true);
});

test("popup falls back to the current tab when the content script is unavailable", async () => {
  const view = await popupFixture(async () => { throw new Error("No content script"); });
  assert.equal(view.media.textContent, "Video");
  await view.download.click({ isTrusted: false });
  assert.equal(view.downloads.length, 0);
  await view.download.click({ isTrusted: true });
  assert.equal(view.downloads[0].url, yt);
  assert.equal(view.download.disabled, true);
  assert.equal(view.connection.textContent, "已交给 SavePop");
});

test("popup hides URL titles and offers retry after rejection", async () => {
  const view = await popupFixture(async () => ({ url: mp4, title: mp4 }), { ok: false, error: "连接失败" });
  assert.equal(view.media.textContent, "example.invalid");
  await view.download.click({ isTrusted: true });
  assert.equal(view.download.disabled, false);
  assert.equal(view.connection.dataset.state, "error");
  assert.equal(view.connection.textContent, "连接失败");
});

test("post links only accept supported sites, individual posts and media hosts", () => {
  for (const [url, site] of [
    ["https://www.instagram.com/p/ABC-7/?img_index=3", "Instagram"],
    ["https://twitter.com/i/web/status/123", "X"],
    ["https://x.com/account/status/123/video/2", "X"],
    ["https://www.tiktok.com/@a.b/photo/73873", "TikTok"],
    ["https://vt.tiktok.com/abc/", "TikTok"],
    ["https://jp.pinterest.com/pin/sample--12345/", "Pinterest"],
    ["https://i.pinimg.com/originals/a.gif", "Pinterest"]
  ]) assert.equal(SavePopPost.parse(url).site, site);
  for (const address of [yt, bili, "https://x.com/home", "https://instagram.com.evil.test/p/f/",
    "https://www.tiktok.com/@somebody", "https://insecure@x.com/a/status/1",
    "https://www.pinterest.com/", "https://x.com:4242/a/status/42"]) assert.equal(SavePopPost.parse(address), null);
});

test("image-only pages open the picker explicitly, without a video or audio task", async () => {
  const address = "https://www.instagram.com/p/CODE/?img_index=2";
  const view = await popupFixture(async (_, message) => message.action === "inspect-post"
    ? { url: address, media: [{ url: "https://a.cdninstagram.com/main.jpg", type: "image" }] } : null,
    { ok: true }, [], address + "&igsh=discard");
  assert.equal(view.download.hidden, true);
  assert.equal(view.choose.hidden, false);
  await view.choose.click({ isTrusted: false });
  assert.equal(view.native.length, 0);
  await view.choose.click({ isTrusted: true });
  assert.equal(view.native.length, 1);
  assert.equal(view.native[0].host, "com.savepop.download");
  assert.equal(view.native[0].request.url, address);
  assert.equal(view.native[0].request.action, "select");
  assert.equal(view.native[0].request.media.length, 1);
  assert.equal(view.downloads.length, 0);
});

test("Pinterest uses a single direct native picker request on an old tab and rejects changed posts", async () => {
  const url = "https://jp.pinterest.com/pin/858146904010573850/";
  const view = await popupFixture(async () => { throw new Error("No content script"); }, { ok: true }, [], url);
  await Promise.all([view.choose.click({ isTrusted: true }), view.choose.click({ isTrusted: true })]);
  assert.equal(view.native.length, 1);
  assert.deepEqual({ ...view.native[0].request }, { action: "select", url });
  assert.equal(view.connection.dataset.state, "ready");
  view.tab.url = "https://jp.pinterest.com/pin/123/";
  await view.choose.click({ isTrusted: true });
  assert.equal(view.native.length, 1);
  assert.equal(view.downloads.length, 0);
  assert.match(view.connection.textContent, /页面已变化/);
});

test("picker failures preserve desktop errors, distinguish missing replies and do not submit twice", async () => {
  const url = "https://www.pinterest.com/pin/1234/";
  for (const [reply, label] of [[null, /未确认/], [new Error("port closed"), /桌面桥接/],
    [{ ok: false, error: "读取失败" }, /读取失败/]]) {
    const view = await popupFixture(async () => null, reply, [], url);
    await view.choose.click({ isTrusted: true });
    assert.equal(view.native.length, 1);
    assert.equal(view.downloads.length, 0);
    assert.equal(view.choose.disabled, false);
    assert.equal(view.connection.dataset.state, "error");
    assert.match(view.connection.textContent, label);
  }
});

test("video and picker remain independent on a social post", async () => {
  const url = "https://x.com/user/status/123";
  const view = await popupFixture(async () => ({ url }), { ok: true }, ["mp3"], url);
  assert.equal(view.choose.hidden, false);
  assert.equal(view.download.hidden, false);
  await view.download.click({ isTrusted: true });
  assert.equal(view.downloads.length, 1);
  assert.equal(view.downloads[0].action, "download");
  assert.equal(view.downloads[0].url, url);
  assert.equal(view.downloads[0].media, undefined);
  assert.equal(view.native.length, 0);
});

test("only the popup can send a bounded selection and off-site media are discarded", async () => {
  let receive, sent;
  const runtime = {
    id: "test", getURL: path => "chrome-extension://test/" + path,
    onMessage: { addListener(fn) { receive = fn; } },
    async sendNativeMessage(_, request) { sent = request; return { ok: true }; }
  };
  vm.runInNewContext(background, { chrome: { runtime }, SavePopMedia: context.SavePopMedia,
    SavePopPost, importScripts() {}, TextEncoder });
  const media = [
    { url: "https://localhost/b.jpg", type: "image" },
    { url: "https://i.pinimg.com.other.test/b.jpg", type: "image" },
    { url: "https://pbs.twimg.com/media/b.jpg", type: "image" },
    { url: "file:///a.mp4", type: "video" },
    ...Array.from({ length: 32 }, (_, i) => ({
      url: "https://i.pinimg.com/originals/" + i + ".jpg?" + "p".repeat(880), type: "image" }))
  ];
  const request = { action: "select", url: "https://www.pinterest.com/pin/1234/?ref=ignored", media };
  assert.equal(receive(request, { id: "test", url: request.url }, () => {}), false);
  assert.equal(sent, undefined);
  assert.equal(receive(request, { id: "test", url: runtime.getURL("popup.html") }, () => {}), false);
  assert.equal(sent, undefined);
  const view = await popupFixture(async (_, message) => message.action === "inspect-post"
    ? { url: message.url, media } : null, { ok: true }, [], request.url);
  await view.choose.click({ isTrusted: true });
  assert.equal(view.native.length, 1);
  sent = view.native[0].request;
  assert.ok(sent.media.length && sent.media.every(m => new URL(m.url).hostname === "i.pinimg.com"));
  assert.equal(sent.url, "https://www.pinterest.com/pin/1234/");
  assert.ok(Buffer.byteLength(JSON.stringify(sent)) < 16384);
});

test("DOM fallback uses only the post, excludes avatars and chooses the largest matching candidate", () => {
  const post = "https://www.instagram.com/p/abc/";
  const photo = (src, srcset = "", avatar = false) => ({
    tagName: "IMG", naturalWidth: 640, naturalHeight: 360, src, srcset,
    closest: selector => avatar && selector.includes("header") ? {} : null
  });
  const article = {
    querySelector: () => null,
    querySelectorAll: selector => selector === "a[href]" ? [{ href: post }] : [
      photo("https://a.cdninstagram.com/avatar.jpg", "", true),
      photo("https://a.cdninstagram.com/preview.jpg",
        "https://a.cdninstagram.com/album.jpg 1080w, https://wrong.invalid/x.jpg 2400w"),
      photo("https://a.cdninstagram.com/album.jpg?duplicate=1"), photo("https://i.pinimg.com/x.jpg")
    ]
  };
  const result = SavePopPost.inspect(post, { querySelectorAll: () => [article] });
  assert.equal(result.length, 1);
  assert.equal(result[0].url, "https://a.cdninstagram.com/album.jpg");
});

test("an X animated player is recognized even if playback uses a blob", () => {
  const url = "https://x.com/demo/status/123";
  const video = { tagName: "VIDEO", src: "blob:internal", videoWidth: 640, videoHeight: 360,
    poster: "https://pbs.twimg.com/tweet_video_thumb/publicId.jpg", closest: () => null };
  const article = { querySelector: () => ({ closest: () => ({ href: url }) }), querySelectorAll: () => [video] };
  const result = SavePopPost.inspect(url, { querySelectorAll: () => [article] });
  assert.equal(result.length, 1);
  assert.equal(result[0].url, "https://video.twimg.com/tweet_video/publicId.mp4");
});

test("a changed tab never sends the wrong post, even without a tab URL permission", async () => {
  let url = "https://www.tiktok.com/@creator/photo/123";
  const view = await popupFixture(async (_, message) => message.action === "post-url" ? url : null, { ok: true }, [], "");
  assert.equal(view.choose.hidden, false);
  url = "https://www.tiktok.com/@creator/photo/456";
  await view.choose.click({ isTrusted: true });
  assert.equal(view.downloads.length, 0);
  assert.equal(view.native.length, 0);
  assert.equal(view.connection.dataset.state, "error");
});
