# Riparr browser extension for TheDiscDB

When you add a disc to [TheDiscDB](https://thediscdb.com) from Riparr, Riparr signs in as you using
your TheDiscDB login. That login expires every so often. This extension keeps Riparr's copy up to
date, so contributions keep going through without you copying anything by hand.

You only need it if you contribute discs to TheDiscDB from Riparr. Everything else in Riparr works
without it.

It works in Chrome, Edge, Brave and other Chromium browsers. Firefox isn't supported.

## Set it up

1. **In Riparr:** open **Settings → TheDiscDB**, enter a **Cookie-sync token** (any long, hard-to-guess
   text) and save. Until a token is set, Riparr ignores the extension.
2. **Add the extension to your browser:** open `chrome://extensions` (or `edge://extensions`), turn on
   **Developer mode**, click **Load unpacked**, and choose this `extension` folder.
3. **Fill in the extension's settings:** click its toolbar icon and enter:
   - **Riparr URL**: the address you open Riparr at in this browser, such as
     `http://your-server:8080` for Docker or `http://localhost:5039` when Riparr runs on this PC.
   - **Cookie-sync token**: the same text you entered in step 1.

   Click **Save**, and allow the browser to reach your Riparr address when it asks.
4. **Sync:** sign in to TheDiscDB, then click **Sync now** in the extension. Riparr's TheDiscDB settings
   now show that it has your login. From then on the extension updates it by itself whenever TheDiscDB
   renews your sign-in.

## Good to know

- **Keep the folder.** The browser runs the extension from this folder, so deleting or moving it removes
  the extension. On startup the browser may suggest turning off developer-mode extensions; you can
  dismiss that.
- **Opening Riparr by a network address** (like `http://192.168.1.20:8080`) may make the browser ask
  once whether the extension can reach your local network. Allow it.
- **It isn't in the Chrome Web Store.** Loading it from the folder is the only way to install it for now.

## Your login and privacy

The extension reads one thing: your TheDiscDB sign-in cookie. It sends it only to the Riparr address you
entered, and to nothing else. That cookie lets whoever holds it act as you on TheDiscDB, so:

- Treat the cookie-sync token like a password.
- At home, plain `http://` to Riparr is fine. If you reach Riparr over the internet, use HTTPS (for
  example through a reverse proxy) so the cookie isn't sent in the clear.

What it asks the browser for:

- **Cookies on thediscdb.com**, to read your sign-in cookie. TheDiscDB marks the cookie so web pages can't
  read it, which is why this needs an extension.
- **Storage**, to remember your Riparr URL and token.
- **Access to your Riparr address**, which it asks for when you click Save, and nothing broader.
