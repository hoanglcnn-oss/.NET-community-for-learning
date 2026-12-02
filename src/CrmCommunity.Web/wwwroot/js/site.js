const REACTION_CATALOG = [
    { key: "Like", emoji: "👍", label: "Thích" },
    { key: "Love", emoji: "❤️", label: "Yêu thích" },
    { key: "Haha", emoji: "😂", label: "Haha" },
    { key: "Wow", emoji: "😮", label: "Ngạc nhiên" },
    { key: "Sad", emoji: "😢", label: "Buồn" },
    { key: "Angry", emoji: "😠", label: "Phẫn nộ" }
];

const pickerHoverTimers = new WeakMap();

function setPickerOpen(wrap, open) {
    if (!wrap) return;
    wrap.classList.toggle("is-open", open);
    const toggleBtn = wrap.querySelector("[data-reaction-toggle-btn]");
    if (toggleBtn) {
        toggleBtn.setAttribute("aria-expanded", open ? "true" : "false");
    }
}

function closeAllPickers(exceptWrap = null) {
    document.querySelectorAll("[data-reaction-picker-wrap].is-open").forEach((wrap) => {
        if (wrap !== exceptWrap) {
            setPickerOpen(wrap, false);
        }
    });
}

document.addEventListener("pointerenter", (event) => {
    if (event.pointerType === "touch") return;
    const target = event.target;
    if (!(target instanceof Element)) return;

    const wrap = target.closest("[data-reaction-picker-wrap]");
    if (!wrap) return;

    const pending = pickerHoverTimers.get(wrap);
    if (pending) clearTimeout(pending);

    const timer = setTimeout(() => {
        closeAllPickers(wrap);
        setPickerOpen(wrap, true);
    }, 280);
    pickerHoverTimers.set(wrap, timer);
}, true);

document.addEventListener("pointerleave", (event) => {
    if (event.pointerType === "touch") return;
    const target = event.target;
    if (!(target instanceof Element)) return;

    const wrap = target.closest("[data-reaction-picker-wrap]");
    if (!wrap || (event.relatedTarget instanceof Node && wrap.contains(event.relatedTarget))) {
        return;
    }

    const pending = pickerHoverTimers.get(wrap);
    if (pending) clearTimeout(pending);

    const timer = setTimeout(() => setPickerOpen(wrap, false), 220);
    pickerHoverTimers.set(wrap, timer);
}, true);

document.addEventListener("click", (event) => {
    const target = event.target;
    if (!(target instanceof Element)) return;

    const toggleBtn = target.closest("[data-reaction-toggle-btn]");
    if (toggleBtn) {
        event.preventDefault();
        const wrap = toggleBtn.closest("[data-reaction-picker-wrap]");
        if (!wrap) return;
        const willOpen = !wrap.classList.contains("is-open");
        closeAllPickers(wrap);
        setPickerOpen(wrap, willOpen);
        return;
    }

    if (!target.closest("[data-reaction-picker-wrap]")) {
        closeAllPickers();
    }
});

document.addEventListener("submit", async (event) => {
    const form = event.target;
    if (!(form instanceof HTMLFormElement) || form.dataset.reactionForm !== "true") {
        return;
    }

    const bar = form.closest("[data-reaction-bar]");
    if (!bar) {
        return;
    }

    event.preventDefault();
    const wrap = bar.querySelector("[data-reaction-picker-wrap]");
    const primaryBtn = bar.querySelector("[data-reaction-primary-btn]");
    const toggleBtn = bar.querySelector("[data-reaction-toggle-btn]");
    if (primaryBtn) primaryBtn.disabled = true;
    if (toggleBtn) toggleBtn.disabled = true;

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
        updateReactionBar(bar, data);
        setPickerOpen(wrap, false);
    } catch {
        form.submit();
    } finally {
        if (primaryBtn) primaryBtn.disabled = false;
        if (toggleBtn) toggleBtn.disabled = false;
    }
});

function updateReactionBar(bar, data) {
    const myReaction = data.myReaction || null;
    const totalCount = Number(data.likeCount || 0);
    const countsByType = data.countsByType || {};
    const isActive = Boolean(myReaction);

    const def = REACTION_CATALOG.find(d => d.key.toLowerCase() === String(myReaction || "Like").toLowerCase()) || REACTION_CATALOG[0];

    const primaryInput = bar.querySelector("[data-reaction-primary-input]");
    const primaryBtn = bar.querySelector("[data-reaction-primary-btn]");
    const primaryEmoji = bar.querySelector("[data-reaction-primary-emoji]");
    const primaryLabel = bar.querySelector("[data-reaction-primary-label]");

    if (primaryInput) primaryInput.value = myReaction || "Like";
    if (primaryEmoji) primaryEmoji.textContent = def.emoji;
    if (primaryLabel) primaryLabel.textContent = def.label;

    if (primaryBtn) {
        primaryBtn.classList.toggle("btn-primary", isActive);
        primaryBtn.classList.toggle("btn-outline-primary", !isActive);
        primaryBtn.setAttribute("aria-pressed", isActive ? "true" : "false");
    }

    bar.querySelectorAll("[data-reaction-choice]").forEach((choiceBtn) => {
        const key = choiceBtn.getAttribute("data-reaction-choice");
        const selected = isActive && key && key.toLowerCase() === myReaction.toLowerCase();
        choiceBtn.classList.toggle("is-selected", selected);
    });

    const summaryEl = bar.querySelector("[data-reaction-summary]");
    const emojisEl = bar.querySelector("[data-reaction-emojis]");
    const totalEl = bar.querySelector("[data-reaction-total]");
    if (summaryEl && emojisEl && totalEl) {
        if (totalCount > 0) {
            const topEmojis = REACTION_CATALOG
                .filter(d => (countsByType[d.key] || 0) > 0)
                .sort((a, b) => (countsByType[b.key] || 0) - (countsByType[a.key] || 0))
                .slice(0, 3)
                .map(d => d.emoji)
                .join("");

            emojisEl.textContent = topEmojis;
            totalEl.textContent = String(totalCount);
            summaryEl.classList.remove("d-none");
        } else {
            emojisEl.textContent = "";
            totalEl.textContent = "0";
            summaryEl.classList.add("d-none");
        }
    }
}

document.addEventListener("input", (event) => {
    const target = event.target;
    if (!(target instanceof HTMLTextAreaElement) || target.dataset.commentInput !== "true") {
        return;
    }

    target.style.height = "auto";
    target.style.height = `${Math.min(target.scrollHeight, 140)}px`;
});

document.addEventListener("keydown", (event) => {
    const target = event.target;
    if (!(target instanceof HTMLTextAreaElement) || target.dataset.commentInput !== "true") {
        return;
    }

    if (event.key === "Enter" && !event.shiftKey && !event.isComposing) {
        event.preventDefault();
        if (target.value.trim().length > 0 && target.form) {
            target.form.requestSubmit();
        }
    }
});

async function loadPostModal(url, scrollCommentsToBottom = false) {
    const modalEl = document.getElementById("postDetailModal");
    const contentEl = modalEl?.querySelector("[data-post-modal-content]");
    if (!modalEl || !contentEl || typeof bootstrap === "undefined" || !bootstrap.Modal) {
        return false;
    }

    const modal = bootstrap.Modal.getOrCreateInstance(modalEl);
    if (!modalEl.classList.contains("show")) {
        contentEl.innerHTML = '<div class="modal-body text-center py-5 text-muted">Đang tải bài viết...</div>';
        modal.show();
    }

    try {
        const sep = url.includes("?") ? "&" : "?";
        const response = await fetch(`${url}${sep}modal=true`, {
            headers: { "X-Requested-With": "XMLHttpRequest" }
        });
        if (!response.ok) {
            window.location.href = url;
            return true;
        }

        contentEl.innerHTML = await response.text();
        const bodyEl = contentEl.querySelector("[data-post-modal-body]");
        if (bodyEl) {
            const postId = bodyEl.getAttribute("data-post-id");
            const totalComments = bodyEl.getAttribute("data-total-comments");
            if (postId && totalComments !== null) {
                document.querySelectorAll(`[data-post-comment-count="${postId}"]`).forEach((el) => {
                    el.textContent = totalComments;
                });
            }
            if (scrollCommentsToBottom) {
                bodyEl.scrollTop = bodyEl.scrollHeight;
            }
        }
        return true;
    } catch {
        window.location.href = url;
        return true;
    }
}

document.addEventListener("click", (event) => {
    const target = event.target;
    if (!(target instanceof Element)) return;

    const trigger = target.closest("[data-post-modal-trigger]");
    if (trigger instanceof HTMLAnchorElement) {
        if (event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
        event.preventDefault();
        loadPostModal(trigger.href, false);
        return;
    }

    const reloadLink = target.closest("[data-post-modal-reload]");
    if (reloadLink instanceof HTMLAnchorElement) {
        event.preventDefault();
        loadPostModal(reloadLink.href, false);
    }
});

document.addEventListener("submit", async (event) => {
    const form = event.target;
    if (!(form instanceof HTMLFormElement) || form.dataset.modalCommentForm !== "true") {
        return;
    }

    event.preventDefault();
    const input = form.querySelector("[data-comment-input]");
    const sendBtn = form.querySelector(".comment-pill-send");
    if (input instanceof HTMLTextAreaElement && input.value.trim().length === 0) {
        input.focus();
        return;
    }

    if (sendBtn) sendBtn.disabled = true;
    try {
        const response = await fetch(form.action, {
            method: "POST",
            body: new FormData(form),
            headers: { "X-Requested-With": "XMLHttpRequest" }
        });

        const postId = form.getAttribute("data-post-id");
        if (response.ok && postId) {
            await loadPostModal(`/Posts/${postId}`, true);
        } else {
            form.submit();
        }
    } catch {
        form.submit();
    } finally {
        if (sendBtn) sendBtn.disabled = false;
    }
});
