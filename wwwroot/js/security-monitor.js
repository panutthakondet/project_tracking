(() => {
    const panel = document.getElementById("monitor-status");
    if (panel) {
        const error = document.getElementById("monitor-refresh-error");
        const coopFilter = document.getElementById("monitor-coop-filter");
        const stateFilter = document.getElementById("monitor-state-filter");
        const noMatches = document.getElementById("monitor-no-matches");

        function filterRows() {
            const name = coopFilter.value.trim().toLocaleLowerCase();
            const state = stateFilter.value;
            let matches = 0;
            for (const row of panel.querySelectorAll("[data-monitor-coop]")) {
                row.hidden = !row.dataset.monitorCoop.toLocaleLowerCase().includes(name)
                    || (state !== "" && !row.dataset.monitorStates.split(" ").includes(state));
                if (!row.hidden) matches++;
            }
            noMatches.hidden = matches !== 0 || (name === "" && state === "");
        }

        coopFilter.addEventListener("input", filterRows);
        stateFilter.addEventListener("change", filterRows);
        async function refresh() {
            if (!document.hidden && !panel.contains(document.activeElement)) {
                try {
                    const response = await fetch(panel.dataset.statusUrl, { cache: "no-store" });
                    if (!response.ok || response.redirected) throw new Error();
                    const html = await response.text();
                    if (panel.contains(document.activeElement)) return;
                    const scrollLeft = panel.querySelector(".monitor-table-scroll")?.scrollLeft ?? 0;
                    panel.innerHTML = html;
                    const table = panel.querySelector(".monitor-table-scroll");
                    if (table) table.scrollLeft = scrollLeft;
                    filterRows();
                    error.hidden = true;
                } catch {
                    error.hidden = false;
                }
            }
        }
        async function scheduleRefresh() {
            await refresh();
            setTimeout(scheduleRefresh, 15000);
        }
        setTimeout(scheduleRefresh, 15000);
    }

    const form = document.getElementById("monitor-edit");
    if (!form) return;
    form.addEventListener("click", async event => {
        const button = event.target.closest("[data-test]");
        if (!button) return;
        const row = button.closest("[data-monitor-site]");
        const input = row.querySelector("input");
        const output = row.querySelector("[data-test-result]");
        if (!input.value || !input.reportValidity()) {
            output.textContent = "กรุณากรอก URL ก่อนทดสอบ";
            return;
        }
        button.disabled = true;
        output.textContent = "กำลังทดสอบ URL…";
        try {
            const response = await fetch(form.dataset.testUrl, {
                method: "POST",
                body: new URLSearchParams({
                    url: input.value,
                    __RequestVerificationToken: form.elements.__RequestVerificationToken.value
                })
            });
            const result = await response.json();
            output.textContent = result.detail + (result.responseMilliseconds == null ? "" : ` · ${result.responseMilliseconds} ms`);
        } catch {
            output.textContent = "ทดสอบ URL ไม่สำเร็จ";
        } finally {
            button.disabled = false;
        }
    });
})();
