import { parseStatus } from './policy.mjs';

export function createNativeClient(onVerdict) {
  let active = false;
  let port;
  let timer;
  let deadline = 0;
  let expiresAt = 0;
  let delay = 1000;

  function disconnect() {
    clearTimeout(timer);
    const previous = port;
    port = undefined;
    deadline = 0;
    expiresAt = 0;
    previous?.disconnect();
  }

  function retry() {
    disconnect();
    onVerdict(null);
    if (!active) return;
    timer = setTimeout(connect, delay);
    delay = Math.min(delay * 2, 30_000);
  }

  function poll() {
    if (!port) return;
    const now = Date.now();
    if (expiresAt && now >= expiresAt) onVerdict(null);
    deadline = now + 2500;
    timer = setTimeout(retry, 2500);
    try {
      port.postMessage({ command: 'status' });
    } catch {
      retry();
    }
  }

  function connect() {
    try {
      const current = chrome.runtime.connectNative('local.safenet.browser');
      port = current;
      current.onDisconnect.addListener(() => {
        // Read lastError in Chrome's callback context, including a missing host.
        void chrome.runtime.lastError;
        if (port === current) retry();
      });
      current.onMessage.addListener(message => {
        if (port !== current) return;
        const now = Date.now();
        const verdict = deadline > now && parseStatus(message, now);
        if (!verdict) {
          retry();
          return;
        }
        deadline = 0;
        expiresAt = verdict.expiresAt;
        clearTimeout(timer);
        delay = 1000;
        timer = setTimeout(poll, 4000);
        onVerdict(verdict);
      });
      poll();
    } catch {
      retry();
    }
  }

  return {
    setActive(value) {
      if (value === active) return;
      active = value;
      delay = 1000;
      if (active) connect();
      else {
        disconnect();
        onVerdict(null);
      }
    },
  };
}
