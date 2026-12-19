"use strict";

(() => {
    const page = document.querySelector("[data-admin-page]");
    if (!page) return;

    const filters = page.querySelector("[data-admin-filters]");
    const search = filters.elements.q;
    const results = page.querySelector("[data-admin-results]");
    const loading = page.querySelector("[data-admin-status]");
    const loadError = page.querySelector("[data-admin-load-error]");
    const filterMenus = Array.from(filters.querySelectorAll("details"));
    const panelSelector = "[data-admin-panel]:not(.admin-panel--closing)";
    const formSelector = "[data-admin-edit]";
    let timer;
    let pending;
    let lastAttempt;
    let currentForm;
    let initialValues;
    let rejectedEdit;
    let sending = false;

    function listingUrl() {
        const url = new URL(filters.action);
        const fields = new FormData(filters);
        for (const [name, value] of fields) {
            const normalized = name === "q" ? value.trim() : value;
            if (normalized && (name !== "size" || normalized !== "10"))
                url.searchParams.append(name, normalized);
        }
        return url;
    }

    function updateCounts() {
        for (const menu of filterMenus) {
            const count = menu.querySelectorAll('input[type="checkbox"]:checked').length;
            menu.querySelector("[data-option-count]").textContent = count ? ` (${count})` : "";
        }
    }

    function syncFilters(url) {
        for (const control of filters.querySelectorAll("input, select")) {
            if (control.type === "checkbox")
                control.checked = url.searchParams.getAll(control.name).includes(control.value);
            else
                control.value = url.searchParams.get(control.name) ?? (control.name === "size" ? "10" : "");
        }
        updateCounts();
    }

    function setLoading(busy) {
        results.setAttribute("aria-busy", String(busy));
        loading.textContent = busy ? "Обновляем список…" : "";
    }

    function cancelSearch() {
        clearTimeout(timer);
        pending?.abort();
        pending = undefined;
        setLoading(false);
    }

    function applyResults(fragment) {
        results.querySelector("[data-admin-fragment]").replaceWith(fragment);
        page.querySelector("#add-record").href = fragment.dataset.createUrl;
    }

    async function loadResults(url, { remember = true, moveFocus = false } = {}) {
        cancelSearch();
        const controller = new AbortController();
        pending = controller;
        lastAttempt = url;
        loadError.hidden = true;
        setLoading(true);
        try {
            const response = await fetch(url, {
                cache: "no-store",
                headers: { "X-Mars-Results": "true", "X-Requested-With": "XMLHttpRequest" },
                signal: controller.signal
            });
            if (controller !== pending) return;
            if (response.status === 401 || response.status === 403 || response.redirected) {
                location.assign(url);
                return;
            }
            if (!response.ok) throw new Error("Список недоступен");
            const fragment = new DOMParser().parseFromString(await response.text(), "text/html")
                .querySelector("[data-admin-fragment]");
            if (controller !== pending) return;
            if (!fragment) throw new Error("Ответ не содержит список");
            applyResults(fragment);
            if (remember && (url.pathname !== location.pathname || url.search !== location.search))
                history.pushState(null, "", url);
            if (moveFocus)
                (fragment.querySelector(".admin-table-scroll") ?? search).focus({ preventScroll: true });
        } catch (error) {
            if (controller === pending && error.name !== "AbortError")
                loadError.hidden = false;
        } finally {
            if (controller === pending) {
                pending = undefined;
                setLoading(false);
            }
        }
    }

    function scheduleSearch() {
        if (page.querySelector(panelSelector)) return;
        cancelSearch();
        timer = setTimeout(() => loadResults(listingUrl()), 400);
    }

    filters.addEventListener("submit", event => {
        if (page.querySelector(panelSelector)) return;
        event.preventDefault();
        for (const menu of filterMenus) menu.open = false;
        loadResults(listingUrl());
    });
    filters.addEventListener("change", event => {
        updateCounts();
        if (event.target !== search && !page.querySelector(panelSelector)) loadResults(listingUrl());
    });
    search.addEventListener("input", event => {
        if (!event.isComposing) scheduleSearch();
    });
    search.addEventListener("compositionend", scheduleSearch);
    page.querySelector("[data-admin-retry]").addEventListener("click", () => {
        if (lastAttempt) loadResults(lastAttempt, { moveFocus: true });
    });

    for (const menu of filterMenus) {
        menu.addEventListener("toggle", () => {
            if (!menu.open) return;
            for (const other of filterMenus) if (other !== menu) other.open = false;
        });
    }

    function formValues(form) {
        return Array.from(form.querySelectorAll("input:not([type=hidden],[type=password]), select"), control =>
            control.type === "checkbox" ? control.checked : control.value);
    }

    function isDirty() {
        if (!currentForm) return false;
        return rejectedEdit || Boolean(currentForm.querySelector("[data-admin-password-input]")?.value) ||
            formValues(currentForm).some((value, index) => value !== initialValues[index]);
    }

    function synchronizeForm(form) {
        const sites = form.querySelector("[data-admin-sites]");
        if (sites) {
            sites.disabled = form.querySelector("[data-admin-role]").value === "Administrator";
            const count = sites.querySelectorAll("input:checked:not(:disabled)").length;
            form.querySelector("[data-admin-site-label]").textContent = count ? "Выбрано: " + count : "Выберите участки";
        }

        const generated = form.querySelector("[data-admin-generate]");
        if (generated) {
            const input = form.querySelector("[data-admin-password-input]");
            input.disabled = generated.checked;
            input.required = !generated.checked;
            if (generated.checked) input.value = "";
        }

        const activity = form.querySelector('input[type="checkbox"][name="IsActive"]');
        const confirm = form.querySelector("[data-admin-confirm]");
        if (confirm && activity) {
            confirm.hidden = activity.checked;
            const checkbox = confirm.querySelector("input");
            checkbox.required = !activity.checked;
            if (activity.checked) checkbox.checked = false;
        }
    }

    function openPanel(panel) {
        currentForm = panel.querySelector(formSelector);
        if (currentForm) {
            synchronizeForm(currentForm);
            initialValues = formValues(currentForm);
            rejectedEdit = Boolean(panel.querySelector(".validation-summary-errors"));
        }
        const copy = panel.querySelector("[data-admin-copy]");
        if (copy) copy.hidden = !navigator.clipboard;
        panel.querySelector("h2").focus({ preventScroll: true });
    }

    function scrubSecrets() {
        for (const input of page.querySelectorAll("[data-admin-password-input]")) input.value = "";
        const password = page.querySelector("[data-admin-password]");
        if (!password) return;
        password.textContent = "";
        const copy = page.querySelector("[data-admin-copy]");
        if (copy) copy.hidden = true;
        page.querySelector("[data-admin-copy-status]").textContent = "Пароль больше не отображается.";
    }

    function focusReturn(url) {
        const id = url.hash.slice(1);
        (document.getElementById(id) ?? page.querySelector("#add-record")).focus({ preventScroll: true });
    }

    function closePanel(link) {
        if (sending) return;
        if (isDirty() && !window.confirm("В форме есть несохранённые изменения. Закрыть её?")) return;
        const panel = page.querySelector(panelSelector);
        const url = new URL(link.href);
        const issued = panel.querySelector("[data-admin-issued]");
        scrubSecrets();
        currentForm = undefined;
        panel.inert = true;
        page.classList.remove("admin-page--panel");
        panel.classList.add("admin-panel--closing");
        setTimeout(() => panel.remove(), 250);
        if (issued || location.pathname !== url.pathname)
            history.replaceState(null, "", url);
        else
            history.pushState(null, "", url);
        syncFilters(url);
        focusReturn(url);
    }

    function setSending(form, busy) {
        const button = form.querySelector("[data-admin-submit]");
        const status = form.querySelector("[data-admin-submit-status]");
        button.dataset.idleLabel ??= button.textContent.trim();
        button.setAttribute("aria-disabled", String(busy));
        button.textContent = busy ? button.dataset.busyLabel : button.dataset.idleLabel;
        status.textContent = busy ? button.dataset.busyLabel : "";
        sending = busy;
    }

    async function sendPasswordForm(form) {
        const error = form.querySelector("[data-admin-submit-error]");
        error.hidden = true;
        const body = new URLSearchParams(new FormData(form));
        scrubSecrets();
        try {
            const response = await fetch(form.action, { method: "POST", body, cache: "no-store" });
            if (response.status === 401 || response.status === 403 || response.redirected) {
                location.assign(listingUrl());
                return;
            }
            if (![200, 409, 422].includes(response.status) || new URL(response.url).origin !== location.origin)
                throw new Error("Результат операции неизвестен");
            const documentResponse = new DOMParser().parseFromString(await response.text(), "text/html");
            const panel = documentResponse.querySelector("[data-admin-panel]");
            const issued = panel?.querySelector("[data-admin-issued]");
            if (!panel || (response.status === 200 && !issued))
                throw new Error("Результат операции неизвестен");
            page.querySelector(panelSelector).replaceWith(panel);
            if (issued) {
                history.replaceState(null, "", issued.dataset.returnUrl);
                const fragment = documentResponse.querySelector("[data-admin-fragment]");
                if (fragment) applyResults(fragment);
            }
            openPanel(panel);
        } catch {
            error.textContent = "Не удалось получить результат. Проверьте список. Чтобы получить новый пароль, начните сброс заново.";
            error.hidden = false;
            error.scrollIntoView({ block: "nearest" });
        } finally {
            setSending(form, false);
        }
    }

    page.addEventListener("submit", event => {
        const form = event.target;
        if (!form.matches(formSelector)) return;
        if (sending) {
            event.preventDefault();
            return;
        }
        setSending(form, true);
        if (form.dataset.adminIssue === "true") {
            event.preventDefault();
            sendPasswordForm(form);
        }
    });

    page.addEventListener("change", event => {
        const form = event.target.closest(formSelector);
        if (form) synchronizeForm(form);
    });

    page.addEventListener("click", async event => {
        const copy = event.target.closest("[data-admin-copy]");
        if (copy) {
            const status = page.querySelector("[data-admin-copy-status]");
            try {
                await navigator.clipboard.writeText(page.querySelector("[data-admin-password]").textContent);
                status.textContent = "Пароль скопирован.";
            } catch {
                status.textContent = "Выделите и скопируйте пароль вручную.";
            }
            return;
        }
        const link = event.target.closest("a");
        if (!link || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
        if (link.hasAttribute("data-admin-close")) {
            event.preventDefault();
            closePanel(link);
        } else if (link.hasAttribute("data-admin-list-link") && !page.querySelector(panelSelector)) {
            event.preventDefault();
            const url = new URL(link.href);
            syncFilters(url);
            for (const menu of filterMenus) menu.open = false;
            loadResults(url, { moveFocus: true });
        }
    });

    document.addEventListener("click", event => {
        if (!event.target.closest(".admin-options"))
            for (const menu of filterMenus) menu.open = false;
    });

    document.addEventListener("keydown", event => {
        if (event.key !== "Escape" || event.defaultPrevented) return;
        const menu = filterMenus.find(item => item.open);
        if (menu) {
            event.preventDefault();
            menu.open = false;
            menu.querySelector("summary").focus();
            return;
        }
        const sitePicker = event.target.closest("[data-admin-site-picker][open]");
        if (sitePicker) {
            event.preventDefault();
            sitePicker.open = false;
            sitePicker.querySelector("summary").focus();
            return;
        }
        const panel = event.target.closest(panelSelector);
        if (panel) {
            event.preventDefault();
            closePanel(panel.querySelector("[data-admin-close]"));
        }
    });

    window.addEventListener("beforeunload", event => {
        if (sending || !isDirty()) return;
        event.preventDefault();
        event.returnValue = true;
    });
    window.addEventListener("pagehide", () => {
        cancelSearch();
        scrubSecrets();
    });
    window.addEventListener("pageshow", event => {
        if (!event.persisted && performance.getEntriesByType("navigation")[0]?.type !== "back_forward") return;
        const issued = page.querySelector("[data-admin-issued]");
        scrubSecrets();
        if (issued) {
            location.replace(issued.dataset.returnUrl);
            return;
        }
        if (currentForm) setSending(currentForm, false);
    });
    window.addEventListener("popstate", () => {
        const url = new URL(location.href);
        if (url.searchParams.has("panel") || page.querySelector(panelSelector)) {
            location.reload();
            return;
        }
        syncFilters(url);
        loadResults(url, { remember: false });
    });

    const initialPanel = page.querySelector(panelSelector);
    if (initialPanel) openPanel(initialPanel);
    else if (location.hash) focusReturn(new URL(location.href));
})();
