import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import { cp, mkdtemp, readFile, rename, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import path from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";
import { gzipSync } from "node:zlib";

// Usage: node tests/browser-smoke.mjs [--hover-only | --zhihu-pin | --reload | --file-handoff | loopback fixture URL] [browser executable] [--audio]
const audio = process.argv.includes("--audio");
const [address, browserPath] = process.argv.slice(2).filter(arg => arg !== "--audio");
const reloadCheck = address === "--reload";
const pinCheck = address === "--zhihu-pin";
const fileCheck = address === "--file-handoff";
const pin = "https://www.zhihu.com/pin/2088240063423460530";
const hoverOnly = address === "--hover-only" || reloadCheck || pinCheck || fileCheck;
const fileBytes = fileCheck && gzipSync(Buffer.alloc(1024 * 1024, 65), { level: 0 });
let segments = 0;
if (fileCheck) {
  assert.ok(process.env.SAVEPOP_DATA_DIR && process.env.SAVEPOP_DOWNLOADS_DIR,
    "Run only with an isolated test desktop and a registered test host");
  const settings = JSON.parse(await readFile(path.join(process.env.SAVEPOP_DATA_DIR, "settings.json"), "utf8"));
  assert.deepEqual(settings.fileCapture, { enabled: true, extensions: "gz", sites: "127.0.0.1" });
}
if (audio) assert.ok(address && !hoverOnly && process.env.SAVEPOP_DATA_DIR && process.env.SAVEPOP_DOWNLOADS_DIR,
  "Run the popup check with an isolated test desktop, profile and local fixture");
const server = hoverOnly && createServer((request, response) => {
  if (fileCheck && /^\/(direct\.gz|edge\.bin|fallback\.gz)$/.test(request.url)) {
    const isEdge = (request.headers["user-agent"] || "").includes("Chrome/");
    if (!isEdge && request.url === "/fallback.gz") return response.writeHead(403).end();
    const range = /^bytes=(\d+)-(\d+)$/.exec(request.headers.range);
    const from = range ? Number(range[1]) : 0, to = range ? Number(range[2]) : fileBytes.length - 1;
    if (range && !isEdge && to > 0) segments++;
    response.writeHead(range ? 206 : 200, {
      "Content-Type": "application/octet-stream", "Content-Length": to - from + 1, ETag: '"fixture"',
      "Content-Disposition": "attachment; filename=" + request.url.slice(1), "Accept-Ranges": "bytes",
      ...(range ? { "Content-Range": "bytes " + from + "-" + to + "/" + fileBytes.length } : {})
    });
    if (!isEdge) return response.end(fileBytes.subarray(from, to + 1));
    let offset = from;
    const timer = setInterval(() => {
      const next = Math.min(to + 1, offset + 32768);
      response.write(fileBytes.subarray(offset, next));
      offset = next;
      if (offset > to) { clearInterval(timer); response.end(); }
    }, 70);
    response.on("close", () => clearInterval(timer));
    return;
  }
  response.writeHead(200, { "Content-Type": "text/html; charset=utf-8" });
  if (fileCheck) return response.end('<!doctype html><style>body{margin:64px;min-height:1500px}a{padding:10px}video{display:block}</style>' +
    '<a href="/direct.gz">GZ</a><a href="/edge.bin">BIN</a><a href="/fallback.gz">Fallback</a>' +
    '<video width="480" height="270"></video>');
  if (pinCheck) return response.end(`<!doctype html><title>Pin fixture</title>
    <style>body{margin:64px;min-height:1500px} video{display:block;background:#37314b}
    .PinItem,.player{position:relative;width:480px}.controls,.poster{position:absolute;inset:0}
    .toolbar{position:absolute;top:232px;width:480px;height:38px}</style>
    <div class="PinItem"><div class="player"><div><video width="480" height="270"></video></div>
    <div class="controls"><div class="poster"></div></div></div>
    <a href="${pin}">Pin</a><div class="toolbar"></div></div>`);
  response.end(`<!doctype html><style>body{margin:64px;min-height:1500px}
    video{background:#37314b;display:block}</style><video width="480" height="270"></video>`);
});
if (server) await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
const fixture = server ? new URL(`http://127.0.0.1:${server.address().port}/fixture.html`)
  : new URL(address || "http://127.0.0.1:8769/fixture.html");
assert.equal(fixture.protocol, "http:");
assert.equal(fixture.hostname, "127.0.0.1", "Use only a local, synthetic video fixture");

const executable = browserPath || path.join(
  process.env["ProgramFiles(x86)"] || "C:/Program Files (x86)",
  "Microsoft/Edge/Application/msedge.exe"
);
const sourceExtension = fileURLToPath(new URL("../extension", import.meta.url));
const temp = path.resolve(tmpdir());
const profile = await mkdtemp(path.join(temp, "savepop-browser-test-"));
const extension = reloadCheck || pinCheck || fileCheck ? path.join(profile, "test-extension") : sourceExtension;
if (extension !== sourceExtension) {
  await cp(sourceExtension, extension, { recursive: true });
}
if (fileCheck) {
  // Only the throwaway profile gets pre-authorized. The working extension and
  // an interactive Edge profile never have their permissions changed by a test.
  const file = path.join(extension, "manifest.json");
  const manifest = JSON.parse(await readFile(file, "utf8"));
  manifest.permissions.push(...manifest.optional_permissions);
  delete manifest.optional_permissions;
  await writeFile(file, JSON.stringify(manifest));
}
if (pinCheck) {
  // Only the temporary test copy receives the synthetic page URL. Run the actual
  // content script and capture its message locally instead of calling a user's host.
  const file = path.join(extension, "floating.js");
  const script = await readFile(file, "utf8");
  await writeFile(file, `((location) => {\n${script}\n})(new URL("${pin}?page=video_pin&scene=share"));`);
  await writeFile(path.join(extension, "background.js"), `
    chrome.runtime.onMessage.addListener((m, sender, reply) => {
      reply({ ok: m.action === "download" && m.url === "${pin}" && m.title === "Pin fixture" });
    });`);
}
if (reloadCheck) {
  const file = path.join(extension, "floating.js");
  const script = await readFile(file, "utf8");
  await writeFile(file, script.replace('panel.dataset.savepopFloating = "";',
    'panel.dataset.savepopFloating = chrome.runtime.getManifest().version;'));
}
const browser = spawn(executable, [
  // Keep the headless process attached so cleanup also works when Edge has a launcher.
  ...(path.basename(executable).toLowerCase() === "msedge.exe" ? ["--edge-skip-compat-layer-relaunch"] : []),
  "--headless=new",
  "--disable-gpu",
  "--no-first-run",
  "--no-default-browser-check",
  "--window-size=1380,960",
  "--disable-background-networking",
  "--remote-debugging-port=0",
  `--user-data-dir=${profile}`,
  `--disable-extensions-except=${extension}`,
  `--load-extension=${extension}`,
  fixture.href
], { windowsHide: true, stdio: ["ignore", "ignore", "pipe"] });

let browserError = "";
let browserLaunchError;
browser.stderr.setEncoding("utf8");
browser.stderr.on("data", text => { browserError = (browserError + text).slice(-1600); });
browser.on("error", error => { browserLaunchError = error; });

async function waitFor(check, description, timeout = 10000) {
  const deadline = Date.now() + timeout;
  while (Date.now() < deadline) {
    if (browserLaunchError) throw browserLaunchError;
    if (browser.exitCode !== null) throw new Error(`Browser stopped with exit code ${browser.exitCode}\n${browserError}`);
    const value = await check();
    if (value) return value;
    await delay(100);
  }
  throw new Error(`Timed out waiting for ${description}`);
}

async function connect(endpoint) {
  const socket = new WebSocket(endpoint);
  await new Promise((resolve, reject) => {
    socket.addEventListener("open", resolve, { once: true });
    socket.addEventListener("error", () => reject(new Error("Cannot connect to the isolated browser")), { once: true });
  });

  let serial = 0;
  const requests = new Map();
  socket.addEventListener("message", event => {
    const packet = JSON.parse(String(event.data));
    const request = requests.get(packet.id);
    if (!request) return;
    requests.delete(packet.id);
    clearTimeout(request.timer);
    if (packet.error) request.reject(new Error(packet.error.message));
    else request.resolve(packet.result);
  });
  socket.addEventListener("close", () => {
    for (const request of requests.values()) {
      clearTimeout(request.timer);
      request.reject(new Error("Isolated browser disconnected"));
    }
    requests.clear();
  });

  return {
    close: () => socket.close(),
    send(method, params = {}) {
      return new Promise((resolve, reject) => {
        const id = ++serial;
        const timer = setTimeout(() => {
          requests.delete(id);
          reject(new Error(`Browser command timed out: ${method}`));
        }, 5000);
        requests.set(id, { timer, resolve, reject });
        socket.send(JSON.stringify({ id, method, params }));
      });
    }
  };
}

async function extensionTarget(targets, popup = false) {
  const manifest = JSON.parse(await readFile(path.join(extension, "manifest.json"), "utf8"));
  const id = createHash("sha256").update(Buffer.from(manifest.key, "base64")).digest("hex").slice(0, 32)
    .replace(/./g, digit => String.fromCharCode(97 + parseInt(digit, 16)));
  const url = name => `chrome-extension://${id}/${name}`;
  const name = popup ? manifest.action.default_popup : manifest.background.service_worker;
  const target = await waitFor(async () => (await targets()).find(tab => tab.url === url(name)), name);
  return connect(target.webSocketDebuggerUrl);
}

async function openPopup(targets) {
  const worker = await extensionTarget(targets);
  try {
    const opened = await worker.send("Runtime.evaluate", {
      expression: "chrome.action.openPopup()", awaitPromise: true, userGesture: true
    });
    assert.ok(!opened.exceptionDetails, "open the real toolbar popup");
  } finally {
    worker.close();
  }
  return extensionTarget(targets, true);
}

async function toggleSite(targets, hide) {
  const panel = await openPopup(targets);
  try {
    const read = async () => (await panel.send("Runtime.evaluate", { returnByValue: true, expression: `(() => {
      const input = document.getElementById("hideFloating");
      if (!input || input.disabled || !input.offsetWidth) return null;
      const box = input.getBoundingClientRect();
      return { checked: input.checked, host: document.getElementById("siteHost").textContent,
        x: box.left + box.width / 2, y: box.top + box.height / 2 };
    })()` })).result.value;
    const { checked, host, x, y } = await waitFor(read, "site switch");
    assert.equal(host, fixture.hostname);
    assert.equal(checked, !hide);
    for (const type of ["mousePressed", "mouseReleased"])
      await panel.send("Input.dispatchMouseEvent", { type, x, y, button: "left", clickCount: 1 });
    await waitFor(async () => (await read())?.checked === hide, "saved site switch");
    // Give the inspector time to receive the result before the popup drops the socket.
    await panel.send("Runtime.evaluate", { expression: "setTimeout(() => window.close(), 100)" });
  } finally {
    panel.close();
  }
}

async function checkAudioPopup(targets) {
  const panel = await openPopup(targets);
  try {
    for (const format of ["mp3", "m4a", "original"]) {
      const read = async () => {
        const state = await panel.send("Runtime.evaluate", { returnByValue: true, expression: `(() => {
          const button = document.querySelector('[data-format="${format}"]');
          const status = document.getElementById("connection");
          if (!button || !status) return null;
          const box = button.getBoundingClientRect();
          return { ready: !button.disabled && box.width > 0, status: status.dataset.state,
            detail: status.textContent, video: !document.getElementById("download").disabled,
            done: button.disabled && !button.hasAttribute("aria-busy"),
            x: box.left + box.width / 2, y: box.top + box.height / 2 };
        })()` });
        return state.result.value;
      };
      const { x, y } = await waitFor(async () => {
        const result = await read();
        return result?.ready && result;
      }, format + " button");
      for (const type of ["mousePressed", "mouseReleased"])
        await panel.send("Input.dispatchMouseEvent", { type, x, y, button: "left", clickCount: 1 });
      const reply = await waitFor(async () => {
        const state = await read();
        return (state?.done || state?.status === "error") && state;
      }, format + " acknowledgement", 15000);
      assert.equal(reply.status, "ready", reply.detail);
      assert.equal(reply.video, true, "audio must leave the normal video action available");
      console.log(`Popup acknowledged ${format}.`);
    }
  } finally {
    panel.close();
  }
}

let cdp;
try {
  const port = await waitFor(async () => {
    const data = await readFile(path.join(profile, "DevToolsActivePort"), "utf8").catch(() => "");
    return parseInt(data, 10);
  }, "the DevTools endpoint");
  const targets = async () => (await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(1000) })).json();
  const target = await waitFor(async () => {
    try {
      const tabs = await targets();
      return tabs.find(tab => tab.type === "page" && tab.url === fixture.href);
    } catch {
      return null;
    }
  }, "the local fixture tab");
  cdp = await connect(target.webSocketDebuggerUrl);

  async function evaluate(expression) {
    const response = await cdp.send("Runtime.evaluate", { expression, returnByValue: true });
    if (response.exceptionDetails) throw new Error(response.exceptionDetails.text);
    return response.result.value;
  }

  await waitFor(() => evaluate('Boolean(document.querySelector("[data-savepop-floating]"))'), "the extension content script");
  if (fileCheck) {
    const edgeFolder = path.join(profile, "downloads");
    await cdp.send("Browser.setDownloadBehavior", { behavior: "allow", downloadPath: edgeFolder });
    // A brand new unpacked profile can inject the content script before
    // registering its download listeners. Do not click before installation.
    const background = await extensionTarget(targets);
    try {
      await waitFor(async () => (await background.send("Runtime.evaluate", {
        expression: "chrome.downloads?.onCreated.hasListeners() && chrome.downloads?.onChanged.hasListeners()",
        returnByValue: true
      })).result.value, "Edge download listeners to be installed");
    } finally {
      background.close();
    }
    const history = async () => JSON.parse(await readFile(path.join(process.env.SAVEPOP_DATA_DIR, "downloads.json"),
      "utf8").catch(() => "[]"));
    const click = async index => {
      const point = await evaluate('(() => {const link=document.links[' + index + '],r=link.getBoundingClientRect();' +
        'const x=r.x+r.width/2,y=r.y+r.height/2;return document.elementFromPoint(x,y)===link && {x,y};})()');
      assert.ok(point, "fixture download link must be visible and clickable");
      for (const type of ["mouseMoved", "mousePressed", "mouseReleased"])
        await cdp.send("Input.dispatchMouseEvent", { type, ...point, button: "left", clickCount: 1 });
    };
    const found = async (folder, name) => (await readFile(path.join(folder, name)).catch(() => null))?.equals(fileBytes);
    await click(0);
    await waitFor(() => found(process.env.SAVEPOP_DOWNLOADS_DIR, "direct.gz"), "SavePop handoff with identical GZ bytes");
    assert.ok(segments > 1, "SavePop used multiple GET ranges");
    // Publication precedes the extension's next status poll. Wait for Edge's
    // own terminal event before starting a second, unrelated download.
    const worker = await extensionTarget(targets);
    try {
      const downloads = async () => (await worker.send("Runtime.evaluate", {
        expression: "chrome.downloads.search({}).then(items => items.map(i => ({" +
          "name:new URL(i.url).pathname,state:i.state,error:i.error,danger:i.danger})))",
        awaitPromise: true, returnByValue: true
      })).result.value;
      try {
        await waitFor(async () => (await downloads()).some(item => item.name === "/direct.gz" &&
          item.state === "interrupted" && item.error === "USER_CANCELED"), "original Edge transfer canceled");
        await click(1);
        await waitFor(async () => (await downloads()).some(item => item.name === "/edge.bin" &&
          item.state === "complete") && await found(edgeFolder, "edge.bin"), "unselected format saved by Edge");
      } catch (error) {
        console.error("Isolated browser downloads", await downloads());
        throw error;
      }
    } finally {
      worker.close();
    }
    assert.ok(!await found(edgeFolder, "direct.gz"), "Edge did not publish a duplicate");
    assert.ok(!(await history()).some(row => row.title === "edge.bin"), "no unselected entry in SavePop");
    await click(2);
    await waitFor(() => found(edgeFolder, "fallback.gz"), "Edge resumed the original after a desktop 403");
    assert.ok((await history()).some(row => row.title === "fallback.gz" && row.status === 4), "desktop actually attempted fallback");
    assert.ok(!await found(process.env.SAVEPOP_DOWNLOADS_DIR, "fallback.gz"));
    console.log("Edge handoff to native host, identical bytes, unselected type, no duplicate, and 403 recovery passed.");
  }
  await cdp.send("Emulation.setEmulatedMedia", { features: [
    { name: "prefers-reduced-motion", value: "no-preference" }
  ] });
  const player = await waitFor(() => evaluate(`(() => {
    const box = document.querySelector("video")?.getBoundingClientRect();
    return box?.width > 150 && box.height > 84 ? { x: box.left + 24, y: box.top + 36 } : null;
  })()`), "a visible video in the fixture");
  const readButton = `(() => {
    const panel = document.querySelector("[data-savepop-floating]");
    const button = panel.shadowRoot.querySelector("button");
    const rail = getComputedStyle(button.parentElement, "::before");
    const box = panel.getBoundingClientRect();
    return { visible: panel.style.visibility === "visible", x: box.left + box.width / 2,
      y: box.top + box.height / 2, state: button.dataset.state || "", detail: button.title,
      glow: rail.backgroundColor, rail: parseFloat(rail.width),
      glass: getComputedStyle(button).backdropFilter, spacing: getComputedStyle(button).letterSpacing };
  })()`;
  const move = (x, y) => cdp.send("Input.dispatchMouseEvent", { type: "mouseMoved", x, y });
  const hidden = () => waitFor(async () => !(await evaluate(readButton)).visible, "the button to hide");
  assert.equal((await evaluate(readButton)).visible, false, "hidden before the first hover");
  await move(player.x, player.y);
  const button = await waitFor(async () => {
    const value = await evaluate(readButton);
    return value.visible && value;
  }, "the floating download button");
  assert.equal(button.glow, "rgb(255, 31, 113)", "pink light behind the glass");
  assert.equal(button.glass, "blur(15px)");

  const { x, y } = button;
  await move(x, y);
  const hover = await waitFor(async () => {
    const value = await evaluate(readButton);
    return value.visible && value.rail > button.rail && value.spacing === "3px" && value;
  }, "the neon hover animation");
  assert.equal(hover.x, x, "hover does not move the button");
  assert.equal(hover.y, y, "hover does not move the button");

  await evaluate('document.querySelector("[data-savepop-floating]").shadowRoot.querySelector("button").click()');
  assert.equal((await evaluate(readButton)).state, "", "untrusted click ignored");

  if (hoverOnly) {
    if (pinCheck) {
      assert.equal(await evaluate('document.querySelector("video").paused'), true);
      for (const type of ["mousePressed", "mouseReleased"])
        await cdp.send("Input.dispatchMouseEvent", { type, x, y, button: "left", clickCount: 1 });
      await waitFor(async () => (await evaluate(readButton)).state === "success", "canonical pin message");
      await move(player.x, player.y + 210);
      await hidden();
      console.log("Zhihu nested controls, hover-to-click, canonical pin message and overlapping toolbar passed.");
    }
    if (address === "--hover-only") {
      await toggleSite(targets, true);
      await hidden();
      for (const reload of [false, true]) {
        if (reload) {
          await evaluate("window.beforeSiteReload = true");
          await cdp.send("Page.reload");
          await waitFor(() => evaluate('!window.beforeSiteReload && !!document.querySelector("[data-savepop-floating]")'),
            "a fresh page with the content script");
        }
        await move(16, 16);
        await move(player.x, player.y);
        await delay(350);
        assert.equal((await evaluate(readButton)).visible, false, "blocked site stays hidden on hover");
      }
      await toggleSite(targets, false);
      await move(16, 16);
      await move(player.x, player.y);
      await waitFor(async () => (await evaluate(readButton)).visible, "restore without reloading");
      console.log("Site switch hid the button, survived page reload and restored hover.");
    }
    await move(16, 16);
    await hidden();
    await move(player.x, player.y);
    await waitFor(async () => (await evaluate(readButton)).visible, "hover to restore the button");
    await evaluate("scrollTo(0, 420)");
    await hidden();
    await evaluate("scrollTo(0, 0)");
    await waitFor(async () => (await evaluate(readButton)).visible, "the player to return beneath the pointer");
    await evaluate("document.querySelector('video').remove()");
    await hidden();
    console.log(`Hover, glass animation, exit, scroll and removal passed (${path.basename(executable)}).`);
    if (reloadCheck) {
      const json = path.join(extension, "manifest.json");
      const manifest = JSON.parse(await readFile(json, "utf8"));
      const version = 'document.querySelector("[data-savepop-floating]")?.dataset.savepopFloating';
      assert.equal(await evaluate(version), manifest.version);
      const parts = manifest.version.split(".").map(Number);
      parts[2] = (parts[2] || 0) + 1;
      manifest.version = parts.join(".");
      await writeFile(json + ".new", JSON.stringify(manifest));
      await rename(json + ".new", json);
      // Reload only the synthetic webpage to observe the running script version.
      // The extension must wake itself from an idle service worker and reload.
      await waitFor(async () => {
        await delay(3000);
        await cdp.send("Page.reload");
        await delay(400);
        return (await evaluate(version)) === manifest.version;
      }, "the real Edge alarm and extension self-reload", 95000);
      await move(16, 16);
      await move(player.x, player.y);
      await waitFor(async () => (await evaluate(readButton)).visible, "hover after upgrade");
      console.log("Edge automatically activated " + manifest.version + " and hover still works.");
    }
  } else {
    const click = { x, y, button: "left", clickCount: 1 };
    await cdp.send("Input.dispatchMouseEvent", { type: "mousePressed", ...click });
    await cdp.send("Input.dispatchMouseEvent", { type: "mouseReleased", ...click });
    const result = await waitFor(async () => {
      const value = await evaluate(readButton);
      return ["success", "error"].includes(value.state) && value;
    }, "desktop bridge acknowledgement", 15000);
    assert.equal(result.state, "success", result.detail);
    assert.equal(result.detail, "已交给 SavePop");
    console.log(`Browser extension accepted a real click and received native acknowledgement (${path.basename(executable)}).`);
    if (audio) await checkAudioPopup(targets);
  }
} finally {
  if (server) {
    server.close();
    // A paused download may leave a loopback socket open for an entire idle timeout.
    server.closeAllConnections();
  }
  cdp?.close();
  if (browser.pid && browser.exitCode === null) browser.kill();
  if (path.dirname(profile) === temp && path.basename(profile).startsWith("savepop-browser-test-")) {
    await rm(profile, { recursive: true, force: true, maxRetries: 3, retryDelay: 100 }).catch(() => {});
  }
}
