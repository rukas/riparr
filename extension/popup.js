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
  if (riparrUrl) urlInput.value = riparrUrl;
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
