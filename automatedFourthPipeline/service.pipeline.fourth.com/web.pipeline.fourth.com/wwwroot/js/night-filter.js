(() => {
    const range = document.querySelector("#sales-range");
    if (range) {
        const {from, until} = range.elements;
        const validate = () => {
            const difference = until.valueAsNumber - from.valueAsNumber;
            until.setCustomValidity(difference < 0 ? "Choose an end date on or after the start date."
                : difference > 30 * 86400000 ? "Select up to 31 days, including both dates." : "");
        };
        range.addEventListener("input", validate);
        validate();
    }
    const panel = document.querySelector(".night-tools");
    if (!panel) return;
    const select = panel.querySelector("#night-status");
    const activity = panel.querySelector("#night-activity");
    const sort = panel.querySelector("#night-sort");
    const body = document.querySelector(".history tbody");
    const nights = Array.from(body.rows, row => ({
        row, figures: row.dataset.figures ? JSON.parse(row.dataset.figures) : null
    }));
    function matches(figures) {
        if (!activity.value) return true;
        if (!figures) return false;
        if (activity.value === "negative") return figures.net < 0;
        if (activity.value === "free") return figures.free;
        return figures[activity.value] > 0;
    }
    function filter() {
        let count = 0;
        const ordered = sort.value ? [...nights].sort((a,b) =>
            (b.figures?.[sort.value] ?? -Infinity) - (a.figures?.[sort.value] ?? -Infinity)) : nights;
        for (const {row,figures} of ordered) {
            row.hidden = (!!select.value && row.dataset.night !== select.value) || !matches(figures);
            if (!row.hidden) count++;
            body.append(row);
        }
        panel.querySelector("[role=status]").textContent = count
            ? count + " of " + nights.length + " nights on this page · list filters do not change the totals above"
            : "No matches on this page. Reset the list or try another date range.";
    }
    panel.hidden = false;
    panel.addEventListener("change", filter);
    panel.querySelector("#reset-nights").addEventListener("click", () => {
        select.value = activity.value = sort.value = "";
        filter();
    });
    filter();
})();
