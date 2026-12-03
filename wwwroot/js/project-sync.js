(() => {
    document.querySelector(".sync-page")?.addEventListener("click", event => {
        const link = event.target.closest("[data-sync-navigation]");
        if (link && !event.defaultPrevented && event.button === 0 &&
            !event.metaKey && !event.ctrlKey && !event.shiftKey && !event.altKey) {
            window.ProjectTrackingLoading?.show("กำลังโหลดรอบ ProjectSync…", { delay: 0 });
        }
    });

    const table = document.getElementById("sync-structure");
    if (!table?.dataset.oracleColumns) return;

    const oracleColumns = JSON.parse(table.dataset.oracleColumns)
        .map(columns => new Set(columns.map(column => column.toUpperCase())));

    const preferredDates = JSON.parse(table.dataset.oraclePreferredDates);

    for (const row of table.querySelectorAll("[data-sum-candidates]")) {
        const oracle = row.querySelector("[data-sync-oracle]");
        const value = row.querySelector("[data-sum-value]");
        const picker = row.querySelector("[data-sum-picker]");
        const options = row.querySelector("[data-sum-options]");
        const count = row.querySelector("[data-sum-count]");
        const candidates = JSON.parse(row.dataset.sumCandidates);
        const datePicker = row.querySelector("[data-date-picker]");
        const dateOptions = row.querySelector("[data-date-options]");
        const dateSummary = row.querySelector("[data-date-summary]");
        const dateCandidates = JSON.parse(row.dataset.dateCandidates);
        let chosenDate = dateOptions.dataset.savedDate ?? "";

        function updateDateSelection() {
            chosenDate = dateOptions.querySelector("input:checked")?.value ?? "";
            dateSummary.textContent = chosenDate || "เลือกคอลัมน์";
            dateSummary.title = chosenDate;
        }

        function renderDateOptions(columns, oracleIndex) {
            const preferred = preferredDates[oracleIndex];
            const available = preferred ? [preferred] :
                dateCandidates.filter(column => columns?.has(column.toUpperCase()));
            const matched = available.find(column => column.toUpperCase() === chosenDate.toUpperCase()) ?? "";
            dateOptions.replaceChildren();

            if (available.length > 0) {
                for (const column of ["", ...available]) {
                    const label = document.createElement("label");
                    label.className = "d-flex align-items-center gap-2 mb-1";
                    const radio = document.createElement("input");
                    radio.type = "radio";
                    radio.name = dateOptions.dataset.fieldName;
                    radio.value = column;
                    radio.checked = column === matched;
                    label.append(radio, document.createTextNode(column || "ทั้งตาราง (ไม่กรองวันที่)"));
                    dateOptions.append(label);
                }
            }

            datePicker.hidden = available.length === 0;
            updateDateSelection();
        }

        function updateSelection() {
            const selected = Array.from(options.querySelectorAll("input:checked"), input => input.value);
            value.value = selected.join(",");
            count.textContent = selected.length;
            count.hidden = selected.length === 0;
        }

        function renderOptions() {
            const oracleIndex = Number(oracle.value);
            const columns = oracleColumns[oracleIndex];
            renderDateOptions(columns, oracleIndex);
            const selected = new Set(value.value.split(",").map(column => column.trim().toUpperCase()));
            const available = candidates.filter(column => columns?.has(column.toUpperCase()));
            options.replaceChildren();

            for (const column of available) {
                const label = document.createElement("label");
                label.className = "d-flex align-items-center gap-2 mb-1";
                const checkbox = document.createElement("input");
                checkbox.type = "checkbox";
                checkbox.value = column;
                checkbox.checked = selected.has(column.toUpperCase());
                label.append(checkbox, document.createTextNode(column));
                options.append(label);
            }

            picker.hidden = available.length === 0;
            updateSelection();
        }

        oracle.addEventListener("change", renderOptions);
        options.addEventListener("change", updateSelection);
        dateOptions.addEventListener("change", updateDateSelection);
        renderOptions();
    }

    document.querySelector("[data-sync-preparing]")?.remove();
})();
