(() => {
    document.querySelector(".sync-page")?.addEventListener("click", event => {
        const link = event.target.closest("[data-sync-navigation]");
        if (link && !event.defaultPrevented && event.button === 0 &&
            !event.metaKey && !event.ctrlKey && !event.shiftKey && !event.altKey) {
            window.ProjectTrackingLoading?.show("กำลังโหลดรอบ ProjectSync…");
        }
    });

    const table = document.getElementById("sync-structure");
    if (!table?.dataset.oracleColumns) return;

    const oracleColumns = JSON.parse(table.dataset.oracleColumns)
        .map(columns => new Set(columns.map(column => column.toUpperCase())));
    const preferredDates = JSON.parse(table.dataset.oraclePreferredDates);

    function renderChoices(container, columns, checkedColumns, radioName) {
        const fragment = document.createDocumentFragment();
        const isRadio = Boolean(radioName);
        for (const column of columns) {
            const label = document.createElement("label");
            label.className = "d-flex align-items-center gap-2 mb-1";
            const input = document.createElement("input");
            input.type = isRadio ? "radio" : "checkbox";
            if (isRadio) input.name = radioName;
            input.value = column;
            input.checked = checkedColumns.has(column);
            label.append(input, document.createTextNode(column || "ทั้งตาราง (ไม่กรองวันที่)"));
            fragment.append(label);
        }
        container.replaceChildren(fragment);
    }

    for (const row of table.querySelectorAll("[data-sum-candidates]")) {
        const oracle = row.querySelector("[data-sync-oracle]");
        const sumValue = row.querySelector("[data-sum-value]");
        const sumPicker = row.querySelector("[data-sum-picker]");
        const sumOptions = row.querySelector("[data-sum-options]");
        const sumCount = row.querySelector("[data-sum-count]");
        const sumCandidates = JSON.parse(row.dataset.sumCandidates);
        const dateValue = row.querySelector("[data-date-value]");
        const datePicker = row.querySelector("[data-date-picker]");
        const dateOptions = row.querySelector("[data-date-options]");
        const dateSummary = row.querySelector("[data-date-summary]");
        const dateCandidates = JSON.parse(row.dataset.dateCandidates);
        let availableSums, availableDates, selectedSums;

        function updateSumCount() {
            sumCount.textContent = selectedSums.size;
            sumCount.hidden = selectedSums.size === 0;
        }

        function updateDateSummary() {
            dateSummary.textContent = dateValue.value || "เลือกคอลัมน์";
            dateSummary.title = dateValue.value;
        }

        function openSums() {
            if (sumPicker.open && availableSums.length)
                renderChoices(sumOptions, availableSums, selectedSums);
        }

        function openDates() {
            if (datePicker.open && availableDates.length)
                renderChoices(dateOptions, ["", ...availableDates], new Set([dateValue.value]), dateOptions.dataset.radioGroup);
        }

        function updateAvailableColumns() {
            const oracleIndex = Number(oracle.value);
            const columns = oracleColumns[oracleIndex];
            const matches = column => columns?.has(column.toUpperCase());
            availableSums = sumCandidates.filter(matches);
            const preferred = preferredDates[oracleIndex];
            availableDates = preferred ? [preferred] : dateCandidates.filter(matches);

            const savedSums = new Set(sumValue.value.split(",").map(column => column.trim().toUpperCase()));
            selectedSums = new Set(availableSums.filter(column => savedSums.has(column.toUpperCase())));
            sumValue.value = [...selectedSums].join(",");
            dateValue.value = availableDates.find(column => column.toUpperCase() === dateValue.value.toUpperCase()) ?? "";
            sumPicker.hidden = availableSums.length === 0;
            datePicker.hidden = availableDates.length === 0;
            updateSumCount();
            updateDateSummary();
            openSums();
            openDates();
        }

        oracle.addEventListener("change", updateAvailableColumns);
        sumPicker.addEventListener("toggle", openSums);
        datePicker.addEventListener("toggle", openDates);
        sumOptions.addEventListener("change", () => {
            selectedSums = new Set(Array.from(sumOptions.querySelectorAll("input:checked"), input => input.value));
            sumValue.value = [...selectedSums].join(",");
            updateSumCount();
        });
        dateOptions.addEventListener("change", () => {
            dateValue.value = dateOptions.querySelector("input:checked")?.value ?? "";
            updateDateSummary();
        });
        updateAvailableColumns();
    }
})();
