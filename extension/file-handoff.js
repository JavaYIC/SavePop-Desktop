"use strict";

(() => {
  const installerHost = "https://installer.marvelousdesigner.com";
  const downloadPage = "https://www.marvelousdesigner.com/products/download";
  function installerPage(value) {
    const page = SavePopMedia.webUrl(value);
    return page?.origin === "https://www.marvelousdesigner.com" && /^\/products\/download\/?$/.test(page.pathname);
  }

  function installerName(label) {
    const match = /^Download (\d{4})\.(\d{1,4})\.(\d{1,6})\.\d{1,8} for Windows$/.exec(label);
    return match && "MarvelousDesigner_Personal_" + match.slice(1).join("_") + "_Installer.exe";
  }

  // A trusted Shift-click opts out once. Never intercept page clicks or send a
  // media request from this script. Strip query strings before leaving the tab.
  if (typeof document !== "undefined") {
    function bypass(event) {
      if (!event.isTrusted || !event.shiftKey || !chrome.runtime?.id) return;
      const anchor = event.composedPath().find(node => node?.localName === "a");
      const target = SavePopMedia.webUrl(anchor?.href);
      chrome.runtime.sendMessage({ action: "file-bypass", path: target ? target.origin + target.pathname : "" })
        .catch(() => {});
    }
    document.addEventListener("click", bypass, true);
    document.addEventListener("auxclick", bypass, true);
    // This installer has short-lived URLs and two Windows buttons with the same label.
    // Retain the actual clicked button, never choose another edition or an arbitrary selector.
    if (typeof window !== "undefined" && window === window.top && installerPage(location.href)) {
      let original;
      function individualButton(label) {
        if (!installerName(label) || !document.querySelectorAll) return;
        const matches = [...document.querySelectorAll("button[aria-label]")].filter(button => {
          if (button.getAttribute("aria-label") !== label || !button.checkVisibility() || button.disabled) return false;
          const section = button.closest("section")?.parentElement?.closest("section");
          return section?.querySelector("h2")?.textContent?.trim() === "Individual License Installer";
        });
        return matches.length === 1 ? matches[0] : undefined;
      }
      document.addEventListener("click", event => {
        if (!event.isTrusted || event.shiftKey || !chrome.runtime?.id) return;
        const button = event.composedPath().find(node => node?.localName === "button");
        const label = button?.getAttribute("aria-label");
        if (!installerName(label)) return;
        // A trusted click can also supply a ticket while Edge is holding the
        // original job. Keep the binding when the exact button is clicked again.
        if (original?.button !== button || original.label !== label)
          original = { button, label, key: crypto.randomUUID() };
        chrome.runtime.sendMessage({ action: "installer-source", label, key: original.key,
          individual: individualButton(label) === button }).catch(() => {});
      }, true);
      chrome.runtime.onMessage.addListener((message, sender, reply) => {
        if (sender.id !== chrome.runtime.id || !installerPage(location.href)) return false;
        if (message?.action === "installer-rebind") {
          const button = individualButton(message.label);
          if (button) original = { button, label: message.label, key: crypto.randomUUID(), rebound: true };
          reply(button ? original.key : null);
          return false;
        }
        if (message?.action !== "installer-refresh") return false;
        if (!original || message.key !== original.key || !installerPage(location.href) ||
            !original.button.isConnected || original.button.disabled ||
            (original.rebound && individualButton(original.label) !== original.button) ||
            original.button.getAttribute("aria-label") !== original.label) {
          reply(false);
          return false;
        }
        original.button.click();
        reply(true);
        return false;
      });
      if (document.querySelectorAll)
        chrome.runtime.sendMessage({ action: "installer-page" }).catch(() => {});
    }
    return;
  }

  const pending = new Map();
  const busy = new Set();
  const keyFor = id => "handoff:" + id;
  const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
  const renewals = new Map();
  let clicked;
  let installerTab;
  // Edge can announce the downloads in a different order than the clicks.
  const skips = [];
  chrome.runtime.onMessage.addListener((message, sender) => {
    if (sender.id !== chrome.runtime.id || !sender.tab) return false;
    if (message?.action === "installer-page" && sender.frameId === 0 && sender.documentId &&
        !sender.tab.incognito && installerPage(sender.url)) {
      installerTab = { tab: sender.tab.id, documentId: sender.documentId };
      return false;
    }
    if (message?.action === "installer-source" && sender.frameId === 0 && sender.documentId &&
        installerPage(sender.url) && installerName(message.label) && typeof message.key === "string") {
      const name = installerName(message.label);
      const current = renewals.get(name)?.source;
      if (current && current.tab === sender.tab.id && current.documentId === sender.documentId) {
        // The page may have re-rendered the button. Only a new trusted click
        // in the original document can bind this job to its replacement.
        current.key = message.key;
      } else {
        clicked = { tab: sender.tab.id, documentId: sender.documentId, key: message.key, name, until: Date.now() + 30000,
          build: message.individual === true ? message.label.split(" ")[1] : undefined };
      }
      return false;
    }
    if (message?.action !== "file-bypass") return false;
    const origin = SavePopMedia.webUrl(sender.url)?.origin;
    if (origin) {
      if (skips.length >= 32) skips.shift();
      skips.push({ origin, path: SavePopMedia.webUrl(message.path)?.href, until: Date.now() + 6000 });
    }
    return false;
  });

  function bypassed(item) {
    while (skips.length && skips[0].until < Date.now()) skips.shift();
    if (!skips.length) return false;
    const paths = [item.url, item.finalUrl].map(value => {
      const url = SavePopMedia.webUrl(value);
      return url && url.origin + url.pathname;
    });
    let index = skips.findIndex(skip => skip.path && paths.includes(skip.path));
    if (index < 0) index = skips.findIndex(skip => !skip.path && SavePopMedia.webUrl(item.referrer)?.origin === skip.origin);
    if (index < 0) return false;
    skips.splice(index, 1);
    return true;
  }

  function candidate(item) {
    if (!item || !Number.isInteger(item.id) || !item.startTime || item.state !== "in_progress" ||
        item.paused || item.incognito || item.byExtensionId || item.danger !== "safe") return null;
    const original = SavePopMedia.webUrl(item.url);
    const url = SavePopMedia.webUrl(item.finalUrl || item.url);
    if (!original || !url) return null;
    const site = (SavePopMedia.webUrl(item.referrer) || original).hostname.toLowerCase().replace(/\.$/, "");
    const name = item.filename?.split(/[\\/]/).pop();
    const suffix = name?.match(/^.+\.([A-Za-z0-9]{1,16})$/)?.[1].toLowerCase();
    if (!site || !suffix || name.length > 200 || name.startsWith(".") || /[:\u0000-\u001f]/.test(name)) return null;
    const bytes = Number.isSafeInteger(item.totalBytes) && item.totalBytes > 0 ? item.totalBytes : 0;
    return { url: url.href, suffix, file: { name, bytes, site } };
  }

  function accepts(rules, entry) {
    if (!rules?.enabled || !entry || typeof rules.extensions !== "string" || typeof rules.sites !== "string" ||
        !rules.extensions.split(" ").includes(entry.suffix)) return false;
    const site = entry.file.site;
    return !rules.sites || rules.sites.split(" ").some(domain => site === domain || site.endsWith("." + domain));
  }

  function takeSource(entry) {
    if (!clicked || clicked.until < Date.now() ||
        entry.file.name.replace(/ \(\d+\)(?=\.exe$)/, "") !== clicked.name || !entry.file.bytes) return;
    const url = new URL(entry.url);
    if (url.origin !== installerHost || !url.search) return;
    const source = clicked;
    clicked = undefined;
    return source;
  }

  // Chrome storage.session survives a worker restart, but not an Edge restart.
  // Only the build number from a trusted individual Windows click can be
  // persisted. No download URL, filename, local path or document ID goes to disk.
  function activity(job, source, renewals, waiting = false) {
    if (!chrome.storage.session || !source) return;
    const { tab, documentId, key } = source;
    return chrome.storage.session.set({ [keyFor(job.id)]: { binding: { tab, documentId, key }, renewals, waiting } });
  }

  async function restoreInstaller(job, entry, binding) {
    if (!entry || new URL(entry.url).origin !== installerHost || !entry.file.bytes) return;
    const name = entry.file.name.replace(/ \(\d+\)(?=\.exe$)/, "");
    if (binding) return { ...binding, name };
    // After a full restart ask the official download page to bind exactly
    // one visible button for the same edition and build. Never pick by index.
    const label = "Download " + job.build + " for Windows";
    if (!job.build || installerName(label) !== name) return;
    const policy = await chrome.runtime.sendNativeMessage(host, { action: "file-rules" });
    if (!policy?.ok || !accepts(policy.fileRules, entry)) return;
    let page = installerTab;
    if (!page) {
      const tab = await chrome.tabs.create({ url: downloadPage, active: false });
      for (let n = 0; n < 20 && installerTab?.tab !== tab.id; n++) await delay(500);
      if (installerTab?.tab !== tab.id) return;
      page = installerTab;
    }
    for (let n = 0; n < 8; n++) {
      const key = await chrome.tabs.sendMessage(page.tab, { action: "installer-rebind", label },
        { documentId: page.documentId }).catch(() => null);
      if (typeof key === "string" && key) return { ...page, name, key };
      await delay(500);
    }
  }

  // Only for an admitted job after the desktop reports a denied, previously
  // progressing range. Never retain the document id or either ticket on disk.
  async function requestTicket(source, entry) {
    if (!source || renewals.has(source.name)) return;
    const policy = await chrome.runtime.sendNativeMessage(host, { action: "file-rules" });
    if (!policy?.ok || !accepts(policy.fileRules, entry)) return;
    let resolve, timer;
    const result = new Promise(done => { resolve = done; });
    renewals.set(source.name, { source, entry, resolve });
    try {
      const sent = await chrome.tabs.sendMessage(source.tab,
        { action: "installer-refresh", key: source.key }, { documentId: source.documentId });
      // If the button was replaced, leave a short window for a real click
      // on the same version instead of guessing a different button.
      if (sent !== true && sent !== false) return;
      timer = setTimeout(resolve, 60000);
      return await result;
    } catch {
      return;
    } finally {
      clearTimeout(timer);
      if (renewals.get(source.name)?.resolve === resolve) renewals.delete(source.name);
    }
  }

  async function supplyTicket(item, entry) {
    if (!renewals.size || !entry) return false;
    const name = entry.file.name.replace(/ \(\d+\)(?=\.exe$)/, "");
    const waiting = renewals.get(name);
    if (!waiting) return false;
    const fresh = new URL(entry.url), old = new URL(waiting.entry.url);
    if (fresh.origin !== installerHost || fresh.pathname !== old.pathname ||
        entry.file.site !== waiting.entry.file.site || entry.file.bytes !== waiting.entry.file.bytes) return false;
    // The original Edge entry remains available for fallback. This new response
    // is only the replacement URL, never a second desktop or browser transfer.
    renewals.delete(name);
    try {
      await chrome.downloads.cancel(item.id);
      waiting.resolve(fresh.search && fresh.search !== old.search ? fresh.href : undefined);
    } catch { waiting.resolve(); }
    return true;
  }

  async function current(job) {
    const [item] = await chrome.downloads.search({ id: job.id });
    return item?.startTime === job.startTime ? item : null;
  }

  function releaseReason(item) {
    if (!item) return null;
    if ((item.danger && item.danger !== "safe") ||
        ["FILE_BLOCKED", "FILE_VIRUS_INFECTED", "FILE_SECURITY_CHECK_FAILED", "SERVER_CERT_PROBLEM"].includes(item.error))
      return "blocked";
    if (item.state === "complete" || (item.state === "in_progress" && item.paused === false))
      return "browser";
    // A paused HTTP response can time out, disappear or be interrupted while
    // SavePop's independent requests are still healthy. Keep the admitted job.
    return null;
  }

  // Serialize requests on a single native port. A long transfer does not spawn
  // a new host process on every poll. SavePop replies only with an opaque state.
  function exchange(port, message) {
    return new Promise((resolve, reject) => {
      const close = () => {
        clearTimeout(timer);
        port.onMessage.removeListener(reply);
        port.onDisconnect.removeListener(disconnected);
      };
      const reply = value => { close(); resolve(value); };
      const disconnected = () => {
        void chrome.runtime.lastError;
        close();
        reject(new Error("Native host disconnected"));
      };
      const timer = setTimeout(disconnected, message.action === "file" ? 15000 : 5000);
      port.onMessage.addListener(reply);
      port.onDisconnect.addListener(disconnected);
      try { port.postMessage(message); } catch { disconnected(); }
    });
  }

  async function watch(job, context, submit) {
    const port = chrome.runtime.connectNative(host);
    const status = { action: "file-status", transferId: job.transferId };
    try {
      let message = submit ? { action: "file", transferId: job.transferId, url: context.entry.url,
        file: context.entry.file, ...(context.source && { canRenew: true }) } : status;
      while (true) {
        const response = await exchange(port, message);
        if (["file", "file-restore"].includes(message.action) && response?.fileState === "declined") return "failed";
        // A timeout or bad reply says nothing about ownership. Only a desktop
        // verdict (including a positive "missing") may hand a paused file back.
        if (!response?.ok || !["running", "renew", "restore", "failed", "missing", "completed", "canceled", "duplicate"]
          .includes(response.fileState)) throw new Error("Unconfirmed desktop state");
        if (job.checking) {
          delete job.checking;
          await chrome.storage.local.set({ [keyFor(job.id)]: job });
        }
        if (response.fileState === "restore") {
          // Only the desktop can request crash recovery. Never replay a URL
          // from storage, or create a new ID when the original is unavailable.
          const item = await current(job);
          const reason = releaseReason(item);
          if (reason) return reason;
          const original = item && candidate({ ...item, state: "in_progress", paused: false });
          if (!original) return "failed";
          const key = keyFor(job.id);
          const session = (await chrome.storage.session?.get(key))?.[key];
          message = { action: "file-restore", transferId: job.transferId, url: original.url, file: original.file,
            ...((context.source || job.build || session?.binding) && { canRenew: true }) };
          continue;
        }
        if (response.fileState === "renew") {
          const item = await current(job);
          const reason = releaseReason(item);
          if (reason) {
            await exchange(port, { action: "file-abort", transferId: job.transferId });
            return reason;
          }
          if (!context.source && item) {
            const key = keyFor(job.id);
            const session = (await chrome.storage.session?.get(key))?.[key];
            context.refreshed = session?.renewals || 0;
            context.entry = candidate({ ...item, state: "in_progress", paused: false });
            context.source = await restoreInstaller(job, context.entry, session?.binding);
          }
          const { source, entry } = context;
          await activity(job, source, context.refreshed, true);
          const url = await requestTicket(source, entry);
          message = { action: "file-renew", transferId: job.transferId };
          if (url) {
            entry.url = url;
            Object.assign(message, { url, file: entry.file });
            await activity(job, source, ++context.refreshed);
          }
          continue;
        }
        if (response.fileState !== "running") return response.fileState;
        await delay(1250);
        const item = await current(job);
        const reason = releaseReason(item);
        if (reason) {
          await exchange(port, { action: "file-abort", transferId: job.transferId });
          return reason;
        }
        message = status;
      }
    } finally {
      port.disconnect();
    }
  }

  async function settle(job, state) {
    const item = await current(job);
    const held = item?.state === "in_progress" && item.paused;
    const restorable = item?.state === "interrupted" && item.canResume && item.error?.startsWith("NETWORK_");
    if (item?.danger === "safe" && !item.incognito && !item.byExtensionId &&
        state !== "blocked" && state !== "browser") {
      if (state === "completed" || state === "canceled" || state === "duplicate") {
        if (held) await chrome.downloads.cancel(job.id);
      } else if (held || restorable) {
        await chrome.downloads.resume(job.id);
        state = "fallback";
      }
    }
    await chrome.storage.local.remove(keyFor(job.id));
    if (chrome.storage.session) await chrome.storage.session.remove(keyFor(job.id));
    // Session-only feedback: no filenames, website names or download links.
    if (chrome.storage.session)
      await chrome.storage.session.set({ handoffResult: { state, at: Date.now() } });
  }

  async function monitor(job, entry) {
    const source = entry && takeSource(entry);
    const context = { entry, source, refreshed: 0 };
    if (source?.build) {
      job.build = source.build;
      await chrome.storage.local.set({ [keyFor(job.id)]: job });
    }
    await activity(job, source, 0);
    for (let attempt = 0; attempt < 4; attempt++) {
      let state;
      try {
        // Never submit twice, even if the initial acknowledgement was lost.
        state = await watch(job, context, attempt === 0 && Boolean(entry));
      } catch {
        if (!job.checking) {
          job.checking = true;
          await chrome.storage.local.set({ [keyFor(job.id)]: job });
        }
        if (attempt === 1 || attempt === 2) await delay(1250 * attempt);
        continue;
      }
      return settle(job, state);
    }
    // Keep the original marker. The next alarm or Edge startup reconciles
    // this transfer even when the desktop bridge is down for several minutes.
  }

  async function start(item) {
    const initial = candidate(item);
    if (!initial || bypassed(item) || await supplyTicket(item, initial)) return;
    const key = keyFor(item.id);
    const previous = (await chrome.storage.local.get(key))[key];
    if (previous?.startTime === item.startTime && typeof previous.transferId === "string")
      return monitor(previous);
    const policy = await chrome.runtime.sendNativeMessage(host, { action: "file-rules" });
    if (!policy?.ok || !accepts(policy.fileRules, candidate(item))) return;
    const job = { id: item.id, startTime: item.startTime, transferId: crypto.randomUUID() };
    const latest = await current(job);
    const entry = candidate(latest);
    if (!accepts(policy.fileRules, entry) || bypassed(latest)) return;
    // No download URLs, headers or filesystem paths in extension storage.
    await chrome.storage.local.set({ [keyFor(job.id)]: job });
    try {
      await chrome.downloads.pause(job.id);
    } catch {
      await chrome.storage.local.remove(keyFor(job.id));
      return;
    }
    const paused = await current(job);
    const confirmed = paused?.paused && candidate({ ...paused, paused: false });
    if (!confirmed || confirmed.url !== entry.url || confirmed.file.name !== entry.file.name ||
        !accepts(policy.fileRules, confirmed)) return settle(job, "failed");
    await monitor(job, confirmed);
  }

  function run(id, work) {
    if (busy.has(id)) return;
    busy.add(id);
    requests++;
    // Before pause, errors leave Edge untouched. Once paused the durable marker
    // lets the startup/alarm handler reconcile the task if Edge was interrupted.
    work().catch(() => {}).finally(() => { busy.delete(id); requests--; });
  }

  async function recover() {
    if (!chrome.downloads || !await chrome.permissions.contains({ permissions: ["downloads"] })) return;
    for (const [key, job] of Object.entries(await chrome.storage.local.get(null))) {
      if (!key.startsWith("handoff:") || !Number.isInteger(job?.id) || key !== keyFor(job.id) ||
          !job.startTime || typeof job.transferId !== "string") continue;
      run(job.id, () => monitor(job));
    }
  }

  function created(item) {
    if (!Number.isInteger(item.id) || !item.startTime || item.state !== "in_progress" || item.incognito ||
        item.byExtensionId || item.paused || (item.danger && item.danger !== "safe")) return;
    // Chromium often supplies the path in onChanged. Only track newly created
    // downloads, not a pre-existing item the user happened to resume.
    if (item.filename) run(item.id, () => start(item));
    else {
      pending.set(item.id, item.startTime);
      // Search can already see the filename before onChanged is delivered.
      // Both paths must claim the same pending entry before they can run.
      inspectPending(item.id, item.startTime).catch(() => {});
      setTimeout(() => {
        if (pending.get(item.id) === item.startTime) pending.delete(item.id);
      }, 60000);
    }
  }

  async function inspectPending(id, startTime) {
    const item = await current({ id, startTime });
    if (pending.get(id) !== startTime || !item?.filename) return;
    pending.delete(id);
    run(id, () => start(item));
  }

  function changed(change) {
    if (!pending.has(change.id)) return;
    if (change.state && change.state.current !== "in_progress") return void pending.delete(change.id);
    if (!change.filename?.current) return;
    inspectPending(change.id, pending.get(change.id)).catch(() => {});
  }

  function install() {
    const api = chrome.downloads;
    if (!api) return;
    if (!api.onCreated.hasListener(created)) api.onCreated.addListener(created);
    if (!api.onChanged.hasListener(changed)) api.onChanged.addListener(changed);
    recover().catch(() => {});
  }
  chrome.permissions.onAdded.addListener(permission => {
    if (permission.permissions?.includes("downloads")) install();
  });
  chrome.runtime.onStartup?.addListener(() => recover().catch(() => {}));
  chrome.alarms.onAlarm.addListener(alarm => {
    if (alarm.name === updateAlarm) recover().catch(() => {});
  });
  install();
})();
