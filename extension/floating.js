(() => {
  "use strict";

  const panel = document.createElement("div");
  panel.dataset.savepopFloating = "";
  panel.lang = "zh-CN";
  panel.dir = "ltr";
  Object.assign(panel.style, {
    position: "fixed",
    inset: "0 auto auto 0",
    width: "max-content",
    height: "max-content",
    pointerEvents: "none",
    zIndex: "2147483647",
    visibility: "hidden"
  });

  const root = panel.attachShadow({ mode: "open" });
  const styles = document.createElement("link");
  styles.rel = "stylesheet";
  styles.href = chrome.runtime.getURL("floating.css");
  const frame = document.createElement("div");
  frame.className = "neon";
  const button = document.createElement("button");
  const zhihu = SavePopMedia.isZhihu(location.hostname);
  const downloadLabel = zhihu ? "用 SavePop 下载当前知乎视频" : "用 SavePop 下载 MP4";
  button.type = "button";
  button.className = "download";
  button.title = downloadLabel;
  button.setAttribute("aria-label", button.title);
  button.innerHTML = `
    <svg viewBox="0 0 24 24" width="18" height="18" aria-hidden="true">
      <path d="M12 3v12m-5-5 5 5 5-5M4 16v4h16v-4" fill="none" stroke="currentColor"
        stroke-width="2" stroke-linecap="round" stroke-linejoin="round" />
    </svg>
    <span class="label" aria-hidden="true">下载</span>
    <span class="feedback" aria-live="polite"></span>`;
  const feedback = button.querySelector(".feedback");
  const explanation = document.createElement("span");
  explanation.className = "explanation";
  explanation.setAttribute("role", "alert");
  frame.append(button);
  root.append(styles, frame, explanation);
  document.documentElement.append(panel);

  const videos = document.getElementsByTagName("video");
  let displayedUrl = null;
  let styled = false;
  let player = null;
  let lastAddress = "";
  let cachedSelectors = null;
  let pointer = null;
  let feedbackFor = null;
  let requestedFrame = 0;
  let resetTimer = 0;
  let state = "";
  const playerSize = new ResizeObserver(refreshSoon);

  // Cross-origin players use the top-level site's preference, not their own.
  const ancestors = location.ancestorOrigins;
  const site = SavePopMedia.floatingSite(ancestors?.length ? ancestors[ancestors.length - 1] : location.origin);
  let hiddenBySite = false;
  if (site) {
    let revision = 0;
    const apply = hidden => {
      hiddenBySite = hidden;
      if (hidden) clearPointer();
      else refreshSoon();
    };
    const read = () => {
      const snapshot = ++revision;
      hiddenBySite = null; // Avoid a flash while waiting for the saved preference.
      chrome.storage.local.get(site.key, values => {
        const failed = chrome.runtime.lastError;
        if (snapshot === revision) apply(failed ? false : values[site.key] === true);
      });
    };
    chrome.storage.local.onChanged.addListener(changes => {
      if (changes[site.key]) {
        revision++;
        apply(changes[site.key].newValue === true);
      }
    });
    addEventListener("pageshow", event => { if (event.persisted) read(); });
    read();
  }

  styles.addEventListener("load", () => {
    styled = true;
    refreshSoon();
  }, { once: true });

  function videoIn(media) {
    return media instanceof HTMLVideoElement ? media : media?.querySelector("video");
  }

  function currentPinVideo(video) {
    const item = video?.closest(".PinItem");
    if (!item) return videos.length === 1 && !document.querySelector(".PinItem");
    // A pin URL downloads its first video. Only use it for the unique video of this post,
    // ignoring other players in recommendations without ever submitting them as this pin.
    const players = item.querySelectorAll("video");
    if (players.length !== 1 || players[0] !== video) return false;
    const links = item.querySelectorAll('a[href*="/pin/"]');
    if (!links.length) return videos.length === 1;
    const path = location.pathname.replace(/\/$/, "");
    for (const link of links) {
      if (link.closest(".PinItem") !== item) continue;
      const url = SavePopMedia.webUrl(link.href);
      if (url?.origin === location.origin && url.pathname.replace(/\/$/, "") === path) return true;
    }
    return false;
  }

  function information(media) {
    if (!media?.isConnected) return null;
    const video = videoIn(media);
    if (video?.mediaKeys) return null;
    const card = zhihu ? media.closest(SavePopMedia.zhihuCard) : null;
    if (zhihu && !card && /^\/pin\//.test(location.pathname) && !currentPinVideo(video)) return null;
    const url = SavePopMedia.downloadAddress(location.href, video?.currentSrc || video?.src, card);
    return url ? { url, title: card?.getAttribute("data-name") || document.title } : null;
  }

  function detailPlayerSelectors() {
    if (self !== top) return null;
    if (lastAddress !== location.href) {
      lastAddress = location.href;
      cachedSelectors = selectorsForPage();
    }
    return cachedSelectors;
  }

  function selectorsForPage() {
    if (zhihu) return [SavePopMedia.zhihuCard];
    const page = SavePopMedia.videoPage(location.href);
    if (page?.startsWith("https://www.youtube.com/watch?v=")) {
      return location.pathname.startsWith("/shorts/")
        ? ["ytd-reel-video-renderer[is-active] #movie_player", "#shorts-player"]
        : ["#movie_player", "ytd-watch-flexy #player-container-inner", "ytm-player"];
    }
    if (page?.startsWith("https://www.bilibili.com/")
        && /^\/(?:video\/|bangumi\/play\/)/.test(location.pathname)) {
      return [".bpx-player-video-area", ".bpx-player-container", "#bilibili-player", "#playerWrap"];
    }
    return null;
  }

  function setPlayer(next) {
    if (next === player) return;
    if (player) playerSize.unobserve(player);
    player = next;
    if (player) playerSize.observe(player);
  }

  function atPointer(media) {
    if (!media?.isConnected || !pointer) return false;
    const box = media.getBoundingClientRect();
    if (box.width < 150 || box.height < (zhihu ? 56 : 84) || pointer.x < box.left || pointer.x > box.right
      || pointer.y < box.top || pointer.y > box.bottom) return false;
    const display = getComputedStyle(media);
    return display.visibility === "visible" && Number(display.opacity) > 0 && Boolean(information(media));
  }

  // Zhihu puts its full-size controls and video in separate nested layers. Their
  // nearest common container must match the video, not the entire post or a dialog.
  function overZhihuControls(video, hit) {
    for (let box = video.parentElement; box && box !== document.body && box !== document.documentElement;
      box = box.parentElement) {
      if (!box.contains(hit)) continue;
      const outer = box.getBoundingClientRect();
      const inner = video.getBoundingClientRect();
      return ["top", "right", "bottom", "left"].every(side => Math.abs(outer[side] - inner[side]) <= 4);
    }
    return false;
  }

  function underPointer() {
    if (!pointer) return null;
    // Hit-test again after scrolling or a player swap, even without a mouse move.
    let hit = document.elementFromPoint(pointer.x, pointer.y);
    if (hit === panel) {
      hit = document.elementsFromPoint(pointer.x, pointer.y).find(node => node !== panel);
    }
    if (!hit) return null;

    // A poster or playback control may be under the cursor before a video exists.
    const selectors = detailPlayerSelectors();
    if (selectors) {
      for (const selector of selectors) {
        const container = hit.closest(selector);
        if (atPointer(container)) return container;
      }
      if (!zhihu) return null;
    }

    if (hit instanceof HTMLVideoElement) return atPointer(hit) ? hit : null;
    for (const media of videos) {
      // Custom controls often sit beside the video inside the player.
      if (atPointer(media) && (hit.contains(media) ||
          (media.parentElement !== document.body && media.parentElement?.contains(hit)) ||
          (zhihu && overZhihuControls(media, hit)))) return media;
    }
    return null;
  }

  function place() {
    if (!styled || !player?.isConnected || videoIn(player)?.mediaKeys) {
      panel.style.visibility = "hidden";
      return;
    }
    const box = player.getBoundingClientRect();
    const viewport = document.documentElement;
    const right = Math.min(box.right, viewport.clientWidth);
    const top = Math.max(box.top, 0);
    const left = Math.max(box.left, 0);
    const bottom = Math.min(box.bottom, viewport.clientHeight);
    if (right - left < panel.offsetWidth + 20 || bottom - top < panel.offsetHeight + 18) {
      panel.style.visibility = "hidden";
      return;
    }
    panel.style.transform = `translate(${Math.round(right - panel.offsetWidth - 10)}px, ${Math.round(top + 14)}px)`;
    if (state === "error") {
      explanation.style.maxWidth = `${Math.min(270, right - 20)}px`;
      explanation.classList.toggle("above", top + 156 > viewport.clientHeight && top > 120);
    }
    panel.style.visibility = "visible";
  }

  function refreshSoon() {
    if (hiddenBySite !== false || requestedFrame) return;
    requestedFrame = requestAnimationFrame(() => {
      requestedFrame = 0;
      if (hiddenBySite !== false) return;
      const next = underPointer();
      if (state && next && next !== feedbackFor) {
        if (state === "pending") {
          panel.style.visibility = "hidden";
          return;
        }
        showState("", "", downloadLabel);
      }
      setPlayer(next);
      if (zhihu) {
        const media = information(next);
        displayedUrl = media?.url;
        if (!state && media && button.title !== "用 SavePop 下载 MP4 · " + media.title) {
          button.title = "用 SavePop 下载 MP4 · " + media.title;
          button.setAttribute("aria-label", button.title);
        }
      }
      place();
    });
  }

  function trackPointer(event) {
    if (hiddenBySite) return;
    if (!event.isTrusted || event.pointerType === "touch" || event.sourceCapabilities?.firesTouchEvents) return;
    pointer = { x: event.clientX, y: event.clientY };
    if (player || videos.length || detailPlayerSelectors()) refreshSoon();
  }
  const passiveCapture = { capture: true, passive: true };
  addEventListener("pointermove", trackPointer, passiveCapture);
  if (zhihu) {
    // A card can move under a stationary cursor while the article loads or scrolls.
    addEventListener("pointerover", trackPointer, passiveCapture);
    addEventListener("mousemove", trackPointer, passiveCapture);
  }

  function clearPointer() {
    pointer = null;
    setPlayer(null);
    panel.style.visibility = "hidden";
  }

  addEventListener("pointerout", event => {
    if (!event.relatedTarget || event.relatedTarget instanceof HTMLIFrameElement) clearPointer();
  }, { capture: true, passive: true });
  addEventListener("pointercancel", clearPointer, true);
  addEventListener("blur", clearPointer);
  document.addEventListener("visibilitychange", () => {
    if (document.hidden) clearPointer();
  });

  addEventListener("scroll", refreshSoon, { capture: true, passive: true });
  addEventListener("resize", refreshSoon);
  addEventListener("pageshow", refreshSoon);
  document.addEventListener("yt-navigate-finish", refreshSoon);
  addEventListener("pagehide", clearPointer);
  document.addEventListener("fullscreenchange", () => {
    const container = document.fullscreenElement;
    (container && !(container instanceof HTMLVideoElement) ? container : document.documentElement).append(panel);
    refreshSoon();
  });

  // The hovered video can be recreated during SPA navigation without new pointer events.
  const observer = new MutationObserver(() => {
    if (pointer && (player || videos.length || detailPlayerSelectors())) refreshSoon();
  });
  observer.observe(document.documentElement, { childList: true, subtree: true });
  document.addEventListener("encrypted", refreshSoon, true);
  document.addEventListener("loadedmetadata", refreshSoon, true);

  function showState(next, label, detail = label) {
    clearTimeout(resetTimer);
    state = next;
    button.dataset.state = next;
    button.setAttribute("aria-disabled", String(next === "pending" || next === "success"));
    button.setAttribute("aria-busy", String(next === "pending"));
    button.title = detail;
    button.setAttribute("aria-label", detail);
    feedback.textContent = label;
    explanation.textContent = next === "error" ? detail : "";
    if (!next) feedbackFor = null;
    if (next === "error" || next === "success") refreshSoon();
    if (next !== "pending" && next) {
      resetTimer = setTimeout(() => {
        showState("", "", downloadLabel);
        refreshSoon();
      }, next === "error" ? 4200 : 1600);
    }
  }

  button.addEventListener("click", async event => {
    if (!event.isTrusted || hiddenBySite !== false) return;
    event.preventDefault();
    event.stopPropagation();
    if (state === "pending" || state === "success") return;
    feedbackFor = player;
    const media = information(player);
    if (!media || (zhihu && (media.url !== displayedUrl || underPointer() !== player))) {
      refreshSoon();
      showState("error", "无法识别", "没有识别到可下载的视频");
      return;
    }
    showState("pending", "正在发送…");
    try {
      const response = await chrome.runtime.sendMessage({ action: "download", ...media });
      if (response?.ok) showState("success", "已交给 SavePop");
      else showState("error", "发送失败", response?.error || "SavePop 未接收请求");
    } catch {
      showState("error", "发送失败", "扩展连接已中断，请刷新页面后重试");
    }
  });

  chrome.runtime.onMessage.addListener((message, sender, respond) => {
    if (sender.id !== chrome.runtime.id) return false;
    if (message?.action === "site-origin" && self === top) {
      respond(location.origin);
      return false;
    }
    if (message?.action !== "inspect") return false;
    const pinVideos = globalThis.SavePopPost?.pinVideos(location.href, document);
    let media = !pinVideos || pinVideos.includes(player) ? information(player) : null;
    if (!media && !videoIn(player)?.mediaKeys && !(zhihu && videos.length > 1)) {
      for (const video of pinVideos ?? videos) {
        media = information(video);
        if (media) break;
      }
    }
    const page = !media && !videos.length && SavePopMedia.videoPage(location.href);
    respond(media || (page ? { url: page, title: document.title } : null));
    return false;
  });
})();
