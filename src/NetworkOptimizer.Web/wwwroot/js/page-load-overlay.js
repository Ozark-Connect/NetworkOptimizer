// The loading overlay over the content area while the next page loads. The server prepares a page before it
// draws anything, so the old page would sit there looking frozen; only the browser can show that wait.
// Starts when the address moves to another path, ends when MainLayout marks the new page as drawn (data-page).
(function () {
    'use strict';

    const SHOW_AFTER_MS = 300;    // quick pages never flash it
    const GIVE_UP_MS = 30000;     // a page that never draws must not leave the content covered

    let path = location.pathname;
    let pending = null;           // { showTimer, endTimer, poll, observer }
    let overlay = null;

    const content = () => document.querySelector('.main-content .content[data-page]');

    // The visible part of the content area: below the top bar, beside the menu, inside the window.
    function place() {
        const area = overlay && document.querySelector('.page-content')?.getBoundingClientRect();
        if (!area) return;
        const bar = document.querySelector('.top-bar')?.getBoundingClientRect();
        const top = Math.max(area.top, bar ? bar.bottom : 0, 0);
        const left = Math.max(area.left, 0);
        overlay.style.top = top + 'px';
        overlay.style.left = left + 'px';
        overlay.style.width = Math.max(0, Math.min(area.right, innerWidth) - left) + 'px';
        overlay.style.height = Math.max(0, Math.min(area.bottom, innerHeight) - top) + 'px';
    }

    function show() {
        if (!pending || overlay) return;
        overlay = document.createElement('div');
        overlay.className = 'page-load-overlay';
        overlay.setAttribute('role', 'status');
        overlay.setAttribute('aria-label', 'Loading');
        overlay.innerHTML = '<div class="spinner"></div>';
        document.body.appendChild(overlay);
        place();
    }

    function end() {
        if (pending) {
            clearTimeout(pending.showTimer);
            clearTimeout(pending.endTimer);
            clearInterval(pending.poll);
            pending.observer.disconnect();
            pending = null;
        }
        overlay?.remove();
        overlay = null;
    }

    // The same page however it is spelled: the server and the address bar can escape a path differently.
    // Never decodeURI: it leaves %3A alone, so a device page's MAC never matched and the overlay stayed.
    function samePage(a, b) {
        const plain = p => { try { p = decodeURIComponent(p); } catch { } return p.replace(/\/+$/, '').toLowerCase(); };
        return plain(a) === plain(b);
    }

    // Drawn: the layout names the page in the address bar (not one clicked away from while it loaded), and that
    // page has put something there. A page still being authorized leaves the content empty.
    function drawn() {
        const el = content();
        if (!el) return true;   // a page with another layout, such as sign-in
        if (document.querySelector('#components-reconnect-modal[class*="components-reconnect-"]:not(.components-reconnect-hide)')) return true;
        return samePage(el.dataset.page, location.pathname)
            && Array.from(el.children).some(c => c.id !== 'no-display-tz' && !c.classList.contains('page-back-float'));
    }

    function check() {
        if (pending && drawn()) end();
    }

    function begin() {
        const el = content();
        end();
        if (!el) return;   // sign-in and other pages without the layout
        const observer = new MutationObserver(check);
        pending = {
            showTimer: setTimeout(show, SHOW_AFTER_MS),
            endTimer: setTimeout(end, GIVE_UP_MS),
            // The observer sees this layout only; leaving it, or losing the connection, is caught here.
            poll: setInterval(check, 250),
            observer: observer
        };
        observer.observe(el, { attributes: true, attributeFilter: ['data-page'], childList: true });
        check();           // back to the page still on screen
    }

    function moved() {
        const same = samePage(location.pathname, path);
        path = location.pathname;
        if (same) return;   // a tab, a filter, or the same address escaped another way: the page stays
        begin();
    }

    ['pushState', 'replaceState'].forEach(function (name) {
        const original = history[name];
        history[name] = function () {
            const result = original.apply(this, arguments);
            moved();
            return result;
        };
    });
    window.addEventListener('popstate', moved);
    window.addEventListener('resize', place);
})();
