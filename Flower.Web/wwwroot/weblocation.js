// Read (and then erase) the URL fragment the app was opened with.
//
// The desktop client's "Server Settings..." button opens this page at
// #pair=<code>&page=settings - a fragment rather than a query string because a
// fragment is never sent to the server as part of the request, so the code
// cannot end up in an access log or a Referer header on the way in.
//
// Erasing it once read is the other half of that: history.replaceState rewrites
// the address bar without navigating, so the code does not sit in the URL for
// the rest of the session, in the browser's history, or in a screenshot. The
// code is single-use and already spent by then, but a URL that still looks like
// a credential invites being treated as one.
export function getHash() {
    return globalThis.location.hash ?? "";
}

export function clearHash() {
    const url = globalThis.location.pathname + globalThis.location.search;
    globalThis.history.replaceState(null, "", url);
}

export function getOrigin() {
    return globalThis.location.origin ?? "";
}

// A fresh start once this tab has just paired: every service the app built at
// startup was built for a tab the server did not know, and reloading is the
// one way to have them all ask again. The key survives it - it lives in
// IndexedDB, not in the page.
export function reload() {
    globalThis.location.reload();
}

// Whether the reader asked for less motion - see ReducedMotion.
export function prefersReducedMotion() {
    return globalThis.matchMedia?.("(prefers-reduced-motion: reduce)").matches ?? false;
}
