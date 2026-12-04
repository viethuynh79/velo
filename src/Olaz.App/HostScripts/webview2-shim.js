// Olaz Windows 11 host shim — adapts WebView2 (`window.chrome.webview`) to the
// `window.webkit.messageHandlers.{zbridge,znet,zstate,zlog}` contract used by all
// 20 Olaz HostScripts, captures console/errors, and provides disk-file injection for
// hidden <input type="file"> uploads without opening Chromium's file dialog.
(() => {
  'use strict';
  if (window.__olazWebView2Shim) return;
  window.__olazWebView2Shim = true;

  const wv = window.chrome && window.chrome.webview;
  const pending = new Map();
  let nextReqId = 1;

  if (wv && typeof wv.addEventListener === 'function') {
    wv.addEventListener('message', (ev) => {
      const msg = ev && ev.data;
      if (!msg || typeof msg !== 'object') return;
      if (msg.kind === 'reply' && msg.reqId != null) {
        const slot = pending.get(msg.reqId);
        if (!slot) return;
        pending.delete(msg.reqId);
        if (msg.error != null) slot.reject(new Error(String(msg.error)));
        else slot.resolve(msg.value);
      }
    });
  }

  const requestHandler = (handler) => ({
    postMessage(payload) {
      return new Promise((resolve, reject) => {
        if (!wv) { reject(new Error('WebView2 host unavailable')); return; }
        const reqId = nextReqId++;
        pending.set(reqId, { resolve, reject });
        try {
          wv.postMessage({ handler, reqId, payload });
        } catch (e) {
          pending.delete(reqId);
          reject(e);
        }
      });
    }
  });

  const fireAndForgetHandler = (handler) => ({
    postMessage(payload) {
      if (!wv) return;
      try { wv.postMessage({ handler, payload }); } catch {}
    }
  });

  window.webkit = window.webkit || {};
  window.webkit.messageHandlers = Object.assign(window.webkit.messageHandlers || {}, {
    zbridge: requestHandler('zbridge'),
    znet: requestHandler('znet'),
    zstate: fireAndForgetHandler('zstate'),
    zlog: fireAndForgetHandler('zlog'),
  });

  // Console & uncaught error forwarding (mirrors OfficialClientHost.swift ConsoleHandler)
  const postLog = (lvl, args) => {
    try {
      const line = lvl + ' ' + args.map((x) => {
        try {
          if (typeof x === 'string') return x;
          if (x instanceof Error) return x.message + ' | ' + (x.stack || '').split('\n').slice(0, 3).join(' < ');
          return JSON.stringify(x);
        } catch { return String(x); }
      }).join(' ').slice(0, 1200);
      window.webkit.messageHandlers.zlog.postMessage(line);
    } catch {}
  };
  for (const lvl of ['log', 'warn', 'error', 'info']) {
    const orig = console[lvl];
    console[lvl] = (...a) => { postLog('[' + lvl + ']', a); return orig.apply(console, a); };
  }
  window.addEventListener('error', (e) => postLog('[uncaught]', [e.message + ' @ ' + e.filename + ':' + e.lineno + ':' + e.colno]));
  window.addEventListener('unhandledrejection', (e) => postLog('[unhandled]', [e.reason instanceof Error ? e.reason : String(e.reason)]));

  // Intercept hidden <input type="file"> clicks when the native Windows picker staged files.
  // Each staged entry: { name, type, token } served from zalo-app://local/__olaz/picked-file/<token>.
  window.__olazPendingFiles = null;
  const origClick = HTMLInputElement.prototype.click;
  HTMLInputElement.prototype.click = function () {
    if (this.type === 'file' && Array.isArray(window.__olazPendingFiles) && window.__olazPendingFiles.length > 0) {
      const staged = window.__olazPendingFiles;
      window.__olazPendingFiles = null;
      const input = this;
      (async () => {
        try {
          const dt = new DataTransfer();
          const list = input.multiple ? staged : staged.slice(0, 1);
          for (const item of list) {
            const resp = await (window.__zaloNativeFetch || window.fetch)('/__olaz/picked-file/' + encodeURIComponent(item.token));
            const blob = await resp.blob();
            dt.items.add(new File([blob], item.name, { type: item.type || blob.type || 'application/octet-stream', lastModified: item.lastModified || Date.now() }));
          }
          Object.defineProperty(input, 'files', { value: dt.files, configurable: true });
          input.dispatchEvent(new Event('change', { bubbles: true }));
        } catch (e) {
          postLog('[file-pick-error]', [e]);
        }
      })();
      return;
    }
    return origClick.apply(this, arguments);
  };
})();
