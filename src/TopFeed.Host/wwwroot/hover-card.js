// The card with the most important details that opens when the mouse rests on a device, a product or a source. Loaded by
// Components/App.razor. Every link to the page of a device or product has one, without doing anything for it; something else
// gets one with data-tf-card="device/<id>", "software/<id>" or "source/<device>/<source>". The server makes the card
// (Card/HoverCardEndpoints.cs) when it is asked for, so a list is not slower for it.
(function () {
    if (!HTMLElement.prototype.showPopover) return; // an old browser: the links work as they always did
    const openAfter = 300, nextAfter = 120, closeAfter = 250, keepFor = 15000, edge = 8;
    const page = /^\/(inventory|software)\/([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})$/i;
    const known = new Map();
    let card = null, owner = null, wanted = null, described = false, opening = null, closing = null, watch = null;

    /** Which card an element has; null: none. */
    function addressOf(el) {
        const own = el.getAttribute("data-tf-card");
        if (own) return own;
        const link = el.href && el.origin === location.origin ? page.exec(el.pathname) : null;
        // Not for the page that is open, and not in the search, which has a list of its own to choose from.
        if (!link || el.pathname === location.pathname || el.closest("#tf-find")) return null;
        return link[1].toLowerCase() === "inventory" ? "device/" + link[2] : "software/" + link[2] + el.search;
    }
    function find(el) {
        const t = el && el.closest ? el.closest("a[href],[data-tf-card]") : null;
        return t && addressOf(t) ? t : null;
    }

    function load(address) {
        const before = known.get(address);
        if (before && Date.now() - before.at < keepFor) return before.html;
        // No answer, not found or signed out: there is no card then, and nothing to say about it.
        const html = fetch("hover/" + address, { cache: "no-store", redirect: "error", signal: AbortSignal.timeout(10000) })
            .then(r => r.ok ? r.text() : null).catch(() => null);
        if (known.size > 100) known.clear();
        known.set(address, { at: Date.now(), html });
        html.then(text => { if (text === null) known.delete(address); });
        return html;
    }

    function place(target) {
        const r = target.getClientRects()[0] || target.getBoundingClientRect(), w = card.offsetWidth, h = card.offsetHeight;
        const within = (at, size, room) => Math.max(edge, Math.min(at, room - size - edge));
        let left = r.right + 12, top = r.top - 12;
        if (left + w > innerWidth - edge) {
            // No room beside it: below, or above when there is more room.
            left = r.left;
            top = r.bottom + 6 + h <= innerHeight - edge || r.top < innerHeight - r.bottom ? r.bottom + 6 : r.top - h - 6;
        }
        card.style.left = within(left, w, innerWidth) + "px";
        card.style.top = within(top, h, innerHeight) + "px";
    }

    async function show(target) {
        opening = null;
        wanted = target;
        const html = await load(addressOf(target));
        if (wanted !== target) return; // the mouse went on meanwhile
        hide();
        if (html === null || !target.isConnected) return;
        if (!card) {
            card = document.createElement("div");
            card.id = "tf-hover";
            card.className = "tf-hover";
            card.setAttribute("role", "tooltip");
            card.setAttribute("popover", "manual");
        }
        // While a panel is open, the browser lets nobody reach what is outside of it.
        const parent = target.closest("dialog,fluent-dialog,fluent-drawer") || document.body;
        if (card.parentNode !== parent) parent.appendChild(card);
        card.innerHTML = html; // made and encoded by TopFeed
        card.scrollTop = 0;
        card.showPopover();
        owner = wanted = target;
        place(target);
        if (!target.hasAttribute("aria-describedby")) { target.setAttribute("aria-describedby", card.id); described = true; }
        // The element can vanish under the mouse (a new page, a re-render, another tab): the card goes with it.
        watch = setInterval(() => { if (!owner || !owner.getClientRects().length) hide(); }, 250);
    }
    function stop(timer) { clearTimeout(timer); return null; }
    /** Takes the card away. The next one, for an element the mouse is on already, still comes. */
    function hide() {
        closing = stop(closing);
        clearInterval(watch);
        if (card && card.isConnected && card.matches(":popover-open")) card.hidePopover();
        if (owner && described) owner.removeAttribute("aria-describedby");
        if (wanted === owner) wanted = null;
        owner = null;
        described = false;
    }
    function close() {
        opening = stop(opening);
        wanted = null;
        hide();
    }
    const plan = target => { opening = stop(opening); opening = setTimeout(() => show(target), owner ? nextAfter : openAfter); };
    const leave = () => {
        opening = stop(opening);
        wanted = owner;
        if (owner && !closing) closing = setTimeout(hide, closeAfter);
    };
    const inCard = el => card !== null && card.contains(el);

    document.addEventListener("pointerover", e => {
        // A finger does not rest on anything, and someone who selects text in the card can leave it.
        if (e.pointerType === "touch" || e.buttons) return;
        const t = find(e.target);
        if (owner && (t === owner || inCard(e.target))) {
            opening = stop(opening);
            closing = stop(closing);
            wanted = owner;
            return;
        }
        leave();
        if (t) plan(t);
    });
    document.addEventListener("pointerout", e => { if (!e.relatedTarget && !e.buttons) leave(); });
    document.addEventListener("pointerdown", e => { if (!inCard(e.target)) close(); });
    document.addEventListener("focusin", e => {
        const t = find(e.target);
        if (t && t !== owner && e.target.matches(":focus-visible")) plan(t);
    });
    document.addEventListener("focusout", e => {
        const t = find(e.target);
        if (t && (t === owner || !owner) && !inCard(e.relatedTarget)) close();
    });
    // Before the panel the card is in: Escape closes one after the other.
    window.addEventListener("keydown", e => {
        if (e.key !== "Escape") return;
        const shown = owner !== null;
        close();
        if (shown) { e.preventDefault(); e.stopPropagation(); }
    }, true);
    window.addEventListener("scroll", e => { if (!inCard(e.target)) close(); }, true);
    window.addEventListener("resize", close);
})();
