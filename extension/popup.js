"use strict";

const statusText = document.getElementById("connection");
const downloadButton = document.getElementById("download");
const videoOnlyButton = document.getElementById("videoOnly");
const chooseButton = document.getElementById("choose");
const soundButton = document.getElementById("sound");
const audioPanel = document.getElementById("audio");
const audioButtons = [...audioPanel.querySelectorAll("button[data-format]")];
const mediaTitle = document.getElementById("media");
let tab;
let openedPost;
let openedBili;
let sending = false;

function statusMessage(text, state = "") {
  statusText.dataset.state = state;
  statusText.textContent = text;
}

function displayMedia(media) {
  const title = media?.title?.trim();
  const label = title && !/https?:\/\//i.test(title) ? title : SavePopMedia.webUrl(media?.url)?.hostname;
  mediaTitle.textContent = mediaTitle.title = label || "";
  mediaTitle.hidden = !label;
}

async function currentMedia() {
  if (typeof tab?.id !== "number") return null;
  try {
    const media = await chrome.tabs.sendMessage(tab.id, { action: "inspect" }, { frameId: 0 });
    return media?.url ? media : null;
  } catch {
    // Existing tabs may not yet have the content script after installation or reload.
  }
  const current = await chrome.tabs.get(tab.id);
  const url = SavePopMedia.videoPage(current.url);
  return url ? { url, title: current.title } : null;
}

async function postFor(current) {
  if (current?.url) return SavePopPost.parse(current.url);
  if (typeof current?.id !== "number") return null;
  try {
    return SavePopPost.parse(await chrome.tabs.sendMessage(current.id, { action: "post-url" }, { frameId: 0 }));
  } catch {
    return null;
  }
}

async function setupSiteSwitch(current) {
  let address = current?.url;
  if (!address && typeof current?.id === "number") {
    try {
      address = await chrome.tabs.sendMessage(current.id, { action: "site-origin" }, { frameId: 0 });
    } catch { return; }
  }
  const site = SavePopMedia.floatingSite(address);
  if (!site) return;
  const toggle = document.getElementById("hideFloating");
  const error = document.getElementById("siteError");
  document.getElementById("siteHost").textContent = site.host;
  document.getElementById("site").hidden = false;
  try {
    toggle.checked = (await chrome.storage.local.get(site.key))[site.key] === true;
  } catch {
    error.textContent = "无法读取网站设置，请重新打开扩展。";
    return;
  }
  toggle.disabled = false;
  toggle.addEventListener("change", async () => {
    const hide = toggle.checked;
    toggle.disabled = true;
    error.textContent = "";
    try {
      if (hide) await chrome.storage.local.set({ [site.key]: true });
      else await chrome.storage.local.remove(site.key);
    } catch {
      toggle.checked = !hide;
      error.textContent = "未能保存网站设置，请重试。";
    } finally {
      toggle.disabled = false;
    }
  });
}

async function setup() {
  [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  void setupSiteSwitch(tab);
  const media = await currentMedia();
  const post = openedPost = await postFor(tab);
  const isSoundPost = post?.site === "TikTok" && Boolean(post.id);
  const origin = SavePopMedia.webUrl(isSoundPost ? post.url : media?.url)?.origin;
  const response = await chrome.runtime.sendMessage({ action: "ping", url: origin });
  if (!response?.ok) {
    statusMessage(response?.error || "桌面端连接失败", "error");
    return;
  }
  displayMedia(media || (post && { url: post.url, title: tab.title }));
  chooseButton.hidden = chooseButton.disabled = !post;
  downloadButton.hidden = Boolean(post && !media);
  if (post) statusMessage("已连接 SavePop，可选择帖子内容", "ready");
  else if (media) statusMessage("可发送至桌面端", "ready");
  else statusMessage("当前页面未识别到可下载的视频");
  downloadButton.disabled = !media;
  openedBili = SavePopMedia.biliVideoOnlyUrl(media?.url);
  videoOnlyButton.hidden = videoOnlyButton.disabled = !openedBili || response.biliVideoOnly !== true;
  for (const button of audioButtons) {
    button.hidden = !media || !response.audioFormats?.includes(button.dataset.format);
    button.disabled = button.hidden;
  }
  soundButton.hidden = soundButton.disabled = !isSoundPost || response.tikTokSound !== true;
  audioPanel.hidden = soundButton.hidden && !audioButtons.some(button => !button.hidden);
}

async function send(event, button, format) {
  if (!event.isTrusted || sending || button.disabled || button.hidden) return;
  sending = true;
  button.disabled = true;
  button.setAttribute("aria-busy", "true");
  statusMessage("正在发送…");
  let canRetry = true;
  try {
    const media = await currentMedia();
    displayMedia(media);
    if (!media) {
      canRetry = false;
      statusMessage("当前页面未识别到可下载的视频");
      return;
    }
    const only = button === videoOnlyButton;
    if (only && (!openedBili || SavePopMedia.biliVideoOnlyUrl(media.url) !== openedBili)) {
      canRetry = false;
      statusMessage("视频或分 P 已变化，请重新打开扩展", "error");
      return;
    }
    const request = { url: only ? openedBili : media.url, title: media.title, action: format ? "audio" : "download" };
    if (only) request.format = "video-only";
    else if (format) request.format = format;
    const response = await chrome.runtime.sendMessage(request);
    if (response?.ok) {
      canRetry = false;
      statusMessage(only ? "已提交仅视频任务，不含音轨" :
        format ? `已提交${button.textContent.trim()}提取任务` : "已交给 SavePop", "ready");
    } else {
      statusMessage(response?.error || "发送失败", "error");
    }
  } catch {
    statusMessage("发送失败，请重新打开扩展后重试", "error");
  } finally {
    sending = false;
    button.removeAttribute("aria-busy");
    button.disabled = !canRetry;
  }
}

function selectionRequest(post, page) {
  const request = { action: "select", url: post.url };
  const media = SavePopPost.clean(post, page?.url === post.url ? page.media : []);
  // Leave room in the 16 KiB bridge frame. The desktop can discover missing items by URL.
  const encoder = new TextEncoder();
  if (media.length) {
    request.media = media;
    while (media.length && encoder.encode(JSON.stringify(request)).length > 15872) media.pop();
    if (!media.length) delete request.media;
  }
  return request;
}

async function sendPost(event, button) {
  if (!event.isTrusted || sending || button.disabled || button.hidden) return;
  const sound = button === soundButton;
  sending = true;
  button.disabled = true;
  button.setAttribute("aria-busy", "true");
  statusMessage(sound ? "正在提交配乐…" : "正在打开选择窗口…");
  let submitted = false;
  try {
    const current = await chrome.tabs.get(tab.id);
    const post = await postFor(current);
    if (!post || post.url !== openedPost?.url) {
      statusMessage("页面已变化，请重新打开扩展", "error");
      return;
    }
    let request;
    if (sound) {
      request = { action: "tiktok-sound", url: post.url };
      let hint;
      try {
        hint = await chrome.tabs.sendMessage(tab.id, { action: "inspect-sound", url: post.url }, { frameId: 0 });
      } catch {
        // An older tab can still use the desktop's post reader.
      }
      if ((await postFor(await chrome.tabs.get(tab.id)))?.url !== post.url) {
        statusMessage("页面已变化，请重新打开扩展", "error");
        return;
      }
      if (hint?.postId === post.id && typeof hint?.playUrl === "string") {
        const withSound = { ...request, sound: hint };
        if (new TextEncoder().encode(JSON.stringify(withSound)).length <= 15872) request = withSound;
      }
    } else {
      let page;
      try {
        page = await chrome.tabs.sendMessage(tab.id, { action: "inspect-post", url: post.url }, { frameId: 0 });
      } catch {
        // Old tabs can still use desktop post discovery.
      }
      request = selectionRequest(post, page);
    }
    // Only the trusted popup may request a picker or sound. Never retry a launch automatically.
    let response;
    try {
      response = await chrome.runtime.sendNativeMessage("com.savepop.download", request);
    } catch {
      statusMessage("无法连接 SavePop 桌面桥接，请打开桌面端后重试", "error");
      return;
    }
    if (response?.ok === true) {
      submitted = true;
      const confirmation = request.sound ? "已提交当前页配乐 · " + Math.round(request.sound.duration) + " 秒" :
        "已提交 TikTok 配乐下载任务";
      statusMessage(sound ? confirmation : "请在 SavePop 中勾选要下载的项目", "ready");
    }
    else statusMessage(typeof response?.error === "string" && response.error
      ? response.error.slice(0, 200) : sound ? "桌面端未确认，请检查下载列表" : "桌面端未确认，请检查 SavePop 是否已打开选择窗口", "error");
  } catch {
    statusMessage("请重新打开扩展后重试", "error");
  } finally {
    sending = false;
    button.disabled = sound && submitted;
    button.removeAttribute("aria-busy");
  }
}

chooseButton.addEventListener("click", event => sendPost(event, chooseButton));
soundButton.addEventListener("click", event => sendPost(event, soundButton));
downloadButton.addEventListener("click", event => send(event, downloadButton));
videoOnlyButton.addEventListener("click", event => send(event, videoOnlyButton));
for (const button of audioButtons) {
  button.addEventListener("click", event => send(event, button, button.dataset.format));
}

async function setupFilePermission() {
  if (!chrome.permissions?.contains) return;
  const permission = { permissions: ["downloads"] };
  const toggle = document.getElementById("allowDownloads");
  const hint = document.getElementById("captureHint");
  const activity = document.getElementById("captureActivity");
  async function showActivity() {
    activity.textContent = "";
    if (!toggle.checked) return;
    const saved = await chrome.storage.local.get(null);
    const keys = Object.keys(saved).filter(key => key.startsWith("handoff:"));
    const count = keys.length;
    if (count) {
      if (keys.some(key => saved[key]?.checking)) {
        activity.textContent = "正在重新连接 SavePop。请打开桌面端确认进度，无需重复下载。";
        return;
      }
      const active = Object.values(await chrome.storage.session.get(keys));
      const updates = active.reduce((sum, job) => sum + (job.renewals || 0), 0);
      if (active.some(job => job.waiting)) {
        activity.textContent = "正在更新下载链接。如果进度停住，请在原下载页再点一次同一版本的下载按钮。";
        return;
      }
      activity.textContent = "SavePop 正在接管 " + count + " 个文件。" + (active.length
        ? "请保留原下载页，以便续传。" + (updates ? "已更新链接 " + updates + " 次。" : "")
        : "进度和取消操作请看桌面端。");
      return;
    }
    const result = (await chrome.storage.session.get("handoffResult")).handoffResult;
    if (!result || Date.now() - result.at > 10 * 60 * 1000) return;
    activity.textContent = ({
      completed: "上次下载已保存到 SavePop，Edge 副本已停止。",
      duplicate: "同一文件已在 SavePop 下载，已停止重复请求。",
      canceled: "上次下载已在 SavePop 中取消。",
      browser: "上次下载已交回 Edge。",
      blocked: "接管已停止，请查看 Edge 的安全提示。",
      fallback: "上次未能接管，已恢复 Edge 下载。"
    })[result.state] || "上次未能接管，请检查下载记录。";
  }
  const update = async () => {
    toggle.checked = await chrome.permissions.contains(permission);
    void showActivity().catch(() => {});
    hint.textContent = "授权后仅接管桌面设置中选中的格式。";
    if (!toggle.checked) return;
    try {
      const reply = await chrome.runtime.sendNativeMessage("com.savepop.download", { action: "file-rules" });
      const rules = reply?.fileRules;
      if (!reply?.ok || !rules) throw new Error();
      const types = rules.extensions.split(" ").filter(Boolean);
      hint.textContent = !rules.enabled ? "桌面端已暂停接管，可在设置中开启。" :
        !types.length ? "尚未选择格式，请在桌面设置中勾选。" :
        "监听 " + types.slice(0, 5).join("、").toUpperCase() +
        (types.length > 5 ? " 等 " + types.length + " 种格式" : "") +
        (rules.sites ? "，仅限指定网站。" : "。") + "按住 Shift 点击可跳过。";
    } catch {
      hint.textContent = "桌面端未就绪，文件仍由 Edge 下载。";
    }
  };
  await update();
  chrome.storage.onChanged.addListener(changes => {
    if (Object.keys(changes).some(key => key.startsWith("handoff:") || key === "handoffResult"))
      void showActivity().catch(() => {});
  });
  document.getElementById("capture").hidden = false;
  toggle.disabled = false;
  toggle.addEventListener("change", async event => {
    if (!event.isTrusted) return;
    toggle.disabled = true;
    try {
      if (toggle.checked) {
        // Permission requests must start directly in the user's click handler.
        await chrome.permissions.request(permission);
      } else {
        const saved = await chrome.storage.local.get(null);
        if (Object.keys(saved).some(key => key.startsWith("handoff:"))) {
          toggle.checked = true;
          hint.textContent = "正在接管文件，请在任务结束后关闭权限。";
          return;
        }
        await chrome.permissions.remove(permission);
      }
      await update();
    } catch {
      toggle.checked = await chrome.permissions.contains(permission).catch(() => false);
      hint.textContent = "未能更改下载权限，请检查 Edge 扩展设置。";
    } finally {
      toggle.disabled = false;
    }
  });
}

async function setupYouTubePermission() {
  const toggle = document.getElementById("allowYouTube");
  if (!toggle || !chrome.permissions || !chrome.storage?.session || chrome.extension?.inIncognitoContext) return;
  const permission = { origins: ["https://www.youtube.com/*"] };
  const state = document.getElementById("youtubeState");
  const diagnostics = document.getElementById("youtubeCheck");
  const messages = {
    connected: "已连接。下载时检查当前登录状态。",
    waiting: "已登录，正在等待专用窗口开始播放。请保持窗口打开。",
    player: "已登录。正在通过专用静音播放窗口接收分段，请勿关闭该窗口。",
    played: "上次已通过 Edge 播放器接收分段，文件校验结果请查看桌面端。",
    incomplete: "上次播放中断，未保存不完整的文件。",
    quality: "播放器未能保持目标画质，未保存低清版本。",
    blocked: "Edge 阻止了自动播放。请在原视频页确认能播放后再重试。",
    stalled: "播放停滞。请检查网络和原视频是否能在 Edge 里正常播放。",
    protected: "此视频受保护，无法保存。",
    unsupported: "播放器未提供可完整保存的音视频轨。",
    signedIn: "上次请求已使用 Edge 登录状态。",
    signedOut: "请在这个 Edge 窗口登录 YouTube 后重试。",
    verify: "YouTube 要求验证，请先打开原视频。",
    limited: "请求暂时受限，请稍后再试。",
    restricted: "当前账号无法播放该视频。",
    unknown: "未能确认登录状态，请在 Edge 打开原视频。",
    unavailable: "本次网页没有提供可下载的音视频轨。",
    offline: "桌面桥接未连接，请检查 SavePop 版本。",
    network: "暂时无法打开 YouTube 视频页。"
  };
  async function refresh() {
    toggle.checked = (await chrome.storage.local.get("youtubeEdgeEnabled")).youtubeEdgeEnabled === true &&
      await chrome.permissions.contains(permission);
    const status = (await chrome.storage.session.get("youtubeEdgeState")).youtubeEdgeState;
    state.textContent = toggle.checked ? messages[status] || "正在连接桌面桥接…" : "";
    if (diagnostics) diagnostics.hidden = !toggle.checked;
  }
  await refresh();
  if (diagnostics) {
    const input = document.getElementById("youtubeUrl");
    const result = document.getElementById("youtubeResult");
    const check = document.getElementById("checkVideo");
    diagnostics.addEventListener("toggle", () => {
      const current = SavePopMedia.videoPage(tab?.url);
      if (!input.value && current?.startsWith("https://www.youtube.com/watch?v=")) input.value = current;
    });
    check.addEventListener("click", async event => {
      if (!event.isTrusted || check.disabled || !toggle.checked) return;
      const id = /^https:\/\/www\.youtube\.com\/watch\?v=([\w-]{11})$/.exec(SavePopMedia.videoPage(input.value))?.[1];
      if (!id) { result.textContent = "请输入单条 YouTube 视频链接。"; return; }
      check.disabled = true;
      result.textContent = "正在检查播放信息…";
      try {
        const info = await SavePopYouTube.inspect(id);
        const status = info.state === "signedIn" ? "已登录，可直接下载。" :
          info.state === "unavailable" && info.seconds ? "已登录，需要使用播放器。" : messages[info.state];
        result.textContent = (status || "请检查登录状态。") + (info.seconds ?
          " 时长 " + info.seconds + " 秒，最高 " + info.height + "p，共 " + info.formats +
          " 条格式，视频直链 " + info.video + "，音频直链 " + info.audio +
          (info.adaptive ? "，动态分段" : "") + (info.playlist ? "，HLS" : "") + "。" : "");
      } catch { result.textContent = messages.network; }
      finally { check.disabled = false; }
    });
  }
  document.getElementById("youtube").hidden = false;
  toggle.disabled = false;
  chrome.storage.onChanged.addListener(changes => {
    if (changes.youtubeEdgeState || changes.youtubeEdgeEnabled) void refresh().catch(() => {});
  });
  toggle.addEventListener("change", async event => {
    if (!event.isTrusted || toggle.disabled) return;
    toggle.disabled = true;
    try {
      if (toggle.checked) {
        if (!await chrome.permissions.request(permission)) {
          toggle.checked = false;
          state.textContent = "未授权，仍按原方式下载。";
          return;
        }
        await chrome.storage.local.set({ youtubeEdgeEnabled: true });
      } else {
        // Stop requests even when Edge cannot remove an overlapping host grant.
        await chrome.storage.local.remove("youtubeEdgeEnabled");
        await chrome.permissions.remove(permission);
      }
      await refresh();
    } catch {
      await refresh().catch(() => {});
      state.textContent = "更改未完成，请在 Edge 扩展设置中核对权限。";
    } finally {
      toggle.disabled = false;
    }
  });
}

setupYouTubePermission().catch(() => { /* The normal downloader remains available. */ });
setupFilePermission().catch(() => { /* Video features stay available without download permission. */ });
setup().catch(() => { statusMessage("无法读取视频，请重新打开扩展", "error"); });
