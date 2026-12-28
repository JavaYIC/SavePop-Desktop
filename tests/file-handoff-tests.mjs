import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { setImmediate } from "node:timers/promises";
import vm from "node:vm";

const load = name => readFile(new URL("../extension/" + name, import.meta.url), "utf8");
const [script, targets, manifest] = await Promise.all(["file-handoff.js", "media-target.js", "manifest.json"].map(load));
const defaults = { enabled: true, extensions: "exe zip rar 7z pdf", sites: "" };
const sample = { id: 20, filename: "C:\\Edge\\setup.EXE", state: "in_progress", startTime: "2026-01-01T00:00:00Z",
  paused: false, url: "https://example.org/setup", finalUrl: "https://cdn.example.org/dl?test=ephemeral",
  referrer: "https://www.example.org/download", danger: "safe", totalBytes: 12345 };

function signal() {
  const listeners = new Set();
  return {
    addListener: fn => listeners.add(fn), removeListener: fn => listeners.delete(fn),
    hasListener: fn => listeners.has(fn), send: (...args) => listeners.forEach(fn => fn(...args))
  };
}

async function browser({ change = {}, rules = defaults, finish = "completed", initial = {}, pauseError = false,
  during, permission = true, lost = false, reply, beforeRecovery } = {}) {
  const item = { ...sample, ...change };
  const sent = [], actions = [], records = [];
  const store = { ...initial };
  const downloads = {
    onCreated: signal(), onChanged: signal(), search: async () => [{ ...item }],
    pause: async () => { if (pauseError) throw new Error("finished"); actions.push("pause"); item.paused = true; },
    resume: async () => { actions.push("resume"); item.paused = false; },
    cancel: async id => {
      if (id !== item.id) { actions.push("renewal"); return; }
      actions.push("cancel"); item.state = "interrupted";
    }
  };
  const chrome = {
    storage: { local: {
      get: async () => ({ ...store }), remove: async key => { delete store[key]; },
      set: async value => { Object.assign(store, value); records.push(JSON.stringify(value)); }
    } },
    alarms: { onAlarm: signal() },
    permissions: { contains: async () => permission, onAdded: signal() },
    downloads: permission ? downloads : undefined,
    runtime: {
      id: "extension", onMessage: signal(),
      sendNativeMessage: async (_, request) => { sent.push(request); return { ok: true, fileRules: rules }; },
      connectNative() {
        const onMessage = signal(), onDisconnect = signal();
        return {
          onMessage, onDisconnect, disconnect() {},
          postMessage(request) {
            sent.push(request);
            queueMicrotask(() => {
              const custom = reply?.(request);
              if (custom) return onMessage.send(custom);
              if (request.action === "file") {
                during?.(item);
                if (lost) return onDisconnect.send();
                onMessage.send({ ok: true, fileState: "running" });
              } else onMessage.send({ ok: true, fileState: typeof finish === "function" ? finish(request) : finish });
            });
          }
        };
      }
    }
  };
  const env = { chrome, requests: 0, URL, crypto, host: "test", updateAlarm: "update",
    setTimeout(fn, delay) { if (delay === 1250 || delay === 2500) queueMicrotask(fn); }, clearTimeout() {} };
  vm.runInNewContext(targets, env);
  vm.runInNewContext(script, env);
  beforeRecovery?.(chrome, downloads);
  await setImmediate();
  return { actions, sent, records, item, env, store, downloads,
    async start() { downloads.onCreated.send({ ...item }); await setImmediate(); assert.equal(env.requests, 0); } };
}

test("download management is opt-in, video scripts and permissions remain independent", async () => {
  const config = JSON.parse(manifest);
  assert.deepEqual(config.optional_permissions, ["downloads"]);
  assert.ok(!config.permissions.includes("downloads") && config.content_scripts[0].js.includes("floating.js"));
  const view = await browser({ permission: false });
  await view.start();
  assert.deepEqual(view.sent, []);
  view.env.chrome.downloads = view.downloads;
  view.env.chrome.permissions.onAdded.send({ permissions: ["downloads"] });
  await view.start();
  assert.deepEqual(view.actions, ["pause", "cancel"]);
});

test("late filename yields one transfer with a leaf name and no persisted URL or local path", async () => {
  const view = await browser({ change: { filename: "" }, rules: { ...defaults, sites: "example.org" } });
  await view.start();
  assert.deepEqual(view.actions, []);
  view.item.filename = sample.filename;
  for (let n = 0; n < 2; n++) view.downloads.onChanged.send({ id: sample.id, filename: { current: sample.filename } });
  await setImmediate();
  assert.deepEqual(view.actions, ["pause", "cancel"]);
  assert.deepEqual(view.sent.map(m => m.action), ["file-rules", "file", "file-status"]);
  const [, request, status] = view.sent;
  assert.equal(request.url, sample.finalUrl);
  assert.deepEqual({ ...request.file }, { site: "www.example.org", name: "setup.EXE", bytes: 12345 });
  assert.equal(status.transferId, request.transferId);
  assert.doesNotMatch(view.records[0], /https|ephemeral|Edge|EXE/);
  assert.deepEqual(view.store, {});
});

test("a new Edge item already named in search is admitted once even without the filename event", async () => {
  for (const race of [false, true]) {
    const view = await browser();
    const filename = { id: sample.id, filename: { current: sample.filename } };
    view.downloads.onCreated.send({ ...view.item, filename: "" });
    if (race) view.downloads.onChanged.send(filename);
    await setImmediate();
    assert.deepEqual(view.actions, ["pause", "cancel"]);
    view.downloads.onChanged.send(filename);
    await setImmediate();
    assert.equal(view.sent.filter(message => message.action === "file").length, 1);
  }
  for (const change of [{ paused: true }, { state: "complete" }, { startTime: "other" }, { danger: "dangerous" }]) {
    const view = await browser({ change });
    view.downloads.onCreated.send({ ...sample, filename: "" });
    await setImmediate();
    assert.deepEqual(view.actions, []);
    assert.deepEqual(view.sent, []);
  }
});

test("unselected types and sites, unsafe or private downloads and unsupported schemes stay in Edge", async () => {
  for (const change of [{ filename: "book.docx" }, { incognito: true }, { byExtensionId: "other" },
    { danger: "dangerous" }, { danger: "uncommon" }, { paused: true }, { state: "complete" }, { url: "blob:https://example.org/x" },
    { finalUrl: "https://me@example.org/file" }, { referrer: "https://notexample.org/" }]) {
    const view = await browser({ change, rules: { ...defaults, sites: "example.org" } });
    await view.start();
    assert.deepEqual(view.actions, []);
    assert.ok(view.sent.every(request => !request.url));
  }
  for (const options of [{ rules: null }, { rules: { ...defaults, enabled: false } },
    { rules: { ...defaults, extensions: "" } }, { pauseError: true }]) {
    const view = await browser(options);
    await view.start();
    assert.deepEqual(view.actions, []);
    assert.deepEqual(view.store, {});
  }
});

test("Shift opts out once for the clicked link; page messages cannot queue a file", async () => {
  const view = await browser();
  const sender = { id: "extension", tab: { id: 4 }, url: sample.referrer };
  const signal = view.env.chrome.runtime.onMessage;
  signal.send({ action: "file", url: sample.url }, sender);
  signal.send({ action: "file-bypass", path: sample.url }, sender);
  await view.start();
  assert.deepEqual(view.sent, []);
  await view.start();
  assert.deepEqual(view.actions, ["pause", "cancel"]);
});

test("two Shift clicks opt out independently even with out-of-order creation", async () => {
  const view = await browser();
  const sender = { id: "extension", tab: { id: 4 }, url: sample.referrer };
  for (const path of [sample.url, sample.url + "-two"])
    view.env.chrome.runtime.onMessage.send({ action: "file-bypass", path }, sender);
  await view.start();
  view.item.url += "-two";
  await view.start();
  assert.deepEqual(view.sent, []);
  await view.start();
  assert.deepEqual(view.actions, ["pause", "cancel"]);
});

test("an uncertain status is not a failure, and duplicate admissions never resume Edge", async () => {
  for (const state of ["declined", "duplicate"]) {
    const view = await browser({ reply: () => ({ ok: state !== "declined", fileState: state }) });
    await view.start();
    assert.deepEqual(view.actions, ["pause", state === "declined" ? "resume" : "cancel"]);
    assert.deepEqual(view.store, {});
  }
  let checks = 0;
  const view = await browser({ reply: m => m.action === "file-status" && ++checks === 1 && { ok: false } });
  await view.start();
  assert.deepEqual(view.sent.map(m => m.action), ["file-rules", "file", "file-status", "file-status"]);
  assert.deepEqual(view.actions, ["pause", "cancel"]);
  assert.equal(new Set(view.sent.slice(1).map(m => m.transferId)).size, 1);
});

test("a prolonged host outage keeps the marker until an alarm or a worker restart confirms completion", async () => {
  for (const restart of [true, false]) {
    let offline = true;
    const view = await browser({ reply: m => m.action === "file-status" && offline && { ok: false } });
    await view.start();
    assert.deepEqual(view.actions, ["pause"]);
    const record = JSON.parse(JSON.stringify(view.store));
    assert.equal(record["handoff:20"].checking, true);
    assert.doesNotMatch(JSON.stringify(record), /https|ephemeral|Edge|EXE/);
    offline = false;
    const restored = restart ? await browser({ initial: record, change: { paused: true } }) : view;
    if (!restart) restored.env.chrome.alarms.onAlarm.send({ name: "update" });
    await setImmediate();
    assert.equal(restored.sent.at(-1).transferId, view.sent[1].transferId);
    assert.equal(restored.sent.at(-1).action, "file-status");
    assert.deepEqual(restored.actions, restart ? ["cancel"] : ["pause", "cancel"]);
    assert.deepEqual(restored.store, {});
  }
});

test("desktop failure, deliberate cancellation and manual Edge resume are distinguished", async () => {
  for (const finish of ["failed", "missing", "canceled"]) {
    const view = await browser({ finish });
    await view.start();
    assert.deepEqual(view.actions, ["pause", finish === "canceled" ? "cancel" : "resume"]);
  }
  const view = await browser({ during(item) { item.paused = false; } });
  await view.start();
  assert.equal(view.sent.at(-1).action, "file-abort");
  assert.deepEqual(view.actions, ["pause"]);
});

test("desktop crash recovery requires its explicit request and a matching safe Edge record", async () => {
  const job = { id: sample.id, startTime: sample.startTime, transferId: crypto.randomUUID() };
  for (const change of [{}, { danger: "dangerous" }, { startTime: "other" }, { incognito: true }, { byExtensionId: "other" }]) {
    let sent = false;
    const restored = await browser({ initial: { "handoff:20": job }, change: { paused: true, ...change },
      finish: m => {
        if (m.action === "file-restore") { sent = true; return "running"; }
        return sent ? "completed" : "restore";
      } });
    if (Object.keys(change).length) {
      assert.deepEqual(restored.sent.map(m => m.action), ["file-status"]);
      assert.deepEqual(restored.actions, []);
    } else {
      assert.deepEqual(restored.sent.map(m => m.action), ["file-status", "file-restore", "file-status"]);
      assert.ok(restored.sent.every(m => m.transferId === job.transferId));
      assert.equal(restored.sent[1].url, sample.finalUrl);
      assert.deepEqual(restored.actions, ["cancel"]);
    }
  }
});

test("lost acknowledgement and a worker restart reconcile the same task without resubmission", async () => {
  const view = await browser({ lost: true });
  await view.start();
  assert.deepEqual(view.sent.map(m => m.action), ["file-rules", "file", "file-status"]);
  const initial = JSON.parse(view.records[0]);
  const restored = await browser({ initial, change: { paused: true }, finish: "missing" });
  assert.deepEqual(restored.actions, ["resume"]);
  assert.equal(restored.sent[0].action, "file-status");
  assert.deepEqual(restored.store, {});
  const replaced = await browser({ initial, change: { startTime: "new", paused: true } });
  assert.deepEqual(replaced.actions, []);
});

test("Edge interruption cannot cancel an independent desktop transfer, but a security block must stop it", async () => {
  for (const during of [
    item => { item.state = "interrupted"; item.error = "NETWORK_TIMEOUT"; item.paused = false; },
    item => { item.startTime = "new"; }
  ]) {
    const view = await browser({ during });
    await view.start();
    assert.equal(view.sent.at(-1).action, "file-status");
    assert.deepEqual(view.actions, ["pause"]);
  }
  const failed = await browser({ finish: "failed", during(item) {
    Object.assign(item, { state: "interrupted", canResume: true, error: "NETWORK_FAILED", paused: false });
  } });
  await failed.start();
  assert.deepEqual(failed.actions, ["pause", "resume"]);
  const blocked = await browser({ during(item) { item.state = "interrupted"; item.error = "FILE_BLOCKED"; } });
  await blocked.start();
  assert.equal(blocked.sent.at(-1).action, "file-abort");
  assert.deepEqual(blocked.actions, ["pause"]);
});

const official = "https://www.marvelousdesigner.com/products/download";
const name = "MarvelousDesigner_Personal_2026_2_171_Installer.exe";
const label = "Download 2026.2.171.62392 for Windows";
const original = "https://installer.marvelousdesigner.com/" + name;
const ticket = { filename: name, referrer: official, url: original, finalUrl: original + "?first" };
const sender = { id: "extension", tab: { id: 3 }, frameId: 0, documentId: "approved-document", url: official };
const source = { action: "installer-source", key: "same-click", label };

test("only a trusted click on the exact Windows button authorizes the same document to renew", () => {
  const listeners = [], sent = [];
  const onMessage = signal();
  const window = {}; window.top = window;
  const env = { location: { href: official }, window, crypto, URL,
    document: { addEventListener(type, fn) { if (type === "click") listeners.push(fn); } },
    chrome: { runtime: { id: "extension", onMessage, sendMessage: async msg => sent.push(msg) } } };
  vm.runInNewContext(targets, env);
  vm.runInNewContext(script, env);
  let clicks = 0;
  const button = { localName: "button", getAttribute: () => label, isConnected: true, click() { clicks++; } };
  const event = { isTrusted: false, composedPath: () => [button] };
  for (const fn of listeners) fn(event);
  assert.equal(sent.length, 0);
  for (const fn of listeners) fn({ ...event, isTrusted: true });
  assert.equal(sent.length, 1);
  for (const fn of listeners) fn({ ...event, isTrusted: true });
  assert.equal(sent[0].key, sent[1].key);
  const message = { action: "installer-refresh", key: sent[0].key };
  onMessage.send({ ...message, key: "stale" }, sender, () => {});
  onMessage.send(message, sender, () => {});
  button.isConnected = false;
  onMessage.send(message, sender, () => {});
  assert.equal(clicks, 1);
});

test("recovery uses only the one visible personal Windows installer of the authorized build", () => {
  const window = {}; window.top = window;
  const onMessage = signal();
  let visible = true, edition = "Individual License Installer", clicks = 0;
  const button = { isConnected: true, getAttribute: () => label, checkVisibility: () => visible,
    closest: () => ({ parentElement: { closest: () => ({ querySelector: () => ({ textContent: edition }) }) } }),
    click() { clicks++; } };
  const buttons = [button];
  const env = { location: { href: official }, window, crypto, URL,
    document: { addEventListener() {}, querySelectorAll: () => buttons },
    chrome: { runtime: { id: "extension", onMessage, sendMessage: async () => {} } } };
  vm.runInNewContext(targets, env);
  vm.runInNewContext(script, env);
  const bind = requested => {
    let result;
    onMessage.send({ action: "installer-rebind", label: requested }, sender, value => { result = value; });
    return result;
  };
  assert.equal(bind(label.replace("171", "153")), null);
  visible = false; assert.equal(bind(label), null);
  visible = true; buttons.push(button); assert.equal(bind(label), null); buttons.pop();
  edition = "Organization License Installer"; assert.equal(bind(label), null);
  edition = "Individual License Installer";
  const key = bind(label);
  assert.ok(key);
  assert.equal(clicks, 0);
  onMessage.send({ action: "installer-refresh", key }, sender, () => {});
  edition = "Organization License Installer";
  onMessage.send({ action: "installer-refresh", key }, sender, () => {});
  assert.equal(clicks, 1);
});

test("worker and cold Edge restarts preserve the transfer and allow the approved installer to renew", async () => {
  const first = await browser({ change: ticket });
  first.env.chrome.runtime.onMessage.send({ ...source, individual: true }, sender);
  await first.start();
  const initial = JSON.parse(first.records.at(-1));
  assert.equal(initial["handoff:20"].build, "2026.2.171.62392");
  assert.doesNotMatch(JSON.stringify(initial), /https|first|Installer|same-click|approved-document/);
  for (const cold of [false, true]) {
    const calls = [];
    const restored = await browser({ initial, change: { ...ticket, state: "interrupted", error: "USER_CANCELED" },
      finish: m => m.action === "file-status" ? "renew" : "completed",
      beforeRecovery(chrome, downloads) {
        const binding = { tab: 3, documentId: sender.documentId, key: source.key };
        chrome.storage.session = { get: async key => cold ? {} : { [key]: { binding } },
          set: async () => {}, remove: async () => {} };
        if (cold) chrome.runtime.onMessage.send({ action: "installer-page" }, { ...sender, documentId: "restored" });
        chrome.tabs = { async sendMessage(tab, request, options) {
          calls.push(request.action);
          assert.equal(options.documentId, cold ? "restored" : sender.documentId);
          if (request.action === "installer-rebind") {
            assert.equal(request.label, label);
            return "new-binding";
          }
          assert.equal(request.key, cold ? "new-binding" : source.key);
          downloads.onCreated.send({ ...sample, ...ticket, id: 21, finalUrl: original + "?fresh" });
          return true;
        } };
      }
    });
    assert.deepEqual(calls, cold ? ["installer-rebind", "installer-refresh"] : ["installer-refresh"]);
    assert.deepEqual(restored.actions, ["renewal"]);
    assert.deepEqual(restored.sent.map(m => m.action).filter(a => a !== "file-rules"), ["file-status", "file-renew"]);
    assert.equal(restored.sent.at(-1).transferId, first.sent[1].transferId);
    assert.equal(restored.sent.at(-1).url, original + "?fresh");
    assert.deepEqual(restored.store, {});
  }
});

test("a renewed server URL is returned on the existing transfer, never a second queue entry", async () => {
  const view = await browser({ change: ticket, finish: m => m.action === "file-status" ? "renew" : "completed" });
  const { chrome } = view.env;
  chrome.runtime.onMessage.send(source, sender);
  chrome.tabs = { async sendMessage(tab, message, opts) {
    assert.equal(opts.documentId, sender.documentId);
    assert.equal(tab, sender.tab.id);
    assert.equal(message.key, source.key);
    view.downloads.onCreated.send({ ...sample, ...ticket, id: 21, filename: name.replace(".exe", " (1).exe"),
      finalUrl: original + "?fresh" });
    return true;
  } };
  await view.start();
  assert.deepEqual(view.actions, ["pause", "renewal", "cancel"]);
  const [start, renewal] = view.sent.filter(m => ["file", "file-renew"].includes(m.action));
  assert.equal(start.canRenew, true);
  assert.equal(start.transferId, renewal.transferId);
  assert.equal(renewal.url, original + "?fresh");
  assert.ok(view.records.every(record => !/https|first|fresh|Installer|same-click/.test(record)));
});

test("a different edition, untrusted origin, subframe or missing signed URL never contacts a page", async () => {
  for (const [from, change] of [[{ ...sender, url: "https://example.org" }, ticket],
    [{ ...sender, frameId: 1 }, ticket], [sender, { ...ticket, filename: "other.exe" }],
    [sender, { ...ticket, finalUrl: original }], [sender, { ...ticket, finalUrl: sample.finalUrl }]]) {
    const view = await browser({ change });
    view.env.chrome.runtime.onMessage.send(source, from);
    await view.start();
    assert.ok(!view.sent.find(m => m.action === "file").canRenew);
  }
});

test("repeated renewals stay in a single transfer and stop if the page goes away", async () => {
  let attempts = 0;
  const view = await browser({ change: ticket, finish(request) {
    if (request.action === "file-status") return "renew";
    if (request.action !== "file-renew") throw new Error("unexpected command");
    return request.url ? "running" : "failed";
  } });
  const { chrome } = view.env;
  chrome.runtime.onMessage.send(source, sender);
  chrome.tabs = { async sendMessage() {
    if (++attempts > 2) throw new Error("original document closed");
    view.downloads.onCreated.send({ ...sample, ...ticket, id: 20 + attempts,
      finalUrl: original + "?next" + attempts });
    return true;
  } };
  await view.start();
  assert.deepEqual(view.actions, ["pause", "renewal", "renewal", "resume"]);
  const requests = view.sent.filter(m => m.transferId);
  assert.equal(new Set(requests.map(m => m.transferId)).size, 1);
  assert.equal(requests.filter(m => m.action === "file").length, 1);
  assert.deepEqual(requests.filter(m => m.action === "file-renew").map(m => m.url),
    [original + "?next1", original + "?next2", undefined]);
  assert.deepEqual(view.store, {});
});

test("a replacement button needs a new click in the same document and keeps the next renewal bound", async () => {
  let n = 0;
  const view = await browser({ change: ticket, finish(m) {
    return m.action === "file-status" ? (n < 2 ? "renew" : "completed") : "running";
  } });
  const { chrome } = view.env;
  const keys = [];
  chrome.runtime.onMessage.send(source, sender);
  chrome.tabs = { async sendMessage(tab, message) {
    keys.push(message.key);
    if (++n === 1) {
      chrome.runtime.onMessage.send({ ...source, key: "new-click" }, sender);
      chrome.runtime.onMessage.send({ ...source, key: "unrelated" }, { ...sender, documentId: "different" });
    }
    view.downloads.onCreated.send({ ...sample, ...ticket, id: 20 + n, finalUrl: original + "?next" + n });
    return n !== 1;
  } };
  await view.start();
  assert.deepEqual(keys, [source.key, "new-click"]);
  assert.deepEqual(view.actions, ["pause", "renewal", "renewal", "cancel"]);
});

test("turning off EXE capture stops an outstanding renewal before it can click anything", async () => {
  const rules = { ...defaults };
  const view = await browser({ change: ticket, rules, during() { rules.extensions = "pdf"; },
    finish: m => m.action === "file-status" ? "renew" : "failed" });
  let contacted = false;
  view.env.chrome.runtime.onMessage.send(source, sender);
  view.env.chrome.tabs = { async sendMessage() { contacted = true; return false; } };
  await view.start();
  assert.equal(contacted, false);
  assert.deepEqual(view.actions, ["pause", "resume"]);
  assert.equal(view.sent.at(-1).url, undefined);
});
