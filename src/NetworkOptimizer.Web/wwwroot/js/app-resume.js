// The installed app (PWA) reopens where it was left. iOS ends a backgrounded app to free memory and then opens it at the
// manifest's start_url, the Dashboard, with sessionStorage gone. The page and scroll position are kept in localStorage
// while the app is in the background. Runs in the head, before the Dashboard starts its circuit.
(function () {
    // Installed app only: a browser tab at / was opened there on purpose.
    if (navigator.standalone !== true && !window.matchMedia('(display-mode: standalone)').matches) return;

    const PLACE_KEY = 'no.appPlace';
    const RUN_KEY = 'no.appRun';                     // In sessionStorage: missing means the app just launched
    const SCROLL_KEY = 'no.scrollOnReload';          // scrollRestoration.js reads it on load
    const MAX_AGE_MS = 12 * 60 * 60 * 1000;

    const signIn = location.pathname === '/login' || location.pathname.startsWith('/login/');
    let signedOut = false;

    function forget() {
        try { localStorage.removeItem(PLACE_KEY); } catch { }
    }

    function save() {
        if (signIn || signedOut) return;
        try {
            localStorage.setItem(PLACE_KEY, JSON.stringify({
                path: location.pathname + location.search, hash: location.hash,
                top: window.scrollRestoration ? window.scrollRestoration.position() : 0, at: Date.now()
            }));
        } catch { /* storage unavailable: the app opens on the Dashboard, as before */ }
    }

    // The bare start_url, with or without the ?site= that sign-in adds. Any other address was asked for.
    function atStart() {
        const q = new URLSearchParams(location.search);
        q.delete('site');
        return location.pathname === '/' && !q.toString() && !location.hash;
    }

    // Sign-in counts as part of the launch: with the session expired, the place waits until the Dashboard opens after it.
    if (!signIn) {
        let place = null;
        try {
            if (!sessionStorage.getItem(RUN_KEY)) place = JSON.parse(localStorage.getItem(PLACE_KEY) || 'null');
            sessionStorage.setItem(RUN_KEY, '1');
        } catch { place = null; }
        // Forgotten before the page opens, and kept only while hidden: a page that crashes the app is never reopened in a loop.
        forget();
        // Left on the page that is opening (the Dashboard): only the scroll position is carried over.
        const here = !!place && place.path + place.hash === location.pathname + location.search + location.hash;
        const age = place ? Date.now() - place.at : -1;
        // One leading slash only: "//host" would leave the app.
        if (age >= 0 && age < MAX_AGE_MS && /^\/(?![\/\\])/.test(place.path) && (here || atStart())) {
            try { sessionStorage.setItem(SCROLL_KEY, JSON.stringify({ url: place.path, top: place.top })); } catch { }
            if (!here) location.replace(place.path + place.hash);
        }
    }

    document.addEventListener('visibilitychange', function () {
        if (document.visibilityState === 'hidden') save();
        else if (!signIn) forget();
    });

    // Signing out ends the visit: the next person to sign in starts on the Dashboard.
    document.addEventListener('submit', function (e) {
        if (!(e.target.getAttribute('action') || '').startsWith('/api/auth/logout')) return;
        signedOut = true;
        forget();
    }, true);
})();
