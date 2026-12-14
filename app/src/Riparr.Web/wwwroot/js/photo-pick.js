// Photos picked in an <input type=file>, kept in the browser until Riparr has heard about them.
//
// On a phone the browser drops Riparr's connection while the camera app is in front, and the photo comes back while
// the page is still reconnecting. A change event sent to the server then is simply lost, so the page showed the
// "rejoining" box and then nothing. Instead the file is kept here and the component is told about it
// (dotnet.OnPicked(inputId, token)) again and again until it answers; the token lets it ignore a repeat.

const picked = new Map(); // input id -> { file, token }
const watching = new WeakSet();
let nextToken = 1;

export const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

// The promise, or an error once `ms` have passed without it settling.
export const within = (promise, ms) => Promise.race([
    promise,
    sleep(ms).then(() => { throw new Error('timed out'); }),
]);

// Keep each photo picked in this input and tell the component about it. Safe to call again for the same input.
export function watch(input, dotnet) {
    if (!input || watching.has(input)) return;
    watching.add(input);
    input.addEventListener('change', () => {
        const file = input.files && input.files[0];
        // Let the same file be picked again (a retake with the same photo still fires a change).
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

// The photo picked in the input with this id, or null; it's handed over once.
export function take(id) {
    const entry = picked.get(id);
    picked.delete(id);
    return entry ? entry.file : null;
}
