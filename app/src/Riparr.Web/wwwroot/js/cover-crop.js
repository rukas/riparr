// Crop step for box photos (front and back covers). The photo never leaves the browser uncropped except to have its
// barcode read: the page shows it full screen with a crop box (Cropper.js), and only the cropped area is uploaded.
//
// The photo is turned upright first (browsers apply EXIF orientation when drawing an <img> to a canvas), so the crop
// box matches what's on screen and the uploaded JPEG carries no EXIF. The crop box starts on the box when it stands
// out from a plain background; otherwise it covers the whole photo.

const LIB = 'lib/cropperjs/';
// Longest edge kept for cropping. A phone photo is 4000+ px; this keeps memory sane on a phone and still leaves more
// than the 2400 px the upload is scaled to.
const WORK_EDGE = 3200;

let libReady = null;
let cropper = null;
let upright = null; // canvas holding the upright photo

// Photos picked but not yet opened, by input id: { file, token }. On a phone the camera app hands the photo back
// while the page is often still reconnecting to Riparr (the browser drops the connection while the camera is in
// front), and a change event sent to the server then is lost. So the file is kept here and Riparr is told about it
// again until it answers; the token lets the server ignore a repeat.
const picked = new Map();
const watching = new WeakSet();
let nextToken = 1;

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const within = (promise, ms) => Promise.race([
    promise,
    sleep(ms).then(() => { throw new Error('timed out'); }),
]);

// Keep the photos picked in this <input type=file> and tell the component (dotnet.OnPicked) about each one.
export function watch(input, dotnet) {
    if (!input || watching.has(input)) return;
    watching.add(input);
    input.addEventListener('change', () => {
        const file = input.files && input.files[0];
        // Let the same file be picked again (Retake with the same photo still fires a change).
        input.value = '';
        if (!file) return;
        const token = `${nextToken++}`;
        picked.set(input.id, { file, token });
        announce(dotnet, input.id, token);
    });
}

async function announce(dotnet, id, token) {
    const until = Date.now() + 5 * 60 * 1000;
    while (picked.get(id)?.token === token && Date.now() < until) {
        try {
            // While the connection is down a call can fail or simply never be answered: give up on it and retry.
            await within(dotnet.invokeMethodAsync('OnPicked', id, token), 4000);
            return;
        } catch {
            await sleep(1000);
        }
    }
}

function loadLib() {
    if (window.Cropper) return Promise.resolve();
    if (libReady) return libReady;
    libReady = new Promise((resolve, reject) => {
        const css = document.createElement('link');
        css.rel = 'stylesheet';
        css.href = LIB + 'cropper.min.css';
        document.head.appendChild(css);
        const script = document.createElement('script');
        script.src = LIB + 'cropper.min.js';
        script.onload = () => resolve();
        script.onerror = () => { libReady = null; reject(new Error('Cropper.js failed to load')); };
        document.head.appendChild(script);
    });
    return libReady;
}

function loadImage(file) {
    return new Promise((resolve, reject) => {
        const url = URL.createObjectURL(file);
        const img = new Image();
        img.onload = () => resolve({ img, url });
        img.onerror = () => { URL.revokeObjectURL(url); reject(new Error('not an image the browser can read')); };
        img.src = url;
    });
}

// Draw the photo upright onto a canvas no bigger than WORK_EDGE.
function toUprightCanvas(img) {
    const w = img.naturalWidth, h = img.naturalHeight;
    const scale = Math.min(1, WORK_EDGE / Math.max(w, h));
    const canvas = document.createElement('canvas');
    canvas.width = Math.max(1, Math.round(w * scale));
    canvas.height = Math.max(1, Math.round(h * scale));
    const ctx = canvas.getContext('2d');
    ctx.imageSmoothingQuality = 'high';
    ctx.drawImage(img, 0, 0, canvas.width, canvas.height);
    return canvas;
}

// Where the box is, if it stands out from a plain background: the bounds of the rows and columns that differ from
// the colour around the photo's edge. Null when the edge isn't plain (a busy shelf, a hand) or nothing stands out,
// in which case the crop box starts at the whole photo.
export function detectBox(canvas) {
    const size = 160;
    const scale = size / Math.max(canvas.width, canvas.height);
    const w = Math.max(8, Math.round(canvas.width * scale));
    const h = Math.max(8, Math.round(canvas.height * scale));
    const small = document.createElement('canvas');
    small.width = w;
    small.height = h;
    const ctx = small.getContext('2d', { willReadFrequently: true });
    ctx.drawImage(canvas, 0, 0, w, h);
    const px = ctx.getImageData(0, 0, w, h).data;
    const at = (x, y) => (y * w + x) * 4;

    // The background: the median colour of a two-pixel ring around the edge.
    const ring = [];
    for (let x = 0; x < w; x++) for (const y of [0, 1, h - 2, h - 1]) ring.push(at(x, y));
    for (let y = 2; y < h - 2; y++) for (const x of [0, 1, w - 2, w - 1]) ring.push(at(x, y));
    const channel = c => ring.map(i => px[i + c]).sort((a, b) => a - b)[ring.length >> 1];
    const bg = [channel(0), channel(1), channel(2)];
    const dist = i => Math.abs(px[i] - bg[0]) + Math.abs(px[i + 1] - bg[1]) + Math.abs(px[i + 2] - bg[2]);

    // A plain background: most of the ring is close to its median.
    const near = ring.filter(i => dist(i) < 60).length / ring.length;
    if (near < 0.75) return null;

    const differs = (x, y) => dist(at(x, y)) > 70;
    const rowHits = new Array(h).fill(0), colHits = new Array(w).fill(0);
    for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) if (differs(x, y)) { rowHits[y]++; colHits[x]++; }
    const firstOver = (arr, min) => arr.findIndex(n => n >= min);
    const lastOver = (arr, min) => arr.length - 1 - [...arr].reverse().findIndex(n => n >= min);
    const top = firstOver(rowHits, w * 0.12), bottom = lastOver(rowHits, w * 0.12);
    const left = firstOver(colHits, h * 0.12), right = lastOver(colHits, h * 0.12);
    if (top < 0 || left < 0 || bottom <= top || right <= left) return null;

    const area = ((right - left + 1) * (bottom - top + 1)) / (w * h);
    if (area < 0.12 || area > 0.96) return null;

    // A little margin so the box's own edge isn't shaved off.
    const pad = 1;
    const x0 = Math.max(0, left - pad), y0 = Math.max(0, top - pad);
    const x1 = Math.min(w, right + 1 + pad), y1 = Math.min(h, bottom + 1 + pad);
    return {
        x: Math.round(x0 / scale), y: Math.round(y0 / scale),
        width: Math.round((x1 - x0) / scale), height: Math.round((y1 - y0) / scale),
    };
}

// Turn the photo picked in the input with this id upright and show it in the crop box inside imgElement.
// Returns { ok, detected } or { ok: false, error }. Never waits for ever: a photo the phone can't decode ends in an
// error the page shows, not an endless "Opening the photo…".
export async function open(inputId, imgElement) {
    const entry = picked.get(inputId);
    picked.delete(inputId);
    const file = entry && entry.file;
    if (!file) return { ok: false, error: 'none' };
    if (file.type && !file.type.startsWith('image/')) return { ok: false, error: "That isn't an image - pick a JPG or PNG." };
    try {
        await within(loadLib(), 20000);
        const { img, url } = await within(loadImage(file), 30000);
        try { upright = toUprightCanvas(img); } finally { URL.revokeObjectURL(url); }

        const box = detectBox(upright);
        destroyCropper();
        const blob = await within(new Promise(resolve => upright.toBlob(resolve, 'image/jpeg', 0.92)), 30000);
        if (!blob) throw new Error('the phone ran out of memory for it');
        const src = URL.createObjectURL(blob);
        await within(new Promise((resolve, reject) => {
            imgElement.onload = () => resolve();
            imgElement.onerror = () => reject(new Error('it could not be shown'));
            imgElement.src = src;
        }), 30000);
        startCropper(imgElement, box, src);
        return { ok: true, detected: !!box };
    } catch (e) {
        return { ok: false, error: `Couldn't open the photo: ${e.message}` };
    }
}

function startCropper(imgElement, box, src) {
    cropper = new window.Cropper(imgElement, {
        viewMode: 1,           // the crop box stays inside the photo
        dragMode: 'move',      // dragging the photo pans it; the box is moved by its middle
        autoCropArea: 1,
        responsive: true,
        checkOrientation: false, // already upright
        guides: false,
        center: false,
        background: false,
        toggleDragModeOnDblclick: false,
        zoomOnWheel: true,
        zoomOnTouch: true,
        ready() {
            if (box) cropper.setData(box);
            URL.revokeObjectURL(src);
        },
    });
}

async function toBytes(canvas, edge, quality) {
    let source = canvas;
    const scale = Math.min(1, edge / Math.max(canvas.width, canvas.height));
    if (scale < 1) {
        source = document.createElement('canvas');
        source.width = Math.round(canvas.width * scale);
        source.height = Math.round(canvas.height * scale);
        const ctx = source.getContext('2d');
        ctx.imageSmoothingQuality = 'high';
        ctx.drawImage(canvas, 0, 0, source.width, source.height);
    }
    const blob = await new Promise(resolve => source.toBlob(resolve, 'image/jpeg', quality));
    return blob ? new Uint8Array(await blob.arrayBuffer()) : new Uint8Array(0);
}

// The cropped area as JPEG bytes, at most `edge` px on its long side.
export async function cropped(edge) {
    if (!cropper) return new Uint8Array(0);
    const canvas = cropper.getCroppedCanvas({ imageSmoothingQuality: 'high', fillColor: '#fff' });
    return canvas ? toBytes(canvas, edge, 0.9) : new Uint8Array(0);
}

// The whole upright photo (for reading the barcode, which a tight crop could cut off).
export function uncropped(edge) {
    return upright ? toBytes(upright, edge, 0.9) : new Uint8Array(0);
}

// Zoom in or out a step (the buttons beside the photo; pinch and the scroll wheel work too).
export function zoom(by) {
    if (cropper) cropper.zoom(by);
}

// Back to the guess the step started with: the detected box, or the whole photo.
export function reset() {
    if (!cropper || !upright) return;
    cropper.reset();
    const box = detectBox(upright);
    if (box) cropper.setData(box);
}

function destroyCropper() {
    if (cropper) cropper.destroy();
    cropper = null;
}

export function close() {
    destroyCropper();
    upright = null;
}
