// Service worker: reads TheDiscDB's HttpOnly session cookie and pushes it to the user's Riparr
// instance. Page JS can't read this cookie (HttpOnly) - the extension can, via chrome.cookies.
// Runs entirely in the browser, so it reaches whatever Riparr URL the browser can (localhost/LAN).

const DISCDB_URL = "https://thediscdb.com/";
const DISCDB_HOST = "thediscdb.com";
const COOKIE_NAME = ".AspNetCore.Identity.Application";
const ENDPOINT_PATH = "/api/contribution/cookie";

// Read the current session cookie value, or null when logged out.
async function readCookie() {
  const cookie = await chrome.cookies.get({ url: DISCDB_URL, name: COOKIE_NAME });
  return cookie?.value ?? null;
}

// Push a cookie value to the configured Riparr endpoint. Returns { ok, message }.
async function pushCookie(value) {
  const { riparrUrl, token } = await chrome.storage.local.get(["riparrUrl", "token"]);
  if (!riparrUrl || !token) {
    return record({ ok: false, message: "Set your Riparr URL and token in the popup first." });
  }
  if (!value) {
    return record({ ok: false, message: "Not logged in to TheDiscDB (no session cookie found)." });
  }

  const url = riparrUrl.replace(/\/+$/, "") + ENDPOINT_PATH;
  try {
    const resp = await fetch(url, {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-Riparr-Token": token },
      body: JSON.stringify({ cookie: value }),
    });
    if (resp.ok) return record({ ok: true, message: "Cookie synced to Riparr." });
    if (resp.status === 403) {
      return record({ ok: false, message: "Riparr rejected the token (403). Check it matches Settings." });
    }
    return record({ ok: false, message: `Riparr returned HTTP ${resp.status}.` });
  } catch (e) {
    return record({ ok: false, message: `Couldn't reach Riparr at ${url}: ${e.message}` });
  }
}

// Persist the last outcome so the popup can display it.
async function record(result) {
  await chrome.storage.local.set({ lastSync: { ...result, at: Date.now() } });
  return result;
}

// Manual "Sync now" from the popup.
chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (msg?.type === "sync") {
    readCookie().then(pushCookie).then(sendResponse);
    return true; // keep the message channel open for the async response
  }
});

// Auto-sync: TheDiscDB renews the session cookie periodically (and on login). Push the fresh value
// as soon as it's set. Login sets several cookies at once, so debounce to a single push.
let debounceTimer = null;
chrome.cookies.onChanged.addListener((changeInfo) => {
  const c = changeInfo.cookie;
  if (c.name !== COOKIE_NAME || !c.domain.includes(DISCDB_HOST) || changeInfo.removed) return;

  clearTimeout(debounceTimer);
  debounceTimer = setTimeout(() => {
    readCookie().then(pushCookie);
  }, 1000);
});
