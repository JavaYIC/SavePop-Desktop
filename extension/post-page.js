(() => {
  "use strict";

  const pinterest = /^(?:[a-z]{2,3}(?:-[a-z]{2})?\.)?pinterest\.(?:com(?:\.(?:au|mx|br|tr|ar|pt|ph|vn|co))?|co\.(?:uk|nz|kr|za)|de|fr|it|es|ca|nl|jp|ch|at|ru|pt|se|dk|ie|cl|ph|nz|cz|pl|in|kr|id|fi|be)$/;
  const cdns = {
    Instagram: /(?:^|\.)(?:cdninstagram\.com|fbcdn\.net)$/,
    X: /^(?:pbs|video)\.twimg\.com$/,
    TikTok: /(?:^|\.)(?:tiktokcdn(?:-us|-eu|-in)?\.com|tiktokv\.(?:com|us)|muscdn\.com|ibytedtos\.com)$/,
    Pinterest: /(?:^|\.)pinimg\.com$/
  };

  function asset(site, address) {
    const url = SavePopMedia.webUrl(address);
    if (!url || url.protocol !== "https:" || url.port || !cdns[site]?.test(url.hostname)) return null;
    return url;
  }

  function parse(address) {
    const url = SavePopMedia.webUrl(address);
    if (!url || url.port) return null;
    const { hostname, pathname } = url;
    let site, id, match;
    if (/^(?:(?:www|m)\.)?instagram\.com$/.test(hostname) &&
        (match = /^\/(?:[\w.]+\/)?(?:p|reels?|tv)\/([\w-]{1,64})\/?$/.exec(pathname))) {
      site = "Instagram";
      id = match[1];
    } else if (/^(?:(?:www|mobile)\.)?(?:x|twitter)\.com$/.test(hostname) &&
        (match = /^\/(?:[\w.]+|i\/web)\/status(?:es)?\/(\d{1,24})(?:\/(?:photo|video)\/\d{1,3})?\/?$/.exec(pathname))) {
      site = "X";
      id = match[1];
    } else if (/^(?:(?:www|m)\.)?tiktok\.com$/.test(hostname) &&
        (match = /^\/@[\w.]+\/(?:photo|video)\/(\d{1,24})\/?$/.exec(pathname))) {
      site = "TikTok";
      id = match[1];
    } else if (pinterest.test(hostname) && (match = /^\/pin\/(?:[^/]+--)?(\d{1,24})\/?$/.exec(pathname))) {
      site = "Pinterest";
      id = match[1];
    } else if ((/^(?:vm|vt)\.tiktok\.com$/.test(hostname) || hostname === "pin.it") && /^\/[\w-]{1,64}\/?$/.test(pathname) ||
        /^(?:www\.)?tiktok\.com$/.test(hostname) && /^\/t\/[\w-]{1,64}\/?$/.test(pathname)) {
      site = hostname === "pin.it" ? "Pinterest" : "TikTok";
    } else {
      for (const key of Object.keys(cdns)) {
        if (asset(key, url.href) && (/\.(?:gif|jpe?g|png|avif|webp|mp4)$/i.test(pathname) ||
            hostname === "pbs.twimg.com" && pathname.startsWith("/media/"))) return { site: key, url: url.href };
      }
      return null;
    }
    const index = url.searchParams.get("img_index");
    url.search = site === "Instagram" && /^[1-9]\d{0,2}$/.test(index || "") ? "?img_index=" + index : "";
    return { site, id, url: url.href };
  }

  function clean(post, items) {
    if (!post.id || !Array.isArray(items)) return [];
    const result = [];
    const known = new Set();
    for (const item of items.slice(0, 100)) {
      const url = asset(post.site, item?.url);
      if (!url || !["image", "gif", "video"].includes(item.type)) continue;
      if (post.site === "X" && url.hostname === "pbs.twimg.com" && !url.pathname.startsWith("/media/")) continue;
      if (url.hostname === "pbs.twimg.com") url.searchParams.set("name", "orig");
      if (known.has(url.pathname)) continue;
      known.add(url.pathname);
      const size = n => Number.isInteger(n) && n > 0 && n <= 65535 ? n : 0;
      result.push({ url: url.href, type: item.type, width: size(item.width), height: size(item.height),
        index: size(item.index) <= 100 ? size(item.index) : 0 });
    }
    return result;
  }

  function currentElements(post, doc) {
    if (!post?.id) return [];
    const belongs = element => {
      const timed = element.querySelector("time")?.closest("a[href]");
      const links = timed ? [timed] : [...element.querySelectorAll("a[href]")];
      return links.some(link => {
        const page = parse(link.href);
        return page?.id === post.id && page.site === post.site;
      });
    };
    let root;
    switch (post.site) {
      case "X":
        root = [...doc.querySelectorAll('article[data-testid="tweet"]')].find(belongs);
        return root?.querySelectorAll('[data-testid="tweetPhoto"] img, [data-testid="videoComponent"] video') || [];
      case "Instagram": {
        const articles = [...doc.querySelectorAll("main article,[role=dialog] article")];
        root = articles.find(belongs) || (articles.length === 1 ? articles[0] : null);
        return root?.querySelectorAll("img,video") || [];
      }
      case "TikTok":
        root = doc.querySelector('[data-e2e="browse-video"],[data-e2e="browse-photo"],[data-e2e="video-detail"]');
        return (root || doc).querySelectorAll(".swiper-slide img, [data-e2e=photo-item] img, [data-e2e=video-player] video");
      case "Pinterest":
        root = doc.querySelector('[data-test-id="pin-closeup-image"],[data-test-id="closeup-body"],[data-test-id="pin-visual-wrapper"]');
        return root?.querySelectorAll("img,video") || [];
      default: return [];
    }
  }

  function outsidePost(el, post) {
    if (el.closest('header,nav,[data-testid="UserAvatar-Container"],[data-test-id="more-like-this"]')) return true;
    const link = el.closest("a[href]");
    if (!link) return false;
    const owner = parse(link.href);
    return owner ? owner.id !== post.id : post.site === "Instagram";
  }

  // A photo pin can have several unrelated autoplaying videos below it.
  // Restrict toolbar discovery, without changing clicks on an actual hovered player.
  function pinVideos(address, doc) {
    const post = parse(address);
    if (post?.site !== "Pinterest" || !post.id) return null;
    const elements = currentElements(post, doc);
    const candidates = elements.length ? elements : doc.getElementsByTagName("video");
    return Array.from(candidates).filter(el => el.tagName === "VIDEO" && !outsidePost(el, post));
  }

  // Called only from the toolbar on user request. No observer, cookie access, or page mutation.
  function inspect(address, doc) {
    const post = parse(address);
    if (!post?.id) return [];
    const items = [];
    for (const el of currentElements(post, doc)) {
      if (outsidePost(el, post)) continue;
      const video = el.tagName === "VIDEO";
      const width = video ? el.videoWidth : el.naturalWidth;
      const height = video ? el.videoHeight : el.naturalHeight;
      if (!video && ((width && width < 96) || (height && height < 96))) continue;
      let url = asset(post.site, el.currentSrc || el.src);
      if (!video && el.srcset) {
        const candidates = el.srcset.split(",").map(part => /^(\S+)\s+(\d+)w$/.exec(part.trim())).filter(Boolean);
        for (const [, src] of candidates.sort((a, b) => Number(b[2]) - Number(a[2]))) {
          const larger = asset(post.site, src);
          if (larger) { url = larger; break; }
        }
      }
      // X's GIF player often uses a blob URL. A tweet_video_thumb poster identifies that public animation.
      if (video && post.site === "X" && !url) {
        const poster = asset(post.site, el.poster);
        const id = poster?.hostname === "pbs.twimg.com" && /^\/tweet_video_thumb\/([\w-]+)(?:\.jpg)?$/.exec(poster.pathname);
        if (id) url = new URL("https://video.twimg.com/tweet_video/" + id[1] + ".mp4");
      }
      if (!url || video && !/\.mp4$/i.test(url.pathname)) continue;
      const gif = /\.gif$/i.test(url.pathname) || video && el.closest('[data-testid="videoComponent"]')?.textContent?.trim() === "GIF";
      const slide = el.closest("[data-swiper-slide-index]")?.getAttribute("data-swiper-slide-index");
      items.push({ type: gif ? "gif" : video ? "video" : "image", url: url.href, width, height,
        index: slide != null && /^\d+$/.test(slide) ? Number(slide) + 1 : 0 });
      if (items.length >= 100) break;
    }
    return clean(post, items);
  }

  function soundHint(post, doc) {
    if (post?.site !== "TikTok" || !post.id) return null;
    const script = doc.getElementById("__UNIVERSAL_DATA_FOR_REHYDRATION__");
    if (script?.tagName !== "SCRIPT" || !script.textContent || script.textContent.length > 8 * 1024 * 1024) return null;
    let detail;
    try {
      detail = JSON.parse(script.textContent)?.__DEFAULT_SCOPE__?.["webapp.video-detail"];
    } catch {
      return null;
    }
    const item = detail?.itemInfo?.itemStruct;
    if (Number(detail?.statusCode ?? 0) !== 0 || item?.id !== post.id) return null;
    const music = item.music;
    if (typeof music?.id !== "string" || !/^\d{1,24}$/.test(music.id)) return null;
    const url = asset("TikTok", music.playUrl);
    const duration = Math.max(Number(music.duration ?? 0), Number(music.preciseDuration?.preciseDuration ?? 0));
    if (!url || !(duration > 0 && duration <= 86400)) return null;
    const label = value => typeof value === "string" && !value.includes("://") ? value.slice(0, 128) : undefined;
    return { postId: post.id, musicId: music.id, playUrl: url.href, duration,
      title: label(music.title), author: label(music.authorName) };
  }

  globalThis.SavePopPost = Object.freeze({ parse, clean, inspect, pinVideos, soundHint });
  if (typeof document !== "undefined" && typeof window !== "undefined" && window === window.top &&
      !location.protocol.endsWith("-extension:")) {
    chrome.runtime.onMessage.addListener((message, sender, respond) => {
      if (sender.id !== chrome.runtime.id || !["post-url", "inspect-post", "inspect-sound"].includes(message?.action)) return false;
      const current = parse(location.href);
      if (message.action === "post-url") {
        respond(current?.url || null);
        return false;
      }
      if (message.action === "inspect-sound") {
        if (sender.tab || (sender.url && sender.url !== chrome.runtime.getURL("popup.html"))) return false;
        respond(current && message.url === current.url ? soundHint(current, document) : null);
        return false;
      }
      respond(current && message.url === current.url ? { url: current.url, media: inspect(location.href, document) } : null);
      return false;
    });
  }
})();
