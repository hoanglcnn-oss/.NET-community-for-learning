document.addEventListener("submit", async (event) => {
    const form = event.target;
    if (!(form instanceof HTMLFormElement) || form.dataset.likeForm !== "true") {
        return;
    }

    event.preventDefault();
    const button = form.querySelector("[data-like-button]");
    const label = form.querySelector("[data-like-label]");
    const count = form.querySelector("[data-like-count]");
    if (!button || !label || !count) {
        form.submit();
        return;
    }

    button.disabled = true;
    try {
        const response = await fetch(form.action, {
            method: "POST",
            body: new FormData(form),
            headers: {
                "X-Requested-With": "XMLHttpRequest"
            }
        });

        if (!response.ok) {
            form.submit();
            return;
        }

        const data = await response.json();
        label.textContent = data.liked ? "Đã thích" : "Thích";
        count.textContent = String(data.likeCount);
        button.setAttribute("aria-pressed", data.liked ? "true" : "false");
        button.classList.toggle("btn-primary", Boolean(data.liked));
        button.classList.toggle("btn-outline-primary", !data.liked);
    } catch {
        form.submit();
    } finally {
        button.disabled = false;
    }
});
