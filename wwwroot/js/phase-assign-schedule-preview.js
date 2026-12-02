(() => {
    const phase = document.getElementById('phaseSelect');
    const preview = document.querySelector('[data-phase-schedule-preview]');
    if (!phase || !preview) return;

    const due = preview.querySelector('[data-phase-due]');
    const plan = preview.querySelector('[data-phase-plan]');
    const thaiDate = new Intl.DateTimeFormat('th-TH-u-ca-buddhist', {
        day: 'numeric', month: 'short', year: 'numeric', timeZone: 'UTC'
    });

    function format(value) {
        if (!value) return '';
        const date = new Date(value + 'T00:00:00Z');
        return Number.isNaN(date.getTime()) ? '' : thaiDate.format(date);
    }

    function update() {
        const dates = phase.selectedOptions[0]?.dataset;
        const dueDate = format(dates?.periodDueDate);
        const start = format(dates?.planStart);
        const end = format(dates?.planEnd);

        due.hidden = !dueDate;
        due.textContent = dueDate ? 'กำหนดส่งงวด ' + dueDate : '';
        plan.hidden = !start && !end;
        const range = start && end ? start + ' ถึง ' + end : start ? 'เริ่ม ' + start : end ? 'สิ้นสุด ' + end : '';
        plan.textContent = range ? 'วันที่แผนงาน ' + range : '';
    }

    phase.addEventListener('change', update);
    if (window.jQuery) window.jQuery(phase).on('select2:select select2:clear', update);
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', update);
    else update();
})();
