// Scroll Restoration for Blazor Server
// Mobile uses .main-content as scroll container, desktop uses .page-content

(function() {
    const scrollPositions = new Map();
    let isPopState = false;
    // A page's own deep-link landing (a ?result= row, a chart link) ran since the last Back or Forward.
    let landedSincePopState = false;

    // Detect back/forward navigation
    window.addEventListener('popstate', function() {
        isPopState = true;
        landedSincePopState = false;
    });

    // Reads the layout, never innerWidth: while an iPad turns, innerWidth still has the old width after the layout has
    // changed, and the scroller left behind then passed for the one in use, at 0.
    function getScrollContainer() {
        const main = document.querySelector('.main-content');
        if (!main || getComputedStyle(main).overflowY === 'auto') return main;
        return document.querySelector('.page-content');
    }

    // Reload carry-over. The browser's own restore only covers the window, and the window is not
    // the scroller here, so a reload (or an OS-discarded tab coming back) would land at the top.
    const RELOAD_KEY = 'no.scrollOnReload';
    const RESTORE_WINDOW_MS = 8000;
    const HANDOVER_WINDOW_MS = 1500;

    function currentUrl() {
        return location.pathname + location.search;
    }

    function saveForReload() {
        const container = getScrollContainer();
        if (!container) return;
        try {
            sessionStorage.setItem(RELOAD_KEY, JSON.stringify({ url: currentUrl(), top: position() }));
        } catch { /* storage unavailable: reload lands at the top, as before */ }
    }

    function clearForReload() {
        try { sessionStorage.removeItem(RELOAD_KEY); } catch { }
    }

    // Saved on hide, because a mobile OS can discard a backgrounded tab and reload it with no
    // chance to run anything first. Cleared on return: a live page has nothing to carry over.
    // A live page can still have lost its place: iPadOS lays an app being left out in the other orientation and back,
    // before it reports hidden, which changes scroller (see carryAcross). So the position is put back on return.
    let leftAt = null;
    document.addEventListener('visibilitychange', function() {
        if (document.visibilityState === 'hidden') {
            leftAt = { url: currentUrl(), top: position() };
            saveForReload();
            return;
        }
        clearForReload();
        const left = leftAt;
        leftAt = null;
        if (left && left.top > 0 && left.url === currentUrl()) reapplyScrollTop(left.top, false, HANDOVER_WINDOW_MS);
    });

    function restoreAfterReload() {
        let saved = null;
        try {
            saved = JSON.parse(sessionStorage.getItem(RELOAD_KEY) || 'null');
            sessionStorage.removeItem(RELOAD_KEY);
        } catch { return; }
        if (!saved || saved.url !== currentUrl() || !(saved.top > 0)) return;
        reapplyScrollTop(saved.top);
    }

    // Keep re-applying a scroll position: data loads in after first paint (and on a reload the
    // interactive render replaces the prerendered scroller, which resets it to 0), so a page still
    // short of the target clamps one assignment. Any touch, wheel or key hands it back, and so does
    // the next navigation (savePosition). Not a change of the address bar: multi-site re-stamps
    // ?site= into it right after every navigation, which would stop this before the page loads.
    // follow: Back's restore. The page tracks down as content arrives instead of waiting at the top for
    // the target to exist, which on a tab that reloads its data (ISP Health) jumped seconds later.
    let stopReapply = null;
    let reapplyTarget = 0;

    // Where the page is, or is being put back to: hidden or reloaded again mid-restore, the target is the real place.
    function position() {
        if (stopReapply) return reapplyTarget;
        const container = getScrollContainer();
        if (!container) return 0;
        // Past the breakpoint, but carryAcross has not run yet: this scroller never held the place.
        return placeIn && placeIn.isConnected && container !== placeIn ? place : container.scrollTop;
    }

    // Crossing 1024 px (an iPad rotated, a window resized) swaps the scroller: the one left drops to 0 and the other
    // starts at 0. The last place in the scroller in use is remembered, and carried to the one that takes over.
    let place = 0;
    let placeIn = getScrollContainer();
    document.addEventListener('scroll', function(e) {
        const container = getScrollContainer();
        // The scroller left behind reports its drop to 0 after the swap: not where the reader is.
        if (e.target !== container || stopReapply || (placeIn && placeIn !== container && placeIn.isConnected)) return;
        place = container.scrollTop;
        placeIn = container;
    }, { capture: true, passive: true });

    function carryAcross() {
        const container = getScrollContainer();
        if (!container || container === placeIn) return;
        const target = position();
        placeIn = container;
        place = target;
        // It can still hold a place from the last time it was in use.
        container.scrollTop = target;
        if (target > 0) reapplyScrollTop(target, false, HANDOVER_WINDOW_MS);
    }
    window.addEventListener('resize', carryAcross);

    function reapplyScrollTop(target, follow, windowMs = RESTORE_WINDOW_MS) {
        if (stopReapply) stopReapply();
        const started = Date.now();
        const events = ['touchstart', 'wheel', 'pointerdown', 'keydown'];
        let timer = null;
        let appliedTo = getScrollContainer();
        function stop() {
            clearInterval(timer);
            events.forEach(function(e) { window.removeEventListener(e, stop, true); });
            if (stopReapply === stop) stopReapply = null;
            // Stopped after the layout changed scroller, before carryAcross ran: the new one is still at 0, so keep the target.
            placeIn = appliedTo;
            place = appliedTo && appliedTo === getScrollContainer() ? appliedTo.scrollTop : target;
        }
        stopReapply = stop;
        reapplyTarget = target;
        events.forEach(function(e) { window.addEventListener(e, stop, { capture: true, passive: true }); });
        timer = setInterval(function() {
            const container = getScrollContainer();
            const done = Date.now() - started >= windowMs;
            if (container) {
                appliedTo = container;
                const max = container.scrollHeight - container.clientHeight;
                // Short of the target, wait for content; at the deadline take the closest point.
                if ((max >= target || done || follow) && Math.abs(container.scrollTop - Math.min(target, max)) > 2) {
                    container.scrollTop = Math.min(target, max);
                }
            }
            if (done) stop();
        }, 100);
    }

    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', restoreAfterReload);
    else restoreAfterReload();

    // Called from C# before navigation
    window.scrollRestoration = {
        // The box that actually scrolls the page, for anything else that needs to move or measure
        // it. Exposed rather than duplicated: the window is NOT the scroller here, and code that
        // assumes it is fails silently - window.scrollBy simply moves nothing.
        container: getScrollContainer,
        position: position,

        // Reload the page and put the scroller back where it was. For recovery reloads (a dead
        // circuit), where the user did not ask to leave their place.
        reload: function() {
            saveForReload();
            location.reload();
        },

        savePosition: function(path) {
            leftAt = null;
            if (stopReapply) stopReapply();
            const container = getScrollContainer();
            if (container) {
                scrollPositions.set(path, container.scrollTop);
            }
        },

        // Called from C# after a query-only navigation (a tab switch). Only Back or Forward moves the
        // page: it returns to where that tab was left. Any other query change leaves the scroll alone.
        // Called by the landing helpers (noHighlight, noLandOnRow, noLandOnChart, noTabScroll) as they scroll: a
        // URL that names something to land on wins over the remembered position, on Back as on a click.
        yieldToLanding: function() {
            landedSincePopState = true;
            leftAt = null;
            if (stopReapply) stopReapply();
        },

        restoreIfPopState: function(url) {
            if (!isPopState) return;
            isPopState = false;
            if (landedSincePopState) return;
            var container = getScrollContainer();
            var saved = scrollPositions.get(url);
            if (!container || saved === undefined) return;
            container.scrollTop = saved;
            if (saved > 0) reapplyScrollTop(saved, true);
        },

        // Called from C# after navigation
        restoreOrScrollToTop: function(path) {
            var container = getScrollContainer();
            if (!container) return;
            var hasFragment = !!window.location.hash;

            if (isPopState) {
                isPopState = false;
                if (landedSincePopState) return;
                var saved = scrollPositions.get(path);
                container.scrollTop = saved !== undefined ? saved : 0;
                // The page coming back loads its data again, so it is often too short to hold the position yet.
                if (saved > 0) reapplyScrollTop(saved, true);
                isPopState = false;
                return;
            }

            if (hasFragment) {
                // Fragment navigation: hide nav bar, no scroll padding, then scroll to element
                if (window.__setScrollState) window.__setScrollState(true);
                var el = document.getElementById(window.location.hash.substring(1));
                if (el) {
                    requestAnimationFrame(function() {
                        el.scrollIntoView({ behavior: 'instant', block: 'start' });
                    });
                }
            } else {
                // Page navigation: show nav bar, scroll to top
                if (window.__setScrollState) window.__setScrollState(false);
                container.scrollTop = 0;
            }
        }
    };
})();
