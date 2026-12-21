// The documentation page (Components/Pages/Docs.razor): draws the diagrams and brings a new page to its start.
let library, count = 0, current;

function mermaid() {
    library ??= new Promise((resolve, reject) => {
        const script = document.createElement("script");
        script.src = "lib/mermaid/mermaid.min.js";
        script.onload = () => resolve(window.mermaid);
        script.onerror = () => { library = undefined; reject(new Error("The diagram library could not be loaded.")); };
        document.head.append(script);
    });
    return library;
}

const isDark = () => document.body.dataset.theme === "dark";

async function draw(article) {
    // The first time, a diagram is a code block. Its text stays on the element, to draw it again when the theme changes.
    for (const code of article.querySelectorAll("pre > code.language-mermaid")) {
        const div = document.createElement("div");
        div.className = "tf-docs-diagram";
        div.dataset.code = code.textContent;
        code.parentElement.replaceWith(div);
    }
    const diagrams = article.querySelectorAll(".tf-docs-diagram");
    if (!diagrams.length) return;
    const m = await mermaid();
    m.initialize({ startOnLoad: false, securityLevel: "strict", theme: isDark() ? "dark" : "neutral" });
    for (const div of diagrams) {
        try {
            const button = document.createElement("button");
            button.type = "button";
            button.title = "Show the diagram in full size";
            button.innerHTML = (await m.render(`tf-diagram-${++count}`, div.dataset.code)).svg;
            button.addEventListener("click", () => enlarge(button.innerHTML));
            div.replaceChildren(button);
        } catch (e) {
            console.error("Diagram", e);
            div.textContent = div.dataset.code;
        }
    }
}

/** A wide diagram is small in the column of the text: a click shows it in full size. */
function enlarge(svg) {
    const dialog = document.createElement("dialog");
    dialog.className = "tf-docs-dialog";
    dialog.setAttribute("aria-label", "Diagram. Press Escape or click to close.");
    dialog.innerHTML = svg;
    const picture = dialog.querySelector("svg");
    picture.setAttribute("width", picture.viewBox.baseVal.width);
    picture.style.maxWidth = "none";
    dialog.addEventListener("click", () => dialog.close());
    dialog.addEventListener("close", () => dialog.remove());
    document.body.append(dialog);
    dialog.showModal();
}

function toStart(article) {
    const id = decodeURIComponent(location.hash.slice(1));
    const heading = id && document.getElementById(id);
    if (heading) heading.scrollIntoView();
    else article.closest(".tf-docs").scrollIntoView();
}

export async function show(article, first) {
    current = article;
    if (!article) return;
    // Opened from the menu or the address bar without a section: the page is at its start already.
    const move = !first || location.hash;
    if (move) toStart(article);
    document.querySelector(".tf-docs-pages [aria-current]")?.scrollIntoView({ block: "nearest" });
    const before = article.offsetHeight;
    await draw(article).catch(e => console.error(e));
    // Diagrams above the section have moved it.
    if (location.hash && current === article && article.offsetHeight !== before) toStart(article);
}

let dark = isDark();
new MutationObserver(() => {
    if (dark === isDark()) return;
    dark = isDark();
    if (current?.isConnected) draw(current).catch(e => console.error(e));
}).observe(document.body, { attributes: true, attributeFilter: ["data-theme"] });
