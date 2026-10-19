// Live barcode scanning for the library search. Browsers only allow camera access on a secure page (https or
// localhost); elsewhere the component falls back to a "take a photo" file input, which works everywhere.
//
// Two ways to read a code from the live video:
//  - The browser's own BarcodeDetector (Chrome on Android): frames are read here, and only the code goes to the
//    server.
//  - Otherwise (Safari on iPhone, Firefox): the component asks for a frame every half second with grabFrame()
//    and Riparr reads it on the server, the same way it reads a photo.

let stream = null;
let video = null;
let detector = null;
let timer = null;

const RETAIL_FORMATS = ['upc_a', 'upc_e', 'ean_13', 'ean_8'];

export function canUseCamera() {
    return !!(window.isSecureContext && navigator.mediaDevices && navigator.mediaDevices.getUserMedia);
}

export async function start(videoElement, dotnet) {
    stop();
    video = videoElement;
    try {
        stream = await navigator.mediaDevices.getUserMedia({
            video: { facingMode: { ideal: 'environment' }, width: { ideal: 1920 }, height: { ideal: 1080 } },
            audio: false,
        });
    } catch (e) {
        stream = null;
        return { ok: false, error: e && e.name === 'NotAllowedError' ? 'denied' : (e && e.message) || 'unavailable' };
    }

    video.setAttribute('playsinline', '');
    video.muted = true;
    video.srcObject = stream;
    try { await video.play(); } catch { /* autoplay is allowed for muted video; nothing to do if not */ }

    let native = false;
    if ('BarcodeDetector' in window) {
        try {
            const supported = await window.BarcodeDetector.getSupportedFormats();
            const formats = RETAIL_FORMATS.filter(f => supported.includes(f));
            if (formats.length > 0) {
                detector = new window.BarcodeDetector({ formats });
                native = true;
            }
        } catch { /* fall back to reading frames on the server */ }
    }

    if (native) {
        const tick = async () => {
            if (!stream || !detector) return;
            try {
                if (video.readyState >= 2) {
                    const codes = await detector.detect(video);
                    const hit = codes.find(c => /^\d{8,14}$/.test(c.rawValue));
                    if (hit) {
                        await dotnet.invokeMethodAsync('OnLiveCode', hit.rawValue);
                        return;
                    }
                }
            } catch { /* a frame that can't be read; try the next */ }
            timer = setTimeout(tick, 200);
        };
        tick();
    }

    return { ok: true, native };
}

// One frame of the live video as JPEG bytes, at most 1280 px on its long edge; empty when there's no picture yet.
export async function grabFrame() {
    if (!video || !stream || video.readyState < 2 || !video.videoWidth) return new Uint8Array(0);
    const scale = Math.min(1, 1280 / Math.max(video.videoWidth, video.videoHeight));
    const canvas = document.createElement('canvas');
    canvas.width = Math.round(video.videoWidth * scale);
    canvas.height = Math.round(video.videoHeight * scale);
    canvas.getContext('2d').drawImage(video, 0, 0, canvas.width, canvas.height);
    const blob = await new Promise(resolve => canvas.toBlob(resolve, 'image/jpeg', 0.85));
    return blob ? new Uint8Array(await blob.arrayBuffer()) : new Uint8Array(0);
}

export function stop() {
    clearTimeout(timer);
    timer = null;
    detector = null;
    if (stream) stream.getTracks().forEach(t => t.stop());
    stream = null;
    if (video) video.srcObject = null;
    video = null;
}
