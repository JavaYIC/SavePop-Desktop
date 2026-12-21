(() => {
  "use strict";

  const youtubeHost = /^(?:[\w-]+\.)*(?:youtube\.com|youtube-nocookie\.com)$|^youtu\.be$/;
  const bilibiliHost = /^(?:[\w-]+\.)*bilibili\.com$/;
  const zhihuHosts = new Set(["zhihu.com", "www.zhihu.com", "zhuanlan.zhihu.com"]);
  const zhihuCard = "[data-lens-id], a.video-box, .VideoCard";
  const directMedia = /\.(?:mp4|m4v|m3u8|mpd)$/i;
  const maxUrlLength = 8192; // Matches BridgeFrames.MaxSourceLength.

  function webUrl(value) {
    if (typeof value !== "string" || value.length > maxUrlLength || /[\u0000-\u001F\u007F-\u009F]/.test(value)) return null;
    try {
      const url = new URL(value);
      if ((url.protocol === "https:" || url.protocol === "http:") && !url.username && !url.password) {
        url.hash = "";
        return url.href.length <= maxUrlLength ? url : null;
      }
    } catch {
      // Empty media elements and blob URLs do not provide a usable HTTP address.
    }
    return null;
  }

  function zhihuVideo(value) {
    let url = webUrl(value);
    if (url?.origin === "https://link.zhihu.com" && url.pathname === "/") {
      url = webUrl(url.searchParams.get("target"));
    }
    if (!url || !["https://www.zhihu.com", "https://zhihu.com", "https://v.vzuu.com"].includes(url.origin)) return null;
    const id = /^\/video\/(\d{8,20})\/?$/.exec(url.pathname)?.[1];
    return id ? "https://www.zhihu.com/video/" + id : null;
  }

  // Only inspect the current card. Keep 19-digit lens IDs as strings.
  function zhihuTarget(card) {
    if (!card || card.getAttribute("data-video-playable") === "false") return null;
    const id = card.getAttribute("data-lens-id");
    const link = zhihuVideo(card.href);
    if (id) {
      if (!/^\d{8,20}$/.test(id)) return null;
      const url = "https://www.zhihu.com/video/" + id;
      return link && link !== url ? null : url;
    }
    if (link) return link;
    const links = card.querySelectorAll("a[href*='/video/'], iframe[src*='/video/']");
    const targets = new Set(Array.from(links, el => zhihuVideo(el.href || el.src)).filter(Boolean));
    return targets.size === 1 ? targets.values().next().value : null;
  }

  function videoPage(value) {
    const url = webUrl(value);
    if (!url) return null;
    if (zhihuHosts.has(url.hostname) || url.hostname === "v.vzuu.com") {
      const video = zhihuVideo(value);
      if (video) return video;
    }

    if (youtubeHost.test(url.hostname)) {
      const [section, item] = url.pathname.split("/").filter(Boolean);
      const id = url.hostname === "youtu.be" ? section
        : section === "watch" ? url.searchParams.get("v")
        : ["shorts", "embed", "live"].includes(section) ? item
        : null;
      return id && /^[\w-]{11}$/.test(id) ? `https://www.youtube.com/watch?v=${id}` : null;
    }

    if (bilibiliHost.test(url.hostname)) {
      const match = /^\/video\/(BV[a-zA-Z0-9]+|av\d+)\/?$/i.exec(url.pathname);
      const playerId = url.hostname === "player.bilibili.com" && url.pathname === "/player.html"
        ? (url.searchParams.get("bvid") || `av${url.searchParams.get("aid") || ""}`)
        : "";
      const id = match?.[1] || playerId;
      if (/^(?:BV[a-zA-Z0-9]+|av\d+)$/i.test(id || "")) {
        const part = url.searchParams.get("p") || url.searchParams.get("page");
        return `https://www.bilibili.com/video/${id}${part && /^[1-9]\d*$/.test(part) ? `?p=${part}` : ""}`;
      }
      const episode = /^\/bangumi\/play\/(ep\d+)\/?$/i.exec(url.pathname);
      return episode ? `https://www.bilibili.com/bangumi/play/${episode[1]}` : null;
    }

    return directMedia.test(url.pathname) ? url.href : null;
  }

  function downloadAddress(page, source, card) {
    const pageUrl = webUrl(page);
    if (pageUrl && zhihuHosts.has(pageUrl.hostname)) {
      if (card) return zhihuTarget(card);
      // A post URL selects clip one, and currentSrc can be a low-resolution preview.
      if (/^\/(?:p|answer|question\/\d+\/answer|tardis\/(?:zm|bd)\/(?:art|ans))\/\d+\/?$/.test(pageUrl.pathname)) return null;
      if (/^\/pin\/\d+\/?$/.test(pageUrl.pathname)) return pageUrl.origin + pageUrl.pathname;
    }
    const known = videoPage(page);
    if (known) return known;

    // Use the page with the extractor on recognized services, so the current playback
    // quality does not limit the highest quality that can be downloaded.
    if (!pageUrl || youtubeHost.test(pageUrl.hostname) || bilibiliHost.test(pageUrl.hostname)) {
      return null;
    }
    const mediaUrl = webUrl(source);
    if (mediaUrl && directMedia.test(mediaUrl.pathname)) return mediaUrl.href;
    return pageUrl.href;
  }

  function biliVideoOnlyUrl(value) {
    const page = videoPage(value);
    return page && /^https:\/\/www\.bilibili\.com\/video\/(?:BV[A-Za-z0-9]{10}|av\d+)(?:\?p=\d+)?$/.test(page)
      ? page : null;
  }

  // Match the address bar, never the video CDN. Keep sibling subdomains independent.
  function floatingSite(address) {
    try {
      const url = new URL(address);
      const host = url.hostname.replace(/\.$/, "");
      if (host && (url.protocol === "https:" || url.protocol === "http:")) {
        return { host, key: "hideFloating:" + host };
      }
    } catch { /* An internal tab or opaque origin has no site preference. */ }
    return null;
  }

  globalThis.SavePopMedia = Object.freeze({ webUrl, videoPage, downloadAddress, biliVideoOnlyUrl, zhihuCard, floatingSite,
    isZhihu: host => zhihuHosts.has(host) });
})();
