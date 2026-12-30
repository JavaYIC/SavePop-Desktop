"use strict";

importScripts("media-target.js");

const host = "com.savepop.download";
const audioFormats = ["mp3", "m4a", "original"];

// Unpacked Edge workers keep the old manifest until reload. Read only the
// installed extension's own manifest, which the desktop publishes last.
const updateAlarm = "savepop-check-installed-version";
let reloading = false;
let checking = false;
let requests = 0;

// A separate listener handles browser downloads. The page-facing media bridge
// below never accepts a file URL, download id, or abort command from a page.
importScripts("file-handoff.js");
importScripts("youtube-edge.js");

function newerVersion(next, current) {
  const valid = value => typeof value === "string" && /^(0|[1-9]\d{0,4})(\.(0|[1-9]\d{0,4})){1,3}$/.test(value)
    && value.split(".").every(part => Number(part) <= 65535);
  if (!valid(next) || !valid(current)) return false;
  const a = next.split(".").map(Number), b = current.split(".").map(Number);
  for (let i = 0; i < 4; i++) {
    const difference = (a[i] || 0) - (b[i] || 0);
    if (difference) return difference > 0;
  }
  return false;
}

async function checkInstalledVersion() {
  if (checking || reloading || requests) return;
  checking = true;
  try {
    const running = chrome.runtime.getManifest();
    const response = await fetch(chrome.runtime.getURL("manifest.json"), { cache: "no-store" });
    if (!response.ok) return;
    const disk = await response.json();
    if (!running.key || disk.key !== running.key || disk.name !== running.name ||
        disk.manifest_version !== 3 || !newerVersion(disk.version, running.version) || requests) return;
    if ((await chrome.runtime.getContexts({ contextTypes: ["POPUP"] })).length || requests) return;
    reloading = true;
    chrome.runtime.reload();
  } catch {
    // A concurrent file swap or an unavailable API can be retried on the next alarm.
    reloading = false;
  } finally {
    checking = false;
  }
}

async function startVersionChecks() {
  if (!await chrome.alarms.get(updateAlarm)) {
    await chrome.alarms.create(updateAlarm, { periodInMinutes: 1 });
  }
  await checkInstalledVersion();
}

async function reportVersions() {
  const version = chrome.runtime.getManifest().version;
  let title = "SavePop · Edge " + version;
  try {
    const reply = await chrome.runtime.sendNativeMessage(host, { action: "ping" });
    if (reply?.ok && typeof reply.desktopVersion === "string") {
      title += reply.desktopVersion === version ? " · 已与桌面端同步" : " · 桌面端 " + reply.desktopVersion;
    }
  } catch { /* A portable copy may not have registered its bridge yet. */ }
  await chrome.action.setTitle({ title });
}

if (chrome.alarms) {
  chrome.alarms.onAlarm.addListener(alarm => {
    if (alarm.name === updateAlarm) void checkInstalledVersion();
  });
  chrome.runtime.onInstalled.addListener(() => { void startVersionChecks(); void reportVersions(); });
  chrome.runtime.onStartup.addListener(() => { void startVersionChecks(); void reportVersions(); });
}

function hostError(error) {
  const message = String(error?.message || error);
  if (/not found|not registered/i.test(message)) return "未检测到 SavePop 桥接，请检查桌面端安装";
  if (/forbidden|access denied/i.test(message)) return "SavePop 桌面桥接未授权此扩展";
  return "无法连接 SavePop，请确认桌面端已正确安装";
}

async function forward(message) {
  let request;
  if (message?.action === "ping") {
    request = { action: "ping" };
    const site = SavePopMedia.webUrl(message.url);
    if (site) request.url = site.origin;
  } else if (message?.action === "download" || message?.action === "audio") {
    const url = SavePopMedia.webUrl(message.url);
    if (!url) return { ok: false, error: "没有识别到有效的视频网址" };
    request = { action: message.action, url: url.href };
    if (message.action === "audio") {
      if (!audioFormats.includes(message.format)) return { ok: false, error: "不支持的音频格式" };
      request.format = message.format;
    } else if (message.format === "video-only") {
      const page = SavePopMedia.biliVideoOnlyUrl(url.href);
      if (!page) return { ok: false, error: "请打开 B 站视频详情页" };
      request.url = page;
      request.format = "video-only";
    } else if (message.format != null) {
      return { ok: false, error: "下载操作和格式不匹配" };
    }
    // A bare media page may display the signed URL itself as its document title.
    if (typeof message.title === "string" && !/https?:\/\//i.test(message.title)) {
      request.title = message.title.trim().slice(0, 256);
    }
  } else {
    return { ok: false, error: "不支持的请求" };
  }

  try {
    const reply = await chrome.runtime.sendNativeMessage(host, request);
    if (reply?.ok === true && request.action === "ping" && Array.isArray(reply.audioFormats)) {
      const formats = audioFormats.filter(format => reply.audioFormats.includes(format));
      return { ok: true, audioFormats: formats, tikTokSound: reply.tikTokSound === true && formats.includes("original"),
        biliVideoOnly: reply.biliVideoOnly === true };
    }
    if (reply?.ok === true) return { ok: true };
    return { ok: false, error: typeof reply?.error === "string" ? reply.error.slice(0, 200) : "SavePop 未接收请求" };
  } catch (error) {
    return { ok: false, error: hostError(error) };
  }
}

chrome.runtime.onMessage.addListener((message, sender, respond) => {
  if (sender.id !== chrome.runtime.id || !["ping", "download", "audio"].includes(message?.action)) return false;
  requests++;
  forward(message).then(respond, () => respond({ ok: false, error: "发送请求失败" }))
    .finally(() => { requests--; });
  return true;
});
