# Riparr cookie-sync extension

Keeps your [TheDiscDB](https://thediscdb.com) session cookie synced to Riparr so automated
contributions keep working — no more copying it out of DevTools by hand.

## Why an extension is needed

Riparr submits contributions by replaying your TheDiscDB login cookie
(`.AspNetCore.Identity.Application`). That cookie is **HttpOnly**: page JavaScript can't read it, which
is exactly why the manual flow makes you dig through DevTools → Application → Cookies. A browser
extension with the `cookies` permission *can* read it, so this extension grabs the current value and
pushes it to your Riparr instance — automatically whenever TheDiscDB renews your session, plus a
manual **Sync now** button.

Everything runs in your browser. The cookie goes straight from your browser to your Riparr URL; it
never touches any third-party server.

## Setup

1. **In Riparr:** open **Settings → TheDiscDB**, set a **Cookie-sync token** (any hard-to-guess
   string), and Save. A blank token keeps the endpoint disabled (it returns 403), so this is opt-in.
2. **Load the extension:** go to `chrome://extensions`, turn on **Developer mode** (top-right), click
   **Load unpacked**, and select this `extension/` folder.
3. **Configure the popup:** click the extension's toolbar icon. Enter:
   - **Riparr URL** — the same URL you use to open Riparr in this browser (e.g.
     `http://localhost:5000`, or the host-published Docker port; *not* a container-internal address).
   - **Cookie-sync token** — the same value you set in step 1.
   Click **Save** and approve the permission prompt for your Riparr URL.
4. **Sync:** log in to TheDiscDB, then click **Sync now**. Riparr's Settings should now show the
   session cookie. After this, the extension re-pushes automatically whenever the cookie changes.

## Notes

- **Keep this folder on disk.** Load-unpacked extensions run from their source folder; deleting it
  uninstalls the extension. Chrome may show a dismissable "disable developer-mode extensions" nag on
  startup — that's expected for a side-loaded extension.
- **`http://` to a LAN IP** (e.g. `http://192.168.x.x:5000`) may trigger a one-time Chrome
  local-network-access prompt; allow it. `http://localhost` and any HTTPS Riparr are unaffected.
- **Not published to the Chrome Web Store** by design: it moves a credential between two sites, which
  invites store-review friction with no upside for a single-user tool. Load-unpacked needs no review.

### If you want it on more machines without the dev-mode nag

These are heavier and usually unnecessary — footnotes only:

- **Unlisted Chrome Web Store listing** — not searchable, install via a private link (still reviewed).
- **Windows enterprise force-install** — Group Policy `ExtensionInstallForcelist` pointing at a
  self-hosted `.crx` + update manifest.
- **Firefox** — repackage and self-distribute an AMO-signed `.xpi`.

## Permissions, and why

- `cookies` + `https://thediscdb.com/*` — read the HttpOnly session cookie (the whole point).
- `storage` — remember your Riparr URL and token between sessions.
- Optional host permission for your Riparr URL — granted at runtime when you Save, so the background
  worker can POST to it. Least-privilege: no blanket host access is requested up front.
