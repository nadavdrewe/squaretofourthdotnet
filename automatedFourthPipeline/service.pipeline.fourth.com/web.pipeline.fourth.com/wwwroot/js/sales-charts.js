(() => {
    const root = document.querySelector(".trend[data-series]");
    if (!root) return;
    const series = JSON.parse(root.dataset.series);
    const body = root.querySelector(".plot-body");
    const note = root.querySelector(".plot-note");
    const metric = root.querySelector("#measure");
    const group = root.querySelector("#group");
    const view = root.querySelector("#visual");
    const inspect = root.querySelector("#inspect");
    const controls = root.querySelector(".inspect-day");
    const openDay = root.querySelector(".open-day");
    const hint = root.querySelector(".chart-hint");
    const gbp = new Intl.NumberFormat("en-GB", {style:"currency", currency:"GBP"});
    const count = new Intl.NumberFormat("en-GB", {maximumFractionDigits:9});
    function element(tag, cls, text) {
        const node = document.createElement(tag);
        node.className = cls;
        if (text != null) node.textContent = text;
        return node;
    }
    function draw() {
        const key = metric.value;
        const format = ["orders","payments","count","items","basket"].includes(key) ? count : gbp;
        const byStore = group?.value === "stores";
        const rows = series[byStore ? "stores" : "days"].map(p => ({...p, value:p.values?.[key]}));
        if (byStore) rows.sort((a,b) => (b.value ?? -Infinity) - (a.value ?? -Infinity));
        const valid = rows.filter(p => p.value != null);
        const low = Math.min(0,...valid.map(p => p.value));
        const high = Math.max(0,...valid.map(p => p.value));
        const span = high - low || 1;
        const baseline = -100 * low / span;
        const label = metric.selectedOptions[0].text;
        const amount = p => p.value == null ? "—" : format.format(p.value);
        const detail = p => p.label + " · " + label + ": " + amount(p) + " · " +
            p.known + "/" + p.nights + " store nights verified";
        const peak = valid.reduce((best,p) => !best || p.value > best.value ? p : best, null);
        const summary = !peak ? "No available values for this measure" :
            (valid.length === 1 ? "" : "Highest: ") + detail(peak);
        note.textContent = summary;
        controls.hidden = true;
        hint.hidden = view.value === "list";
        body.replaceChildren();
        if (view.value === "list") {
            const table = element("table","trend-table");
            const heading = table.createTHead().insertRow();
            for (const name of [byStore ? "Store" : "Date", label, "Verified nights"])
                heading.append(element("th","",name));
            const grid = table.createTBody();
            for (const p of rows) {
                const row = grid.insertRow();
                const link = element("a","",p.label);
                link.href = p.url;
                row.insertCell().append(link);
                row.insertCell().textContent = amount(p);
                row.insertCell().textContent = p.known + "/" + p.nights;
            }
            body.append(table);
            return;
        }
        const compact = !byStore && rows.length * 87 > body.clientWidth;
        const plot = element("div","trend-bars" + (compact ? " compact" : "") + (byStore ? " ranked" : ""));
        const stride = Math.max(1,Math.ceil(rows.length / Math.max(2, Math.floor(body.clientWidth / 65))));
        plot.style.setProperty("--zero",baseline+"%");
        inspect.replaceChildren();
        function selectDay(i) {
            const p = rows[i];
            inspect.selectedIndex = i;
            note.textContent = detail(p);
            openDay.href = p.url;
            plot.querySelector(".selected")?.classList.remove("selected");
            plot.children[i].classList.add("selected");
        }
        for (const [i,p] of rows.entries()) {
            const link = element(compact ? "button" : "a","trend-point");
            if (compact) link.type = "button";
            else link.href = p.url;
            link.setAttribute("aria-label", detail(p));
            link.title = detail(p);
            const track = element("span","trend-track");
            if (p.value == null) {
                if (compact) track.append(element("span","unavailable","—"));
            } else {
                const bar = element("span","bar");
                if (p.value < 0) bar.classList.add("negative");
                if (p.known < p.nights) bar.classList.add("incomplete");
                if (!p.value) bar.classList.add("zero");
                bar.style[byStore ? "left" : "bottom"] = (baseline + Math.min(0,p.value) * 100 / span) + "%";
                bar.style[byStore ? "width" : "height"] = Math.abs(p.value) * 100 / span + "%";
                track.append(bar);
            }
            const tick = !compact || i === rows.length - 1 || (i % stride === 0 && rows.length - 1 - i >= stride);
            link.append(element("span","trend-value",amount(p)), track, element("span","trend-label",tick ? p.label : ""));
            if (compact) {
                inspect.append(element("option","",p.label + " · " + amount(p)));
                link.addEventListener("click",() => selectDay(i));
                link.addEventListener("keydown",event => {
                    if (!["ArrowLeft","ArrowRight"].includes(event.key)) return;
                    event.preventDefault();
                    const next = i + (event.key === "ArrowRight" ? 1 : -1);
                    if (plot.children[next]) {
                        plot.children[next].focus();
                        selectDay(next);
                    }
                });
            } else {
                for (const event of ["focus","mouseenter"]) link.addEventListener(event,() => note.textContent = detail(p));
                for (const event of ["blur","mouseleave"]) link.addEventListener(event,() => note.textContent = summary);
            }
            plot.append(link);
        }
        body.append(plot);
        if (compact) {
            controls.hidden = false;
            inspect.onchange = () => selectDay(inspect.selectedIndex);
            selectDay(peak ? rows.indexOf(peak) : 0);
        }
        hint.textContent = (compact ? "Select a date to inspect it." : "Select a bar to open its history.") +
            " Stripes indicate partial coverage. A dash means unavailable.";
    }
    root.hidden = false;
    root.addEventListener("change",event => { if (event.target !== inspect) draw(); });
    let width = body.clientWidth;
    new ResizeObserver(() => {
        if (width !== body.clientWidth) { width = body.clientWidth; draw(); }
    }).observe(root);
    draw();
})();
