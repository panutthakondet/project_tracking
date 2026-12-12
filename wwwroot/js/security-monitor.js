(() => {
    const activeChecks = document.getElementById("monitor-active-checks");
    if (activeChecks) {
        const message = activeChecks.querySelector("[data-active-message]");
        const list = activeChecks.querySelector("[data-active-list]");
        const progress = activeChecks.querySelector("[data-active-progress]");
        const placeholder = progress.textContent;
        let countdown = null;
        const retryStatuses = {
            Unknown: { label: "ยังยืนยันไม่ได้", tone: "secondary" },
            Down: { label: "ใช้งานไม่ได้", tone: "danger" },
            Slow: { label: "ตอบช้า", tone: "warning" }
        };

        function showWaitingMessage() {
            if (!countdown) return;
            if (document.querySelector('[data-monitor-enabled="false"]')) {
                message.textContent = "ปิดการตรวจทั้งหมดอยู่";
                return;
            }
            const remaining = Math.max(0, Math.ceil((countdown.endsAt - performance.now()) / 1000));
            const elapsed = Math.max(1, countdown.total - remaining + 1);
            message.textContent = remaining > 0
                ? `กำลังรอรอบตรวจ · ${elapsed} / ${countdown.total} วินาที`
                : "กำลังเข้าคิวตรวจ";
        }

        async function refreshActiveChecks() {
            if (!document.hidden) {
                try {
                    const response = await fetch(activeChecks.dataset.activeUrl, { cache: "no-store" });
                    if (!response.ok || response.redirected) throw new Error();
                    const { total, checked, checks, waitSeconds, remainingSeconds } = await response.json();
                    progress.textContent = `จำนวนเว็บไซต์ (${total}) / ตรวจสอบแล้ว (${checked})`;
                    list.replaceChildren(...checks.map(check => {
                        const item = document.createElement("li");
                        const name = document.createElement("strong");
                        name.textContent = check.coopName;
                        const mode = document.createElement("span");
                        mode.className = "monitor-active-mode";
                        const retry = retryStatuses[check.retryStatus];
                        if (retry) mode.classList.add("monitor-badge", `monitor-tone-${retry.tone}`);
                        mode.textContent = retry ? `ตรวจซ้ำ · ${retry.label}` : "ตรวจตามรอบ";
                        item.append(mode, name, ` · ${check.host} · ${check.url}`);
                        return item;
                    }));
                    list.hidden = checks.length === 0;
                    message.hidden = checks.length > 0;
                    countdown = checks.length === 0 && Number.isFinite(waitSeconds) && Number.isFinite(remainingSeconds)
                        ? { total: waitSeconds, endsAt: performance.now() + remainingSeconds * 1000 }
                        : null;
                    message.textContent = document.querySelector('[data-monitor-enabled="false"]')
                        ? "ปิดการตรวจทั้งหมดอยู่" : "กำลังรอรอบตรวจ";
                    showWaitingMessage();
                } catch {
                    countdown = null;
                    list.hidden = true;
                    progress.textContent = placeholder;
                    message.hidden = false;
                    message.textContent = "โหลดสถานะการตรวจไม่ได้";
                }
            }
            setTimeout(refreshActiveChecks, 2000);
        }

        refreshActiveChecks();
        setInterval(showWaitingMessage, 1000);
    }

    const panel = document.getElementById("monitor-status");
    if (panel) {
        const error = document.getElementById("monitor-refresh-error");
        const coopFilter = document.getElementById("monitor-coop-filter");
        const stateFilter = document.getElementById("monitor-state-filter");
        const noMatches = document.getElementById("monitor-no-matches");
        const hostTabs = document.getElementById("monitor-host-tabs");
        let selectedHost = null;
        let hostListSignature = "";

        function updateHostTabs() {
            const hosts = new Map();
            for (const row of panel.querySelectorAll("[data-monitor-coop]")) {
                const label = row.dataset.monitorHost || "";
                const key = label.toLowerCase();
                if (!hosts.has(key)) hosts.set(key, label || "ยังไม่ได้ระบุ Host");
            }
            const entries = [...hosts].sort(([a], [b]) => a && b ? a.localeCompare(b) : Number(!a) - Number(!b));
            const signature = JSON.stringify(entries);
            if (signature === hostListSignature) return;
            hostListSignature = signature;
            if (!hosts.has(selectedHost)) selectedHost = null;

            const buttons = [[null, "ทั้งหมด"], ...entries].map(([key, label]) => {
                const button = document.createElement("button");
                button.type = "button";
                button.className = "monitor-host-tab";
                button.textContent = label;
                button.setAttribute("aria-controls", panel.id);
                button.setAttribute("aria-pressed", String(key === selectedHost));
                button.addEventListener("click", () => {
                    selectedHost = key;
                    hostTabs.querySelector('[aria-pressed="true"]')?.setAttribute("aria-pressed", "false");
                    button.setAttribute("aria-pressed", "true");
                    filterRows();
                });
                return button;
            });
            hostTabs.replaceChildren(...buttons);
            hostTabs.hidden = entries.length === 0;
        }

        function filterRows() {
            const name = coopFilter.value.trim().toLocaleLowerCase();
            const state = stateFilter.value;
            const counts = new Map();
            let matches = 0;
            for (const row of panel.querySelectorAll("[data-monitor-coop]")) {
                const inHost = selectedHost === null || (row.dataset.monitorHost || "").toLowerCase() === selectedHost;
                const rowState = row.dataset.monitorStates;
                if (inHost) counts.set(rowState, (counts.get(rowState) ?? 0) + 1);
                row.hidden = !inHost || !row.dataset.monitorCoop.toLocaleLowerCase().includes(name)
                    || (state !== "" && rowState !== state);
                if (!row.hidden) {
                    matches++;
                    for (const order of row.querySelectorAll("[data-monitor-order]")) order.textContent = matches;
                }
            }
            for (const metric of panel.querySelectorAll("[data-monitor-metric]")) {
                metric.textContent = counts.get(metric.dataset.monitorMetric) ?? 0;
            }
            noMatches.hidden = matches !== 0 || (name === "" && state === "" && selectedHost === null);
        }

        updateHostTabs();
        coopFilter.addEventListener("input", filterRows);
        stateFilter.addEventListener("change", filterRows);
        const hasFocusOutsideTabs = () => panel.contains(document.activeElement) && !hostTabs.contains(document.activeElement);
        async function refresh() {
            if (!document.hidden && !hasFocusOutsideTabs()) {
                try {
                    const response = await fetch(panel.dataset.statusUrl, { cache: "no-store" });
                    if (!response.ok || response.redirected) throw new Error();
                    const html = await response.text();
                    if (hasFocusOutsideTabs()) return;
                    const focusedTab = hostTabs.contains(document.activeElement) ? document.activeElement : null;
                    panel.innerHTML = html;
                    panel.querySelector("#monitor-host-tabs").replaceWith(hostTabs);
                    updateHostTabs();
                    if (focusedTab) {
                        const nextFocus = focusedTab.isConnected ? focusedTab : hostTabs.querySelector('[aria-pressed="true"]');
                        nextFocus?.focus({ preventScroll: true });
                    }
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
