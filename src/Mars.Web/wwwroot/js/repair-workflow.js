"use strict";

(() => {
    const card = document.querySelector("[data-repair-detail]");
    if (!card || typeof HTMLDialogElement.prototype.showModal !== "function") return;

    const headers = { "X-Requested-With": "XMLHttpRequest" };
    const content = card.querySelector("[data-repair-card-content]");
    const notice = card.querySelector("[data-repair-open-message]");
    const previousCommands = card.querySelector("[data-repair-previous-commands]");
    const previousMessage = previousCommands.querySelector("[data-repair-previous-message]");
    const checkButtons = [...previousCommands.querySelectorAll("[data-repair-check-card]")];
    const decode = source => new DOMParser().parseFromString(source, "text/html");
    const request = (url, options) => fetch(url, { headers, cache: "no-store", ...options });
    const field = (form, name) => form.elements.namedItem(name);
    const commandKey = (actor, action) => `mars.repair.${actor}.${card.dataset.repairRequest}.${action}`;
    let pendingView;
    let activePanel;
    let displayedUrl = location.href;

    function localUrl(value) {
        if (!value) return null;
        const url = new URL(value, location.origin);
        return url.origin === location.origin ? url : null;
    }

    function showMessage(element, message, warning = false) {
        element.textContent = message;
        element.hidden = !message;
        element.classList.toggle("form-message--error", warning);
    }

    function diagnostic(response, message) {
        const reference = response.headers.get("X-Correlation-Id");
        return reference ? `${message} Код обращения ${reference}.` : message;
    }

    function savedKey(key, id) {
        try {
            if (id === null) sessionStorage.removeItem(key);
            else if (id) sessionStorage.setItem(key, id);
            else return sessionStorage.getItem(key);
        } catch (error) {
            if (!(error instanceof DOMException)) throw error;
        }
        return null;
    }

    function enhanceFields(form) {
        if (form.dataset.repairCanSubmit !== "true") return;
        const { currentAssignee, currentDeadline, otherCategory, repairActor } = form.dataset;
        const deadline = field(form, "Deadline");
        const date = document.createElement("input");
        date.type = deadline?.type ?? "datetime-local";
        date.value = currentDeadline;

        function onlyWhen(selector, enabled) {
            const wrapper = form.querySelector(selector);
            const input = wrapper?.querySelector("textarea");
            if (!input) return;
            const hasError = input.getAttribute("aria-invalid") === "true";
            const shown = enabled || hasError;
            wrapper.hidden = !shown;
            input.disabled = !shown;
            input.required = enabled;
        }

        function applyConditions() {
            const selected = field(form, "AssigneeId")?.value;
            const actual = field(form, "ActualAssigneeId")?.value;
            const category = field(form, "CategoryId")?.value;
            onlyWhen("[data-assignment-reason]", Boolean(currentAssignee && selected && selected !== currentAssignee));
            onlyWhen("[data-deadline-reason]", Boolean(date.value && deadline?.value && deadline.value !== date.value));
            onlyWhen("[data-category-notes]", Boolean(otherCategory && category === otherCategory));
            onlyWhen("[data-acting-reason]", Boolean(actual && (repairActor !== currentAssignee || actual !== repairActor)));
            onlyWhen("[data-difference-reason]", Boolean(actual && actual !== currentAssignee));
        }

        form.addEventListener("input", applyConditions);
        form.addEventListener("change", applyConditions);
        applyConditions();
    }

    function setBusy(state, busy) {
        state.busy = busy;
        const { form, message, recovery, submit, check } = state;
        if (busy) form.setAttribute("aria-busy", "true");
        else form.removeAttribute("aria-busy");
        form.querySelector(".repair-form-fields").disabled = busy || state.uncertain || form.dataset.repairCanSubmit !== "true";
        recovery.hidden = !state.uncertain;
        check.disabled = busy;
        if (submit) {
            submit.setAttribute("aria-disabled", String(busy || state.uncertain));
            const label = submit.querySelector("[data-submit-label]");
            label.textContent = busy && !state.uncertain ? "Отправляем…" : state.retry ? "Повторить отправку" : label.dataset.idleLabel;
        }
        if (busy) showMessage(message, state.uncertain ? "Проверяем результат…" : "Сохраняем изменения…");
    }

    function refreshPreviousCommands() {
        for (const button of checkButtons)
            button.hidden = !savedKey(commandKey(card.dataset.repairActor, button.dataset.repairCheckCard));
        previousCommands.hidden = previousMessage.hidden && checkButtons.every(button => button.hidden);
    }

    function trapFocus(event) {
        if (event.key !== "Tab") return;
        const dialog = event.currentTarget;
        const controls = [...dialog.querySelectorAll('button, a[href], input:not([type=hidden]), select, textarea, [tabindex="0"]')]
            .filter(control => !control.matches(":disabled") && control.getClientRects().length);
        const first = controls[0];
        const last = controls.at(-1);
        if (event.shiftKey && (document.activeElement === first || !controls.includes(document.activeElement))) {
            event.preventDefault();
            last?.focus();
        } else if (!event.shiftKey && document.activeElement === last) {
            event.preventDefault();
            first?.focus();
        }
    }

    function formValues(form) {
        return new URLSearchParams(new FormData(form)).toString();
    }

    function hasDraft(state) {
        if (!state || state.busy || state.uncertain || state.closing || !state.submit || state.submit.disabled)
            return false;
        return state.rejected || formValues(state.form) !== state.initialValues;
    }

    function openPanel(panel, source, { trigger, reload = false, updateUrl = true } = {}) {
        if (activePanel) {
            activePanel.panel.close();
            activePanel.panel.remove();
        }
        panel.removeAttribute("open");
        if (panel.parentNode !== card) card.append(panel);
        const form = panel.querySelector("[data-repair-form]");
        const key = commandKey(form.dataset.repairActor, panel.dataset.repairPanel);
        const previous = savedKey(key);
        const state = {
            panel, form, key, trigger, source, reload: reload || Boolean(previous), uncertain: Boolean(previous),
            message: form.querySelector("[data-repair-form-message]"),
            recovery: form.querySelector("[data-repair-recovery]"),
            submit: form.querySelector("[data-repair-submit]"),
            check: form.querySelector("[data-repair-check]")
        };
        activePanel = state;
        if (previous) {
            field(form, "CommandId").value = previous;
            showMessage(state.message, "Результат предыдущей отправки неизвестен. Проверьте его перед повтором.", true);
        }
        enhanceFields(form);
        setBusy(state, false);
        if (updateUrl) history.replaceState(history.state, "", source);
        content.inert = true;
        panel.setAttribute("closedby", "none");
        panel.showModal();
        const errors = form.querySelector(".validation-summary-errors");
        state.rejected = Boolean(errors);
        state.initialValues = formValues(form);
        (errors ?? panel.querySelector("h2")).focus({ preventScroll: true });
        panel.addEventListener("cancel", event => {
            event.preventDefault();
            closePanel(state);
        });
        panel.addEventListener("keydown", event => {
            if (event.key !== "Escape") {
                trapFocus(event);
                return;
            }
            event.preventDefault();
            if (!event.repeat) closePanel(state);
        });
        form.addEventListener("submit", event => {
            event.preventDefault();
            if (!state.busy && !state.uncertain && !state.closing && state.submit && !state.submit.disabled) post(state);
        });
        state.check.addEventListener("click", () => {
            if (!state.busy && !state.closing) checkResult(state);
        });
    }

    async function closePanel(state, updateUrl = true) {
        if (activePanel !== state || state.closing) return false;
        if (hasDraft(state) && !window.confirm("Закрыть форму? Несохранённые изменения будут потеряны.")) {
            if (!updateUrl) history.pushState(history.state, "", state.source);
            return false;
        }
        state.closing = true;
        const { panel, reload, trigger } = state;
        panel.setAttribute("data-leaving", "");
        const animationName = getComputedStyle(panel).animationName;
        const closing = panel.getAnimations().find(animation => animation.animationName === animationName);
        if (closing) await closing.finished.catch(() => {});
        if (activePanel !== state) return false;
        const url = panel.dataset.repairCloseUrl;
        if (reload) {
            const destination = new URL(updateUrl ? url : location.href, location.origin);
            if (updateUrl) destination.hash = trigger?.id || "page-title";
            if (destination.pathname === location.pathname && destination.search === location.search) {
                history.replaceState(history.state, "", destination);
                location.reload();
            } else {
                location.assign(destination);
            }
            return false;
        }
        panel.close();
        panel.remove();
        activePanel = null;
        content.inert = false;
        if (updateUrl) history.replaceState(history.state, "", url);
        refreshPreviousCommands();
        const target = trigger?.isConnected ? trigger : card.querySelector(`[data-repair-open="${panel.dataset.repairPanel}"]`);
        (target ?? card.querySelector("h1")).focus({ preventScroll: true });
        return true;
    }

    function uncertain(state, message) {
        state.uncertain = true;
        state.reload = true;
        setBusy(state, false);
        showMessage(state.message, message, true);
    }

    async function followResult(response) {
        const { url } = await response.json();
        const destination = localUrl(url);
        if (!destination) throw new Error("Invalid repair command result URL");
        return destination;
    }

    function commandStatus(value, key) {
        const url = localUrl(value);
        if (!url) throw new Error("Invalid repair command status URL");
        url.searchParams.set("commandId", key);
        return request(url, { signal: AbortSignal.timeout(12000) });
    }

    async function post(state) {
        const { form, key, message, trigger } = state;
        const body = new URLSearchParams(new FormData(form));
        const command = body.get("CommandId");
        savedKey(key, command);
        history.replaceState(history.state, "", state.panel.dataset.repairCloseUrl);
        setBusy(state, true);
        try {
            const response = await request(form.action, { method: "POST", body, signal: AbortSignal.timeout(20000) });
            if (activePanel !== state || state.closing) return;
            if (response.ok) {
                const destination = await followResult(response);
                savedKey(key, null);
                if (activePanel === state && !state.closing) location.assign(destination);
                return;
            }
            if ([400, 409, 422].includes(response.status)) {
                const updated = decode(await response.text());
                if (activePanel !== state || state.closing) return;
                const update = updated.querySelector("[data-repair-panel]");
                savedKey(key, null);
                if (update) openPanel(update, location.href, { trigger, reload: true, updateUrl: false });
                else {
                    state.reload = true;
                    setBusy(state, false);
                    showMessage(message, diagnostic(response, "Форма устарела. Откройте карточку и повторите действие."), true);
                    state.submit.disabled = true;
                }
                return;
            }
            if (response.status === 404) {
                savedKey(key, null);
                location.assign(card.dataset.repairBack);
                return;
            }
            if (response.status === 403) {
                savedKey(key, null);
                state.reload = true;
                setBusy(state, false);
                state.submit.disabled = true;
                showMessage(message, "Действие больше недоступно. Откройте актуальную карточку.", true);
                return;
            }
            uncertain(state, diagnostic(response, response.status === 401
                ? "Сеанс завершён. Войдите снова и проверьте результат отправки."
                : "Ответ об изменении не получен. Проверьте результат отправки."));
        } catch (error) {
            if (activePanel === state && !state.closing)
                uncertain(state, "Ответ об изменении не получен. Проверьте результат отправки.");
        }
    }

    async function checkResult(state) {
        const { form, key, message } = state;
        setBusy(state, true);
        try {
            const response = await commandStatus(form.dataset.repairStatusUrl, field(form, "CommandId").value);
            if (activePanel !== state || state.closing) return;
            if (response.ok) {
                const destination = await followResult(response);
                savedKey(key, null);
                if (activePanel === state && !state.closing) location.assign(destination);
                return;
            }
            if (response.status === 404) {
                state.uncertain = false;
                state.retry = true;
                setBusy(state, false);
                showMessage(message, "Подтверждение пока не найдено. Проверьте данные перед повторной отправкой с тем же ключом.");
                (state.submit ?? state.panel.querySelector("[data-repair-close]")).focus();
                return;
            }
            const failure = response.status === 401 ? "Сеанс завершён. Войдите снова и проверьте результат."
                : response.status === 403 ? "Результат операции недоступен с вашими текущими полномочиями."
                : "Проверка результата недоступна. Повторите её позже.";
            uncertain(state, diagnostic(response, failure));
        } catch (error) {
            if (activePanel === state && !state.closing)
                uncertain(state, "Проверка результата недоступна. Повторите её позже.");
        }
    }

    async function checkPrevious(button) {
        const key = commandKey(card.dataset.repairActor, button.dataset.repairCheckCard);
        const command = savedKey(key);
        if (!command) return;
        const status = new URL(button.dataset.repairStatusPath, location.origin);
        status.search = new URL(card.dataset.repairCardUrl, location.origin).search;
        button.disabled = true;
        showMessage(previousMessage, "Проверяем результат…");
        try {
            const response = await commandStatus(status, command);
            if (response.ok) {
                const destination = await followResult(response);
                savedKey(key, null);
                location.assign(destination);
            } else if (response.status === 404) {
                const current = await request(card.dataset.repairCardUrl, { signal: AbortSignal.timeout(12000) });
                if (current.status === 404) location.assign(card.dataset.repairBack);
                else showMessage(previousMessage, "Подтверждение пока не найдено. Вы можете повторить проверку.");
            } else {
                const failure = response.status === 401 ? "Сеанс завершён. Войдите снова и проверьте результат."
                    : response.status === 403 ? "Результат операции недоступен с вашими текущими полномочиями."
                    : "Проверка результата недоступна. Повторите её позже.";
                showMessage(previousMessage, diagnostic(response, failure), true);
            }
        } catch (error) {
            showMessage(previousMessage, "Проверка результата недоступна. Повторите её позже.", true);
        } finally {
            button.disabled = false;
            refreshPreviousCommands();
        }
    }

    async function loadView(url, trigger, panel, updateUrl = true) {
        const change = new CustomEvent("mars:repair-view-changing", { cancelable: true });
        if (!card.dispatchEvent(change)) {
            if (!updateUrl) history.pushState(history.state, "", displayedUrl);
            return;
        }
        pendingView?.abort();
        const controller = new AbortController();
        pendingView = controller;
        const oldSection = card.querySelector(".repair-chronology");
        const target = panel ? trigger : oldSection;
        target?.setAttribute("aria-busy", "true");
        showMessage(notice, panel ? "Загружаем форму…" : "Загружаем сведения о ремонте…");
        try {
            const response = await request(url, { signal: AbortSignal.any([controller.signal, AbortSignal.timeout(12000)]) });
            if (controller.signal.aborted) return;
            if (response.status === 401) { location.assign(url); return; }
            if (response.status === 404) { location.assign(card.dataset.repairBack); return; }
            if (!response.ok) {
                showMessage(notice, diagnostic(response, response.status === 403 ? "Действие больше недоступно." : "Не удалось загрузить сведения."), true);
                return;
            }
            const updated = decode(await response.text());
            if (controller.signal.aborted) return;
            if (panel) {
                const dialog = updated.querySelector("[data-repair-panel]");
                if (!dialog) { location.assign(url); return; }
                openPanel(dialog, url, { trigger, updateUrl });
            } else {
                const section = updated.querySelector(".repair-chronology");
                if (!section) { location.assign(url); return; }
                for (const replacement of updated.querySelectorAll("[data-repair-open]")) {
                    const link = card.querySelector(`[data-repair-open="${replacement.dataset.repairOpen}"]`);
                    if (link) link.href = replacement.getAttribute("href");
                }
                card.dataset.repairCardUrl = updated.querySelector("[data-repair-detail]").dataset.repairCardUrl;
                section.querySelector("[data-repair-tab]").setAttribute("data-updated", "");
                oldSection.replaceWith(section);
                if (updateUrl) history.pushState(history.state, "", url);
                section.querySelector("[aria-current=page]").focus({ preventScroll: true });
                if (updateUrl) section.scrollIntoView({ block: "nearest" });
            }
            showMessage(notice, "");
            displayedUrl = location.href;
        } catch (error) {
            if (!controller.signal.aborted) showMessage(notice, "Не удалось загрузить сведения. Повторите попытку.", true);
        } finally {
            if (pendingView === controller) pendingView = null;
            target?.removeAttribute("aria-busy");
        }
    }

    card.addEventListener("click", event => {
        if (event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
        const link = event.target.closest("a[href]");
        if (!link) return;
        if (link.matches("[data-repair-close]")) {
            if (!activePanel) return;
            event.preventDefault();
            closePanel(activePanel);
        } else if (link.matches("[data-repair-open], .repair-chronology a[href*='tab=']")) {
            event.preventDefault();
            loadView(link.href, link, link.hasAttribute("data-repair-open"));
        }
    });

    window.addEventListener("beforeunload", event => {
        if (hasDraft(activePanel)) {
            event.preventDefault();
            event.returnValue = "";
        }
    });

    window.addEventListener("popstate", async () => {
        if (activePanel && !await closePanel(activePanel, false)) return;
        const url = new URL(location.href);
        loadView(url, null, url.searchParams.has("panel"), false);
    });

    for (const button of checkButtons) button.addEventListener("click", () => checkPrevious(button));
    refreshPreviousCommands();
    const initial = card.querySelector("[data-repair-panel]");
    if (initial) openPanel(initial, location.href, { updateUrl: false });
    else if (/^#(?:repair-action-[a-z]+|page-title)$/.test(location.hash)) {
        const target = document.getElementById(location.hash.slice(1)) ?? card.querySelector("h1");
        target.focus();
    }
})();
