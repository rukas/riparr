const urlInput = document.getElementById("riparrUrl");
const tokenInput = document.getElementById("token");
const statusEl = document.getElementById("status");

function showStatus(message, ok) {
  statusEl.textContent = message;
  statusEl.className = ok ? "ok" : "err";
}

// Load saved config + last sync result.
(async function init() {
  const { riparrUrl, token, lastSync } = await chrome.storage.local.get(["riparrUrl", "token", "lastSync"]);
  if (riparrUrl) {
    urlInput.value = riparrUrl;
  } else {
    // Downloaded from Riparr's Settings: the zip names the server it came from.
    try {
      const server = await (await fetch(chrome.runtime.getURL("riparr-server.json"))).json();
      if (server?.riparrUrl) {
        urlInput.value = server.riparrUrl;
        showStatus("Riparr URL filled in from your download. Enter the token and click Save.", true);
      }
    } catch {
      // Loaded from a copy of the repository: no file, nothing to fill in.
    }
  }
  if (token) tokenInput.value = token;
  if (lastSync) {
    const when = new Date(lastSync.at).toLocaleString();
    showStatus(`${lastSync.message} (${when})`, lastSync.ok);
  }
})();

// Save config, then request host permission for the Riparr origin so the background fetch is allowed
// cross-origin (declaring it grants MV3 extensions CORS-free access to that host).
document.getElementById("save").addEventListener("click", async () => {
  const riparrUrl = urlInput.value.trim();
  const token = tokenInput.value.trim();
  if (!riparrUrl || !token) {
    showStatus("Enter both a Riparr URL and a token.", false);
    return;
  }

  let origin;
  try {
    origin = new URL(riparrUrl).origin + "/*";
  } catch {
    showStatus("That doesn't look like a valid URL.", false);
    return;
  }

  const granted = await chrome.permissions.request({ origins: [origin] });
  if (!granted) {
    showStatus("Permission for that Riparr URL was denied.", false);
    return;
  }

  await chrome.storage.local.set({ riparrUrl, token });
  showStatus("Saved.", true);
});

// Manual sync - delegates to the background worker (which reads the HttpOnly cookie and posts it).
document.getElementById("sync").addEventListener("click", async () => {
  showStatus("Syncing…", true);
  const result = await chrome.runtime.sendMessage({ type: "sync" });
  showStatus(result.message, result.ok);
});

// Amazon helper: on while the browser lets the extension read Amazon's store pages. The sites list matches
// AMAZON_ORIGINS in background.js.
const AMAZON_ORIGINS = [
  "amazon.com", "amazon.ca", "amazon.com.mx", "amazon.com.br", "amazon.co.uk", "amazon.ie", "amazon.de",
  "amazon.fr", "amazon.it", "amazon.es", "amazon.nl", "amazon.se", "amazon.pl", "amazon.com.be",
  "amazon.com.au", "amazon.co.jp", "amazon.in",
].map((site) => `https://www.${site}/*`);
const amazonBox = document.getElementById("amazon");
const amazonButtonBox = document.getElementById("amazonButton");
const amazonStatus = document.getElementById("amazonStatus");

function showAmazonStatus(message, ok) {
  amazonStatus.textContent = message;
  amazonStatus.className = ok ? "" : "err";
}

(async function initAmazon() {
  amazonBox.checked = await chrome.permissions.contains({ origins: AMAZON_ORIGINS });
  const { amazonButton } = await chrome.storage.local.get("amazonButton");
  amazonButtonBox.checked = amazonButton !== false; // on unless turned off
  amazonButtonBox.disabled = !amazonBox.checked;
})();

amazonButtonBox.addEventListener("change", async () => {
  await chrome.storage.local.set({ amazonButton: amazonButtonBox.checked });
  showAmazonStatus(amazonButtonBox.checked
    ? "The Riparr button shows on DVD and Blu-ray listings."
    : "The Riparr button is off. The bar still shows on listings opened from Riparr.", true);
});

amazonBox.addEventListener("change", async () => {
  if (amazonBox.checked) {
    // Must be asked from the click itself, so nothing is awaited before it.
    const granted = await chrome.permissions.request({ origins: AMAZON_ORIGINS });
    amazonBox.checked = granted;
    amazonButtonBox.disabled = !granted;
    showAmazonStatus(granted ? "On. Reload any Amazon tabs that are already open." : "The browser didn't allow access to Amazon.", granted);
  } else {
    await chrome.permissions.remove({ origins: AMAZON_ORIGINS });
    amazonButtonBox.disabled = true;
    showAmazonStatus("Off.", true);
  }
  await chrome.runtime.sendMessage({ type: "amazon:refresh" });
});
