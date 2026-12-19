"use strict";

importScripts("media-target.js");

const host = "com.savepop.download";
const audioFormats = ["mp3", "m4a", "original"];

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
  forward(message).then(respond, () => respond({ ok: false, error: "发送请求失败" }));
  return true;
});
