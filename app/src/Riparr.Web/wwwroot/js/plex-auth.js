// "Sign in with Plex": the sign-in page opens in a popup. Browsers only allow a popup straight from a click,
// but Riparr has to ask plex.tv for a PIN (a server round trip) before it knows the address - so the popup is
// opened blank by the click itself, and pointed at Plex's page once the PIN is back.

let popup = null;

export function attach(button) {
    if (!button || button.dataset.plexAuth) return;
    button.dataset.plexAuth = '1';
    button.addEventListener('click', () => {
        popup = window.open('', 'riparr-plex-auth', 'width=600,height=720');
        if (popup) {
            popup.document.title = 'Sign in with Plex';
            popup.document.body.innerHTML =
                '<p style="font-family:system-ui,sans-serif;padding:2rem;color:#555">Opening Plex…</p>';
        }
    });
}

// Point the popup at the sign-in page. False when there's no popup (blocked): the page offers a link instead.
export function navigate(url) {
    if (popup && !popup.closed) {
        popup.location.href = url;
        return true;
    }
    popup = window.open(url, 'riparr-plex-auth', 'width=600,height=720');
    return !!popup;
}

export function isClosed() {
    return !popup || popup.closed;
}

export function close() {
    if (popup && !popup.closed) popup.close();
    popup = null;
}
