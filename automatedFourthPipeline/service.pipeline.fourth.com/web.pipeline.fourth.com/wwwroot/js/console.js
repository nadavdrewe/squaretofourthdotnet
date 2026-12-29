(() => {
    "use strict";
    const sidebar = document.getElementById("sidebar");
    const toggle = document.querySelector("[data-nav-toggle]");
    const compact = matchMedia("(max-width: 991px)");
    function showNav(open) {
        sidebar.hidden = !open;
        toggle.setAttribute("aria-expanded", String(open));
    }
    showNav(!compact.matches);
    compact.addEventListener("change", () => showNav(!compact.matches));
    toggle.addEventListener("click", () => showNav(sidebar.hidden));
    document.addEventListener("keydown", e => {
        if (e.key === "Escape" && compact.matches && !sidebar.hidden) {
            showNav(false);
            toggle.focus();
        }
    });
    document.addEventListener("click", e => {
        if (compact.matches && !sidebar.contains(e.target) && !toggle.contains(e.target)) showNav(false);
    });
    document.addEventListener("focusin", e => {
        if (compact.matches && e.target.closest("main")) showNav(false);
    });
    const links = [...sidebar.querySelectorAll("a:not([data-toggle])")];
    const path = value => value.replace(/\/$/, "").toLowerCase();
    const current = links.find(a => path(a.pathname) === path(location.pathname))
        || links.find(a => path(a.pathname).endsWith("/" + document.body.dataset.section.toLowerCase()));
    if (current) {
        current.setAttribute("aria-current", "page");
        const group = current.closest(".collapse");
        if (group) {
            group.classList.add("show");
            group.previousElementSibling.setAttribute("aria-expanded", "true");
        }
    }
    const search = document.querySelector(".sf-search");
    if (search) {
        const input = search.querySelector("input");
        const records = [...document.querySelectorAll("[data-record]")];
        const entries = records.map(node => [node, (node.dataset.record || node.cells[0].textContent).toLowerCase()]);
        const filter = () => {
            const query = input.value.trim().toLowerCase();
            let count = 0;
            for (const [node, value] of entries) {
                node.hidden = !value.includes(query);
                if (!node.hidden) count++;
            }
            search.querySelector("[role=status]").textContent = count ? count + " of " + entries.length + " shown" : "No matches. Clear search to show all.";
        };
        input.addEventListener("input", filter);
        search.querySelector("button").addEventListener("click", () => { input.value = ""; filter(); input.focus(); });
        search.hidden = false;
        filter();
    }
    document.querySelectorAll(".content-wrapper table.table").forEach(table => {
        if (table.closest(".table-responsive, .sf-table-wrap, .dataTables_wrapper") || table.id) return;
        const wrap = document.createElement("div");
        wrap.className = "table-responsive";
        table.before(wrap);
        wrap.append(table);
    });
    const file = document.getElementById("transactions");
    const confirm = document.getElementById("confirmScope");
    if (file && confirm) {
        confirm.addEventListener("invalid", () => {
            const panel = confirm.closest("details");
            if (panel) panel.open = true;
        });
        const update = () => { confirm.required = file.files.length > 0; };
        file.addEventListener("change", () => { confirm.checked = false; update(); });
        update();
    }
})();
