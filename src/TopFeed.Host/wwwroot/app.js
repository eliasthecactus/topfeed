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
    copy: function (text) { return navigator.clipboard.writeText(text); }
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
