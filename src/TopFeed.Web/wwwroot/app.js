// Loaded by Components/App.razor. A file, not inline: the content policy (Security/SecurityHeaders.cs) allows no inline script.
window.topFeed = {
    save: function (fileName, blob) {
        const a = document.createElement("a");
        a.href = URL.createObjectURL(blob);
        a.download = fileName;
        document.body.appendChild(a);
        a.click();
        a.remove();
        setTimeout(() => URL.revokeObjectURL(a.href), 1000);
    },
    download: function (fileName, content, contentType) {
        window.topFeed.save(fileName, new Blob([content], { type: contentType || "text/csv" }));
    },
    // Large exports: the server sends the file in pieces. Returns at once so the call does not time out.
    downloadStream: function (fileName, streamRef, contentType) {
        streamRef.arrayBuffer()
            .then(buffer => window.topFeed.save(fileName, new Blob([buffer], { type: contentType || "text/csv" })))
            .catch(e => console.error("Download failed", e));
    },
    copy: function (text) { return navigator.clipboard.writeText(text); },
    // As which address TopFeed sees this browser, as JSON; null when it does not let it in.
    sender: function () {
        return fetch("network-access/sender", { cache: "no-store", redirect: "error", signal: AbortSignal.timeout(10000) })
            .then(r => r.ok ? r.text() : null)
            .catch(() => null);
    }
};

// Tooltips: every element with a title shows it in a styled bubble, sooner than the browser does and also on
// keyboard focus. The title is taken off while the bubble shows (so the browser does not show it twice) and put
// back afterwards, so Blazor's view of the page stays right.
(function () {
    let tip = null, owner = null, timer = null, watch = null, described = false;
    function bubble() {
        if (!tip) {
            tip = document.createElement("div");
            tip.className = "tf-tip";
            tip.id = "tf-tip";
            tip.setAttribute("role", "tooltip");
            document.body.appendChild(tip);
        }
        return tip;
    }
    function place(target) {
        const r = target.getBoundingClientRect(), t = bubble(), m = 8;
        const w = t.offsetWidth, h = t.offsetHeight;
        let top = r.bottom + 6;
        if (top + h > window.innerHeight - m) top = Math.max(m, r.top - h - 6);
        let left = r.left + r.width / 2 - w / 2;
        left = Math.min(Math.max(m, left), window.innerWidth - w - m);
        t.style.top = top + "px";
        t.style.left = left + "px";
    }
    function show(target) {
        const text = target.getAttribute("title");
        if (!text || !target.isConnected) return;
        hide();
        owner = target;
        target.dataset.tfTitle = text;
        target.removeAttribute("title");
        if (!target.hasAttribute("aria-describedby")) { target.setAttribute("aria-describedby", "tf-tip"); described = true; }
        const t = bubble();
        t.textContent = text;
        t.style.display = "block";
        place(target);
        // The element can vanish under the mouse (a new page, a re-render): the bubble goes with it.
        watch = setInterval(() => { if (!owner || !owner.isConnected) hide(); }, 250);
    }
    function hide() {
        clearTimeout(timer);
        clearInterval(watch);
        if (owner) {
            if (owner.dataset.tfTitle !== undefined) {
                if (!owner.hasAttribute("title")) owner.setAttribute("title", owner.dataset.tfTitle);
                delete owner.dataset.tfTitle;
            }
            if (described) owner.removeAttribute("aria-describedby");
        }
        owner = null;
        described = false;
        if (tip) tip.style.display = "none";
    }
    const find = el => el && el.closest ? el.closest("[title],[data-tf-title]") : null;
    document.addEventListener("mouseover", e => {
        const t = find(e.target);
        if (t && t === owner) return;
        hide();
        if (t && t.getAttribute("title")) timer = setTimeout(() => show(t), 300);
    });
    document.addEventListener("mouseout", e => { if (!e.relatedTarget) hide(); });
    document.addEventListener("focusin", e => {
        const t = find(e.target);
        if (t && t !== owner && t.getAttribute("title") && e.target.matches(":focus-visible")) show(t);
    });
    document.addEventListener("focusout", hide);
    document.addEventListener("mousedown", hide);
    document.addEventListener("keydown", e => { if (e.key === "Escape") hide(); });
    window.addEventListener("scroll", hide, true);
})();

// The search in the header (Components/Layout/SearchBox.razor). It opens here, without asking the server, so the first
// letters are not lost. The server fills in the results; choosing one of them happens here again.
(function () {
    const mac = /Mac|iPhone|iPad/.test(navigator.platform);
    if (mac) document.documentElement.classList.add("tf-mac");
    const box = () => document.getElementById("tf-find");
    const text = () => document.getElementById("tf-find-text");
    const hits = () => document.getElementById("tf-find-hits");
    const options = () => Array.from(hits().querySelectorAll("a[role=option]"));
    const watched = new WeakSet();
    let waiting = false;

    function choose(option, scroll) {
        for (const o of options()) if (o !== option && o.getAttribute("aria-selected") !== "false") o.setAttribute("aria-selected", "false");
        if (!option) { text().removeAttribute("aria-activedescendant"); return; }
        option.setAttribute("aria-selected", "true");
        text().setAttribute("aria-activedescendant", option.id);
        if (scroll) option.scrollIntoView({ block: "nearest" });
    }
    const chosen = () => options().find(o => o.getAttribute("aria-selected") === "true");
    // The results on the screen belong to what is typed.
    const current = () => hits().dataset.query === text().value.trim();

    function follow(option) {
        waiting = false;
        if (!option) return;
        // The address is open already, with its panel closed perhaps: only loading it again shows it again.
        if (option.href === location.href) location.reload();
        else option.click();
    }
    function results() {
        choose(options()[0], false);
        hits().scrollTop = 0;
        if (waiting && current()) follow(options()[0]);
    }
    function open() {
        const dialog = box();
        if (!dialog || dialog.open) return;
        if (!watched.has(dialog)) {
            watched.add(dialog);
            new MutationObserver(results).observe(hits(), { subtree: true, childList: true, characterData: true, attributes: true, attributeFilter: ["href", "data-query"] });
            dialog.addEventListener("close", () => { waiting = false; });
        }
        dialog.showModal();
        text().focus();
        text().select();
        // What was found the last time is still there; it can have changed since.
        if (text().value.trim()) text().dispatchEvent(new Event("input", { bubbles: true }));
        else choose(options()[0], false);
    }

    document.addEventListener("keydown", e => {
        if ((mac ? e.metaKey && !e.ctrlKey : e.ctrlKey && !e.metaKey) && !e.altKey && !e.shiftKey && e.key.toLowerCase() === "k" && box()) {
            e.preventDefault();
            if (box().open) box().close();
            else open();
            return;
        }
        // While an input method composes a character, its keys are not for the list.
        if (!box() || !box().open || e.target !== text() || e.isComposing) return;
        if (e.key === "ArrowDown" || e.key === "ArrowUp") {
            e.preventDefault();
            const all = options(), at = all.indexOf(chosen());
            if (all.length) choose(all[(at + (e.key === "ArrowDown" ? 1 : at < 0 ? 0 : -1) + all.length) % all.length], true);
        } else if (e.key === "Enter") {
            e.preventDefault();
            if (current()) follow(chosen());
            else if (text().value.trim().length > 1) waiting = true;
        }
    });
    document.addEventListener("input", e => { if (e.target === text()) waiting = false; });
    document.addEventListener("click", e => {
        if (!e.target.closest) return;
        if (e.target.closest("[data-tf-find]")) open();
        const dialog = box();
        if (!dialog || !dialog.open) return;
        // Outside the box is the dialog itself. A result opened in a new tab leaves the list as it is.
        const link = e.target.closest("#tf-find a");
        if (e.target === dialog || e.target.closest("[data-tf-find-close]") || (link && !e.ctrlKey && !e.metaKey && !e.shiftKey)) dialog.close();
    });
    document.addEventListener("mousemove", e => {
        const option = e.target.closest && e.target.closest("#tf-find a[role=option]");
        if (option && option !== chosen()) choose(option, false);
    });
})();
