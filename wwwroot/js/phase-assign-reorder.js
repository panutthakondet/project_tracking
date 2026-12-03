(() => {
    const container = document.getElementById("phase-assignments");
    if (!container || !window.Sortable) return;

    const token = document.querySelector('#antiForgeryForm input[name="__RequestVerificationToken"]').value;
    const sorters = Array.from(container.querySelectorAll('[data-reorder-group="true"]'), group =>
        new window.Sortable(group, {
            animation: 150,
            draggable: ".assign-card",
            handle: ".assign-drag-handle",
            dataIdAttr: "data-assign-id",
            async onEnd({ oldIndex, newIndex }) {
                if (oldIndex === newIndex) return;

                sorters.forEach(sorter => sorter.option("disabled", true));
                const order = this.toArray();
                try {
                    const response = await fetch(container.dataset.reorderUrl, {
                        method: "POST",
                        headers: { "Content-Type": "application/json", RequestVerificationToken: token },
                        body: JSON.stringify({
                            projectId: Number(container.dataset.projectId),
                            assignIds: order.map(Number)
                        })
                    });
                    if (response.status !== 204) throw new Error();
                    window.location.reload();
                } catch {
                    const [moved] = order.splice(newIndex, 1);
                    order.splice(oldIndex, 0, moved);
                    this.sort(order);
                    sorters.forEach(sorter => sorter.option("disabled", false));
                    window.alert("บันทึกลำดับการ์ดไม่สำเร็จ กรุณาลองใหม่");
                }
            }
        })
    );
})();
