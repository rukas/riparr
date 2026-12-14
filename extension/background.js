// Service worker. Two jobs:
// 1. TheDiscDB cookie sync: reads TheDiscDB's HttpOnly session cookie and pushes it to the user's Riparr
//    instance. Page JS can't read this cookie (HttpOnly) - the extension can, via chrome.cookies.
// 2. Amazon helper (optional): on an Amazon product page, amazon.js shows a bar that sends the listing's ASIN,
//    release date and chosen box images to a Riparr release. This worker remembers which release each tab is
//    looking up and makes the calls to Riparr, which content scripts can't reach themselves.
// Runs entirely in the browser, so it reaches whatever Riparr URL the browser can (localhost/LAN).

const DISCDB_URL = "https://thediscdb.com/";
const DISCDB_HOST = "thediscdb.com";
const COOKIE_NAME = ".AspNetCore.Identity.Application";
const ENDPOINT_PATH = "/api/contribution/cookie";

// Amazon's store sites the helper runs on. Asked for only when the user turns the helper on.
const AMAZON_SITES = [
  "amazon.com", "amazon.ca", "amazon.com.mx", "amazon.com.br", "amazon.co.uk", "amazon.ie", "amazon.de",
  "amazon.fr", "amazon.it", "amazon.es", "amazon.nl", "amazon.se", "amazon.pl", "amazon.com.be",
  "amazon.com.au", "amazon.co.jp", "amazon.in",
];
const AMAZON_ORIGINS = AMAZON_SITES.map((site) => `https://www.${site}/*`);
const AMAZON_SCRIPT_ID = "riparr-amazon";

// --- TheDiscDB cookie sync ---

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

// --- Amazon helper ---

// Run amazon.js on Amazon's sites only while the user has granted them; stop when they take it back.
async function syncAmazonScript() {
  const granted = await chrome.permissions.contains({ origins: AMAZON_ORIGINS });
  const registered = await chrome.scripting.getRegisteredContentScripts({ ids: [AMAZON_SCRIPT_ID] });
  if (granted && registered.length === 0) {
    await chrome.scripting.registerContentScripts([{
      id: AMAZON_SCRIPT_ID,
      matches: AMAZON_ORIGINS,
      js: ["amazon.js"],
      runAt: "document_start",
    }]);
  } else if (!granted && registered.length > 0) {
    await chrome.scripting.unregisterContentScripts({ ids: [AMAZON_SCRIPT_ID] });
  }
  return granted;
}

chrome.runtime.onInstalled.addListener(() => { syncAmazonScript(); });
chrome.runtime.onStartup.addListener(() => { syncAmazonScript(); });
chrome.permissions.onAdded.addListener(() => { syncAmazonScript(); });
chrome.permissions.onRemoved.addListener(() => { syncAmazonScript(); });

// Which release each tab is finding on Amazon, set when Riparr's search link opens the tab. Kept in session
// storage so it survives the worker going to sleep, and forgotten when the browser closes.
const tabKey = (tabId) => `amazonTab:${tabId}`;

async function releaseForTab(tabId) {
  const key = tabKey(tabId);
  return (await chrome.storage.session.get(key))[key] ?? null;
}

// A result opened in a new tab (middle-click, ctrl-click) belongs to the same release as the search it came from.
chrome.tabs.onCreated.addListener(async (tab) => {
  if (tab.openerTabId === undefined) return;
  const releaseId = await releaseForTab(tab.openerTabId);
  if (releaseId) await chrome.storage.session.set({ [tabKey(tab.id)]: releaseId });
});

chrome.tabs.onRemoved.addListener((tabId) => { chrome.storage.session.remove(tabKey(tabId)); });

// Call Riparr's Amazon endpoints. Returns { ok, status, data, message }.
async function riparr(path, init = {}) {
  const { riparrUrl, token } = await chrome.storage.local.get(["riparrUrl", "token"]);
  if (!riparrUrl || !token) {
    return { ok: false, status: 0, message: "Set your Riparr URL and token in the extension's popup first." };
  }
  const url = riparrUrl.replace(/\/+$/, "") + "/api/contribution/amazon" + path;
  try {
    const resp = await fetch(url, {
      ...init,
      headers: { "Content-Type": "application/json", "X-Riparr-Token": token, ...(init.headers ?? {}) },
    });
    const text = await resp.text();
    let data = null;
    try { data = text ? JSON.parse(text) : null; } catch { data = null; }
    if (resp.ok) return { ok: true, status: resp.status, data };
    if (resp.status === 403) {
      return { ok: false, status: 403, message: "Riparr rejected the token. Check it matches Settings → TheDiscDB." };
    }
    // Riparr's error text: a plain string, or a problem's detail.
    const detail = typeof data === "string" ? data : data?.detail ?? data?.title ?? text;
    return { ok: false, status: resp.status, message: detail || `Riparr returned HTTP ${resp.status}.` };
  } catch (e) {
    return { ok: false, status: 0, message: `Couldn't reach Riparr at ${riparrUrl}: ${e.message}` };
  }
}

chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  const tabId = sender.tab?.id;
  const handle = async () => {
    switch (msg?.type) {
      // Popup: manual "Sync now".
      case "sync":
        return pushCookie(await readCookie());
      // Popup: the Amazon permission was granted or removed.
      case "amazon:refresh":
        return { granted: await syncAmazonScript() };
      // amazon.js on a search page Riparr opened: remember the release for this tab.
      case "amazon:remember":
        if (tabId !== undefined && /^[0-9a-f-]{36}$/i.test(msg.releaseId ?? "")) {
          await chrome.storage.session.set({ [tabKey(tabId)]: msg.releaseId });
        }
        return { ok: true };
      // amazon.js on a product page: which release (if any) this tab is for, whether Riparr is set up, and whether
      // to offer the Riparr button on other disc listings (the popup's second Amazon option).
      case "amazon:context": {
        const { riparrUrl, token, amazonButton } = await chrome.storage.local.get(["riparrUrl", "token", "amazonButton"]);
        return {
          configured: Boolean(riparrUrl && token),
          releaseId: tabId === undefined ? null : await releaseForTab(tabId),
          showButton: amazonButton !== false,
        };
      }
      case "amazon:forget":
        if (tabId !== undefined) await chrome.storage.session.remove(tabKey(tabId));
        return { ok: true };
      case "amazon:release":
        return riparr(`/releases/${encodeURIComponent(msg.releaseId)}`);
      case "amazon:releases":
        return riparr("/releases");
      case "amazon:send": {
        const result = await riparr(`/releases/${encodeURIComponent(msg.releaseId)}`, {
          method: "POST",
          body: JSON.stringify(msg.payload),
        });
        // Picked from the list: keep this tab on that release, as if Riparr's search link had opened it.
        if (result.ok && tabId !== undefined) await chrome.storage.session.set({ [tabKey(tabId)]: msg.releaseId });
        return result;
      }
      default:
        return undefined;
    }
  };
  handle().then(sendResponse, (e) => sendResponse({ ok: false, message: e.message }));
  return true; // keep the message channel open for the async response
});
