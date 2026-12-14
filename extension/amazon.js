// Riparr's Amazon helper. Runs on Amazon's store pages once the user turns it on in the popup.
//
// - On a search page opened from Riparr's UPC search button, the address ends in #riparr-release=<id>: remember
//   that release for this tab (Amazon never sees that part of the address).
// - On a product page, show a bar that sends the listing's ASIN, release date and the box images the user picks
//   to that release. With no release remembered, a disc's product page gets a small "Riparr" button instead
//   (unless the user turned that off in the popup), which opens the same bar with a list of releases to pick from.
//
// Everything Riparr-bound goes through the background worker, which holds the Riparr URL and token.
(() => {
  if (window.top !== window) return;

  const send = (msg) => chrome.runtime.sendMessage(msg);

  // Read this first thing: Amazon's search page rewrites its address once it loads.
  const hashMatch = /riparr-release=([0-9a-f-]{36})/i.exec(location.hash);
  if (hashMatch) send({ type: "amazon:remember", releaseId: hashMatch[1] });

  const PRODUCT_PATH = /\/(?:dp|gp\/product|gp\/aw\/d|exec\/obidos\/ASIN|o\/ASIN|product)\/([A-Z0-9]{10})(?:[/?#]|$)/i;
  const productMatch = PRODUCT_PATH.exec(location.pathname);
  if (!productMatch) return;
  const asin = productMatch[1].toUpperCase();

  // --- Reading the listing ---

  const clean = (text) => (text ?? "").replace(/[‎‏‪-‮]/g, "").replace(/\s+/g, " ").trim();

  // The labels Amazon's sites give the disc's release date. "Date First Available" is when the listing went up,
  // so it's left out on purpose.
  const RELEASE_DATE_LABEL =
    /^(?:(?:dvd |blu-ray )?release date|erscheinungstermin|date de sortie|fecha de lanzamiento|data di uscita|releasedatum|data de lançamento|utgivningsdatum|data premiery|発売日)$/i;

  // Product details come as a bullet list ("Release date : June 14, 2016") or a table, depending on the page.
  function detailPairs() {
    const pairs = [];
    for (const li of document.querySelectorAll("#detailBullets_feature_div li, #detailBulletsWrapper_feature_div li")) {
      const label = li.querySelector(".a-text-bold");
      if (!label) continue;
      const value = label.nextElementSibling ?? null;
      pairs.push([clean(label.textContent).replace(/\s*:\s*$/, ""), clean(value?.textContent)]);
    }
    for (const tr of document.querySelectorAll("table[id^='productDetails'] tr, table.prodDetTable tr")) {
      const th = tr.querySelector("th");
      const td = tr.querySelector("td");
      if (th && td) pairs.push([clean(th.textContent), clean(td.textContent)]);
    }
    return pairs;
  }

  function releaseDateText(pairs) {
    const found = pairs.find(([label, value]) => RELEASE_DATE_LABEL.test(label) && value);
    return found ? found[1] : null;
  }

  // Whether the page is a DVD, Blu-ray or 4K disc: the title, the selected format and the product details' format.
  function looksLikeDisc(pairs) {
    const parts = [
      clean(document.querySelector("#productTitle")?.textContent),
      clean(document.querySelector("#productSubtitle")?.textContent),
      clean(document.querySelector("#bylineInfo")?.textContent),
      clean(document.querySelector("#tmmSwatches .a-button-selected, #tmmSwatches .selected")?.textContent),
      ...pairs.filter(([label]) => /format|medium|binding/i.test(label)).map(([, value]) => value),
    ];
    return /blu-?ray|\bdvd\b|4k ultra hd|\buhd\b/i.test(parts.join(" "));
  }

  // An Amazon image address without its size suffix ("…/I/81abc._AC_SL1500_.jpg" → "…/I/81abc.jpg"), which is
  // the full-size original. Riparr scales it down when it stores it.
  const fullSize = (url) => url.replace(/\._[^/]*_\.(jpe?g|png|webp)$/i, ".$1");
  const thumbSize = (url) => fullSize(url).replace(/\.(jpe?g|png|webp)$/i, "._SL240_.$1");
  const imageId = (url) => /\/images\/I\/([^._/]+)/.exec(url)?.[1] ?? url;

  // The gallery's images, in order: from the page's own image data when it's there, else the thumbnails.
  // Videos are skipped; the customer photos section isn't part of the gallery.
  function galleryImages() {
    const urls = [];
    const script = [...document.scripts].map((s) => s.textContent).find((t) => t.includes("'colorImages'"));
    if (script) {
      const start = script.indexOf("'initial'");
      const end = script.indexOf("'colorToAsin'", start);
      const block = start >= 0 ? script.slice(start, end > start ? end : undefined) : "";
      const entry = /\{"hiRes":(null|"[^"]*")[^{}]*?"large":"([^"]+)"/g;
      for (let m; (m = entry.exec(block));) {
        urls.push(m[1] !== "null" ? JSON.parse(m[1]) : m[2]);
      }
    }
    if (urls.length === 0) {
      const thumbs = document.querySelectorAll("#altImages li.imageThumbnail img, #altImages li.item:not(.videoThumbnail) img");
      for (const img of thumbs) {
        if (img.closest(".videoThumbnail, .videoBlockIngress")) continue;
        if (img.src?.includes("/images/I/")) urls.push(img.src);
      }
      const landing = document.querySelector("#landingImage, #imgBlkFront");
      const hires = landing?.getAttribute("data-old-hires") || landing?.src;
      if (urls.length === 0 && hires?.includes("/images/I/")) urls.push(hires);
    }
    const seen = new Set();
    return urls
      .filter((u) => /^https:\/\//.test(u) && u.includes("/images/I/"))
      .filter((u) => !seen.has(imageId(u)) && seen.add(imageId(u)))
      .map((u) => ({ full: fullSize(u), thumb: thumbSize(u) }));
  }

  // A date Amazon writes as text, as yyyy-MM-dd when the browser can read it (English dates mostly), else null.
  // Only used to compare with what Riparr has; Riparr reads the text itself.
  function isoDate(text) {
    const t = Date.parse(clean(text).replace(/\b(Sept|[A-Za-z]{3})\./g, (_, m) => m.slice(0, 3)));
    if (Number.isNaN(t)) return null;
    const d = new Date(t);
    return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;
  }

  // --- The bar ---

  const LOGO = `<svg viewBox="0 0 64 64" width="18" height="18" aria-hidden="true"><rect width="64" height="64" rx="14" fill="#7c5cff"/><path d="M46.5 18.5 A19 19 0 1 0 46.5 45.5" stroke="#fff" stroke-width="5.5" stroke-linecap="round" fill="none"/><path d="M23 32 H48 M40 23 L49 32 L40 41" stroke="#fff" stroke-width="5.5" stroke-linecap="round" stroke-linejoin="round" fill="none"/></svg>`;

  const STYLE = `
    :host { all: initial; }
    * { box-sizing: border-box; font: 13px/1.4 system-ui, -apple-system, "Segoe UI", sans-serif; }
    .pill { position: fixed; right: 16px; bottom: 16px; z-index: 2147483646; display: flex; align-items: center; gap: 6px;
      padding: 7px 12px; border: 0; border-radius: 999px; background: #1c1a24; color: #fff; cursor: pointer;
      box-shadow: 0 4px 16px rgba(0,0,0,.3); }
    .pill:hover { background: #2a2636; }
    .bar { position: fixed; left: 50%; bottom: 16px; transform: translateX(-50%); z-index: 2147483646;
      width: min(760px, calc(100vw - 32px)); max-height: calc(100vh - 32px); overflow: auto; padding: 12px 14px;
      border-radius: 12px; background: #1c1a24; color: #ecebf2; box-shadow: 0 8px 32px rgba(0,0,0,.4); }
    .head { display: flex; align-items: center; gap: 8px; margin-bottom: 8px; }
    .head .title { flex: 1; font-weight: 600; }
    .head select { flex: 1; max-width: 100%; padding: 4px 6px; border-radius: 6px; border: 1px solid #4a4458;
      background: #262230; color: #ecebf2; }
    .x { border: 0; background: none; color: #a8a3b8; font-size: 18px; line-height: 1; cursor: pointer; padding: 2px 6px; }
    .x:hover { color: #fff; }
    .row { display: flex; align-items: baseline; gap: 8px; margin: 4px 0; }
    .row label { display: flex; align-items: baseline; gap: 6px; cursor: pointer; }
    .row input { accent-color: #7c5cff; }
    .k { color: #a8a3b8; min-width: 92px; }
    .v { font-weight: 600; }
    .note { color: #a8a3b8; font-size: 12px; }
    .warn { color: #f5c26b; font-size: 12px; }
    .imgs { display: flex; gap: 8px; overflow-x: auto; padding: 6px 0 4px; }
    .img { position: relative; flex: 0 0 auto; width: 92px; height: 116px; border-radius: 8px; border: 2px solid #3a3446;
      background: #fff; cursor: pointer; padding: 0; overflow: hidden; }
    .img img { width: 100%; height: 100%; object-fit: contain; display: block; }
    .img.front { border-color: #7c5cff; }
    .img.back { border-color: #a78bfa; border-style: dashed; }
    .img .tag { position: absolute; left: 0; right: 0; bottom: 0; padding: 2px 0; text-align: center; font-size: 11px;
      font-weight: 700; color: #fff; background: #7c5cff; }
    .img.back .tag { background: #8b6fe8; }
    .preview { position: fixed; z-index: 2147483647; width: 300px; max-height: 420px; object-fit: contain; background: #fff;
      border-radius: 8px; box-shadow: 0 8px 32px rgba(0,0,0,.5); pointer-events: none; }
    .foot { display: flex; align-items: center; gap: 10px; margin-top: 10px; }
    .foot .msg { flex: 1; }
    .ok { color: #7bd88f; }
    .err { color: #ff8a80; }
    button.send { padding: 6px 14px; border: 0; border-radius: 6px; background: #7c5cff; color: #fff; font-weight: 600; cursor: pointer; }
    button.send:disabled { opacity: .5; cursor: default; }
  `;

  const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);

  let host, root;
  function mount() {
    if (host) return;
    host = document.createElement("riparr-amazon");
    root = host.attachShadow({ mode: "closed" });
    document.documentElement.appendChild(host);
  }
  function render(html) {
    mount();
    root.innerHTML = `<style>${STYLE}</style>${html}`;
  }
  function unmount() {
    host?.remove();
    host = root = null;
  }

  // State for the bar.
  let pairs = [];
  let dateText = null;
  let images = [];
  let releases = null; // the picker's list, when there's no release for this tab
  let release = null; // the chosen release's summary
  let picks = {}; // { asin: bool, date: bool }
  let front = null; // index into images
  let back = null;
  let message = null; // { ok, text }
  let sending = false;

  function resetPicks() {
    const r = release;
    picks = {
      asin: !r?.asin,
      date: Boolean(dateText) && !r?.releaseDate,
    };
    front = images.length > 0 && !r?.hasFront ? 0 : null;
    back = null;
    message = null;
  }

  function cycle(index) {
    if (front === index) {
      front = null;
      back = index;
    } else if (back === index) {
      back = null;
    } else {
      front = index;
    }
    if (front === back) back = null;
    renderBar();
  }

  function renderBar() {
    const r = release;
    const header = releases
      ? `<select class="pick" aria-label="Riparr release">
           <option value="">Send to which Riparr release?</option>
           ${releases.map((x) => `<option value="${esc(x.id)}" ${r?.id === x.id ? "selected" : ""}>${esc(x.name)}${x.format ? ` · ${esc(x.format)}` : ""}${x.upc ? ` · UPC ${esc(x.upc)}` : ""}</option>`).join("")}
         </select>`
      : `<span class="title">Send to Riparr: ${esc(r?.name)}${r?.format ? ` · ${esc(r.format)}` : ""}</span>`;

    let body = "";
    if (releases && releases.length === 0) {
      body = `<div class="note">There are no releases in Riparr's Contributions waiting for details.</div>`;
    } else if (r) {
      const asinNote = r.asin === asin ? `<span class="note">already set in Riparr</span>`
        : r.asin ? `<span class="warn">Riparr has ${esc(r.asin)}</span>` : "";
      const riparrDate = r.releaseDate;
      const sameDate = dateText && riparrDate && isoDate(dateText) === riparrDate;
      const dateNote = !dateText ? ""
        : sameDate ? `<span class="note">already set in Riparr</span>`
        : riparrDate ? `<span class="warn">Riparr has ${esc(riparrDate)}</span>` : "";

      body += `<div class="row"><label><input type="checkbox" data-pick="asin" ${picks.asin ? "checked" : ""} ${r.asin === asin ? "disabled" : ""}>
                 <span class="k">ASIN</span><span class="v">${esc(asin)}</span></label>${asinNote}</div>`;
      body += dateText
        ? `<div class="row"><label><input type="checkbox" data-pick="date" ${picks.date ? "checked" : ""} ${sameDate ? "disabled" : ""}>
             <span class="k">Release date</span><span class="v">${esc(dateText)}</span></label>${dateNote}</div>`
        : `<div class="row"><span class="k">Release date</span><span class="note">This listing doesn't give one.</span></div>`;

      if (images.length > 0) {
        const coverNote = [r.hasFront ? "a front cover" : null, r.hasBack ? "a back cover" : null].filter(Boolean);
        body += `<div class="row"><span class="k">Box images</span><span class="note">Click an image to make it the front, again for the back, again to clear.
                   ${coverNote.length ? `Riparr already has ${coverNote.join(" and ")}; picking one replaces it.` : ""}</span></div>
                 <div class="imgs">${images.map((img, i) => {
                   const cls = i === front ? "front" : i === back ? "back" : "";
                   const tag = i === front ? "Front" : i === back ? "Back" : "";
                   return `<button class="img ${cls}" data-img="${i}" title="Image ${i + 1}"><img src="${esc(img.thumb)}" alt="">${tag ? `<span class="tag">${tag}</span>` : ""}</button>`;
                 }).join("")}</div>`;
      }
    }

    const anything = r && (picks.asin || picks.date || front !== null || back !== null);
    const msg = message ? `<span class="msg ${message.ok ? "ok" : "err"}">${esc(message.text)}</span>` : `<span class="msg"></span>`;
    render(`<div class="bar" role="dialog" aria-label="Send to Riparr">
      <div class="head">${LOGO}${header}<button class="x" title="Close" aria-label="Close">×</button></div>
      ${body}
      <div class="foot">${msg}<button class="send" ${anything && !sending ? "" : "disabled"}>${sending ? "Sending…" : "Send to Riparr"}</button></div>
    </div>`);

    root.querySelector(".x").addEventListener("click", () => {
      send({ type: "amazon:forget" });
      unmount();
    });
    root.querySelector(".pick")?.addEventListener("change", (e) => {
      release = releases.find((x) => x.id === e.target.value) ?? null;
      resetPicks();
      renderBar();
    });
    for (const box of root.querySelectorAll("[data-pick]")) {
      box.addEventListener("change", (e) => {
        picks[e.target.dataset.pick] = e.target.checked;
        renderBar();
      });
    }
    let preview = null;
    for (const btn of root.querySelectorAll("[data-img]")) {
      const i = Number(btn.dataset.img);
      btn.addEventListener("click", () => cycle(i));
      btn.addEventListener("mouseenter", () => {
        preview = document.createElement("img");
        preview.className = "preview";
        preview.src = images[i].full;
        const rect = btn.getBoundingClientRect();
        preview.style.left = `${Math.max(8, Math.min(window.innerWidth - 308, rect.left + rect.width / 2 - 150))}px`;
        preview.style.bottom = `${window.innerHeight - rect.top + 8}px`;
        root.appendChild(preview);
      });
      btn.addEventListener("mouseleave", () => { preview?.remove(); preview = null; });
    }
    root.querySelector(".send").addEventListener("click", sendToRiparr);
  }

  async function sendToRiparr() {
    if (!release) return;
    const payload = {
      asin: picks.asin ? asin : null,
      releaseDate: picks.date ? dateText : null,
      frontImageUrl: front !== null ? images[front].full : null,
      backImageUrl: back !== null ? images[back].full : null,
    };
    sending = true;
    message = null;
    renderBar();
    const result = await send({ type: "amazon:send", releaseId: release.id, payload });
    sending = false;
    if (result?.ok) {
      const applied = result.data?.applied ?? [];
      message = { ok: true, text: `Sent ${applied.join(", ")} to ${result.data?.name ?? release.name}.` };
      // Show what Riparr has now, so a second send (say, the back cover) starts from there.
      const fresh = await send({ type: "amazon:release", releaseId: release.id });
      if (fresh?.ok) {
        release = fresh.data;
        if (releases) releases = releases.map((x) => (x.id === release.id ? release : x));
        const kept = message;
        resetPicks();
        message = kept;
      }
    } else {
      message = { ok: false, text: result?.message ?? "Couldn't reach the extension's background worker." };
    }
    renderBar();
  }

  async function openPicker() {
    render(`<div class="bar"><div class="head">${LOGO}<span class="title">Loading your Riparr releases…</span></div></div>`);
    const list = await send({ type: "amazon:releases" });
    if (!list?.ok) {
      render(`<div class="bar"><div class="head">${LOGO}<span class="title err">${esc(list?.message ?? "Couldn't load releases.")}</span><button class="x" aria-label="Close">×</button></div></div>`);
      root.querySelector(".x").addEventListener("click", unmount);
      return;
    }
    releases = list.data ?? [];
    release = null;
    resetPicks();
    renderBar();
  }

  function showPill() {
    render(`<button class="pill" title="Send this listing's details to a Riparr release">${LOGO}<span>Riparr</span></button>`);
    root.querySelector(".pill").addEventListener("click", openPicker);
  }

  async function start() {
    const context = await send({ type: "amazon:context" });
    if (!context?.configured) return;

    pairs = detailPairs();
    dateText = releaseDateText(pairs);
    images = galleryImages();

    if (context.releaseId) {
      const found = await send({ type: "amazon:release", releaseId: context.releaseId });
      if (found?.ok) {
        release = found.data;
        releases = null;
        resetPicks();
        renderBar();
        return;
      }
    }
    if (context.showButton && looksLikeDisc(pairs)) showPill();
  }

  // Product details and the gallery are in the page's HTML, so they're there once it has loaded.
  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", start, { once: true });
  } else {
    start();
  }
})();
