"use strict";

// No code runs on regular watch pages. The extension worker verifies the
// caller's tab, video, frame and per-job marker before opening this channel.
(() => {
  const marker = /^#savepop-([0-9a-f-]{36})$/.exec(location.hash)?.[1];
  if (!marker || top !== self || location.origin !== "https://www.youtube.com" ||
      location.pathname !== "/watch" || chrome.extension?.inIncognitoContext) return;
  const link = chrome.runtime.connect({ name: "savepop-player:" + marker });
  let relay;
  link.onMessage.addListener(plan => {
    if (relay || new URL(location.href).searchParams.get("v") !== plan.id) return;
    const { port1, port2 } = new MessageChannel();
    relay = port1;
    port1.onmessage = ({ data }) => {
      const kind = data?.kind;
      if (kind !== "video" && kind !== "audio") {
        link.postMessage({ kind, seconds: data?.seconds });
        return;
      }
      if (!(data.bytes instanceof ArrayBuffer) || data.bytes.byteLength > 32 * 1024 * 1024) {
        link.postMessage({ kind: "unsupported" });
        return;
      }
      const bytes = new Uint8Array(data.bytes);
      const size = 180 * 1024;
      for (let begin = 0; begin < bytes.length; begin += size) {
        const block = bytes.subarray(begin, begin + size);
        let encoded;
        if (block.toBase64) encoded = block.toBase64();
        else {
          let binary = "";
          for (let i = 0; i < block.length; i += 8192)
            binary += String.fromCharCode(...block.subarray(i, i + 8192));
          encoded = btoa(binary);
        }
        link.postMessage({ kind, data: encoded });
      }
    };
    window.postMessage({ savePopPlayer: marker, plan }, location.origin, [port2]);
  });
  link.onDisconnect.addListener(() => {
    void chrome.runtime.lastError;
    relay?.postMessage("stop");
    relay?.close();
  });
})();
