# Riparr browser extension

The extension does two things for Riparr's Contributions page:

- **TheDiscDB cookie sync.** When you add a disc to [TheDiscDB](https://thediscdb.com) from Riparr, Riparr
  signs in as you using your TheDiscDB login. That login expires every so often. The extension keeps
  Riparr's copy up to date, so contributions keep going through without you copying anything by hand.
- **Amazon helper** (optional, off until you turn it on). On an Amazon disc listing, it sends the listing's
  ASIN, release date, and the box images you pick as front and back covers to a release in Riparr.

You only need it if you contribute discs to TheDiscDB from Riparr. Everything else in Riparr works
without it.

It works in Chrome, Edge, Brave and other Chromium browsers. Firefox isn't supported.

## Set it up

1. **In Riparr:** open **Settings → TheDiscDB**, enter a **Cookie-sync token** (any long, hard-to-guess
   text) and save. Until a token is set, Riparr ignores the extension.
2. **Get the extension:** in the same Settings tab, click **Download the extension** and unzip it to a folder
   you'll keep. (It's also attached to each GitHub release, and it's the `extension` folder of this repository.)
3. **Add it to your browser:** open `chrome://extensions` (or `edge://extensions`), turn on
   **Developer mode**, click **Load unpacked**, and choose the `riparr-extension` folder.
4. **Fill in the extension's settings:** click its toolbar icon and enter:
   - **Riparr URL**: the address you open Riparr at in this browser, such as
     `http://your-server:5193` for Docker or `http://localhost:5193` when Riparr runs on this PC. A copy
     downloaded from Riparr fills this in for you.
   - **Token**: the same text you entered in step 1.

   Click **Save**, and allow the browser to reach your Riparr address when it asks.
5. **Sync:** sign in to TheDiscDB, then click **Sync now** in the extension. Riparr's TheDiscDB settings
   now show that it has your login. From then on the extension updates it by itself whenever TheDiscDB
   renews your sign-in.

### Updating from an older copy

Unzip the new download over the same folder (or update your copy of the repository), then open
`chrome://extensions` and click the reload arrow on the extension's card. Your Riparr URL, token and options
are kept. Loading a different folder instead installs it as a separate extension, with its settings blank.

## The Amazon helper

The extension's popup has two options under **Amazon helper**:

- **Send a listing's ASIN, release date and box images to a Riparr release** turns the helper on. The browser
  asks to let the extension read Amazon's store pages; turning it off takes that access back, and the
  extension stops running on Amazon altogether.
- **Also show a Riparr button on other DVD and Blu-ray listings** (on by default) adds the small button
  described below. Turn it off to see the helper only on listings you open from Riparr.

1. In Riparr's Contributions, open a release and click the search button next to **ASIN**. Amazon opens
   with the release's UPC searched.
2. Click the listing that matches your disc. A bar appears at the bottom of the page, already set to that
   release:
   - **ASIN** and **Release date**: ticked when Riparr doesn't have them yet. If Riparr has a different
     value, the box starts unticked and shows what Riparr has.
   - **Box images**: the listing's gallery. Click an image to make it the front cover, again for the back,
     again to clear it. Hover to see it larger. The first image starts as the front when the release has
     no front cover yet.
3. Click **Send to Riparr**. Riparr downloads the chosen images from Amazon itself and stores them like an
   uploaded cover. An open Contributions page shows the new values straight away.

On any other DVD, Blu-ray or 4K listing, a small **Riparr** button sits in the corner (unless you turned it
off). Click it to pick a release from the ones in Contributions and send to that instead.

You can also skip the extension: paste the listing's link into the ASIN box and Riparr keeps just the ASIN.

Things to know:

- The release date is the one under **Product details**, which is the date this edition came out. A reissue's
  listing shows the reissue's date, which is what TheDiscDB wants for that edition. Listings that only show
  "Date First Available" don't get a date, because that's when the listing went up.
- Amazon changes its pages now and then. If the bar can't find a date or the images, the ASIN still works,
  because it comes from the page's address.

## Good to know

- **Keep the folder.** The browser runs the extension from this folder, so deleting or moving it removes
  the extension. On startup the browser may suggest turning off developer-mode extensions. You can
  dismiss that.
- **Opening Riparr by a network address** (like `http://192.168.1.20:5193`) may make the browser ask
  once whether the extension can reach your local network. Allow it.
- **It isn't in the Chrome Web Store.** Loading it from the folder is the only way to install it for now.

## Your login and privacy

The extension reads your TheDiscDB sign-in cookie and, with the Amazon helper on, the Amazon product pages
you open. It sends them only to the Riparr address you entered, and to nothing else. That cookie lets
whoever holds it act as you on TheDiscDB, so:

- Treat the token like a password.
- At home, plain `http://` to Riparr is fine. If you reach Riparr over the internet, use HTTPS (for
  example through a reverse proxy) so the cookie isn't sent in the clear.

What it asks the browser for:

- **Cookies on thediscdb.com**, to read your sign-in cookie. TheDiscDB marks the cookie so web pages can't
  read it, which is why this needs an extension.
- **Storage**, to remember your Riparr URL and token, and which release each Amazon tab is for.
- **Scripting**, to add the Amazon helper's bar to Amazon's pages while the helper is on.
- **Access to your Riparr address**, which it asks for when you click Save, and nothing broader.
- **Access to Amazon's store sites**, only when you turn the Amazon helper on. Turning it off takes that
  access back.
