"use strict";

(() => {
    const background = { "X-Requested-With": "XMLHttpRequest" };
    const html = text => new DOMParser().parseFromString(text, "text/html");
    const byName = (form, name) => form.elements.namedItem(name);

    document.addEventListener("keydown", event => {
        if (event.key !== "Escape" || event.defaultPrevented) return;
        const disclosure = event.target.closest(".request-disclosure[open]");
        if (!disclosure) return;
        event.preventDefault();
        disclosure.open = false;
        disclosure.firstElementChild.focus();
    });
    document.addEventListener("click", event => {
        for (const disclosure of document.querySelectorAll(".request-row-menu[open], .request-status-filter[open]"))
            if (!disclosure.contains(event.target)) disclosure.open = false;
    });

    const dialog = document.querySelector("[data-confirm-dialog]");
    let confirmAction, dialogTrigger;
    function confirm(trigger, message, action) {
        if (!dialog || dialog.open) return;
        dialogTrigger = trigger;
        confirmAction = action;
        dialog.querySelector("[data-dialog-message]").textContent = message;
        dialog.showModal();
    }
    function closeDialog(accepted) {
        if (dialog.hasAttribute("data-leaving")) return;
        dialog.setAttribute("data-leaving", "");
        const action = confirmAction;
        const trigger = dialogTrigger;
        const done = () => {
            if (!dialog.hasAttribute("data-leaving")) return;
            dialog.removeAttribute("data-leaving");
            dialog.close();
            trigger?.focus();
            if (accepted) action();
        };
        Promise.allSettled(dialog.getAnimations().map(animation => animation.finished)).then(done);
    }
    if (dialog) {
        dialog.addEventListener("submit", event => {
            event.preventDefault();
            closeDialog(event.submitter?.value === "confirm");
        });
        dialog.addEventListener("cancel", event => {
            event.preventDefault();
            closeDialog(false);
        });
    }
    for (const form of document.querySelectorAll("[data-hide-form]"))
        form.addEventListener("submit", event => {
            if (!dialog) return;
            event.preventDefault();
            confirm(event.submitter, "Вложение будет скрыто. Сведения о скрытии сохранятся в истории заявки.", () => form.submit());
        });

    const list = document.querySelector("[data-repair-list]");
    if (list) {
        const form = list.querySelector("[data-list-form]");
        const search = byName(form, "q");
        const message = list.querySelector("[data-list-message]");
        function enhancePageSize() { list.querySelector("[data-page-size]")?.setAttribute("data-enhanced", ""); }
        enhancePageSize();
        let timer, request, generation = 0;
        async function refresh(url, push) {
            clearTimeout(timer);
            request?.abort();
            const version = ++generation;
            request = new AbortController();
            const results = list.querySelector("[data-list-results]");
            results.setAttribute("aria-busy", "true");
            message.textContent = "Загрузка заявок…";
            try {
                const response = await fetch(url, { headers: background, signal: request.signal, cache: "no-store" });
                if (version !== generation) return;
                if (response.status === 401 || response.status === 403) {
                    list.replaceChildren();
                    window.dispatchEvent(new Event("mars:access-ended"));
                    const safe = new URL(form.action);
                    safe.pathname = safe.pathname.replace(/\/requests\/?$/, "/account/login");
                    safe.search = "";
                    safe.searchParams.set("ReturnUrl",location.pathname+location.search);
                    location.assign(safe);
                    return;
                }
                const document = html(await response.text());
                if (version !== generation) return;
                const updated = document.querySelector("[data-list-results]");
                if (!updated) {
                    const id = response.headers.get("X-Correlation-Id");
                    throw new Error(id ? "Не удалось загрузить заявки. Код обращения " + id + "." :
                        "Не удалось загрузить заявки. Повторите поиск.");
                }
                updated.setAttribute("data-updated", "");
                results.replaceWith(updated);
                enhancePageSize();
                for (const selector of ["[data-list-tabs]", "[data-list-create]"]) {
                    const saved = list.querySelector(selector);
                    const replacement = document.querySelector(selector);
                    if (saved && replacement) saved.replaceWith(replacement);
                }
                const current = document.querySelector(".request-status-filter summary");
                if (current) list.querySelector(".request-status-filter summary").replaceWith(current);
                const canonical = new URL(updated.dataset.listUrl, location.origin);
                if (push && canonical.href !== location.href) history.pushState({ requests: true }, "", canonical);
                message.textContent = "";
            } catch (error) {
                if (version === generation && error.name !== "AbortError")
                    message.textContent = error instanceof TypeError ? "Нет связи. Повторите поиск." : error.message;
            } finally {
                if (version === generation) results.removeAttribute("aria-busy");
            }
        }
        function urlForForm() {
            const url = new URL(form.action);
            for (const [name, value] of new FormData(form))
                if (value !== "") url.searchParams.append(name, value);
            return url;
        }
        search.addEventListener("input", () => {
            clearTimeout(timer);
            ++generation;
            request?.abort();
            timer = setTimeout(() => refresh(urlForForm(), true), 400);
        });
        form.addEventListener("submit", event => {
            event.preventDefault();
            refresh(urlForForm(), true);
        });
        list.addEventListener("change", event => {
            if (event.target.matches("[data-page-size]")) event.target.form.requestSubmit();
        });
        window.addEventListener("popstate", () => location.reload());
    }

    const create = document.querySelector("[data-repair-create]");
    if (!create) return;

    const form = create.querySelector("[data-create-form]");
    const endpoint = suffix => new URL(create.dataset.root + suffix, location.origin);
    const equipment = byName(form, "EquipmentId");
    const subject = byName(form, "Subject");
    const files = byName(form, "Files");
    const fileList = form.querySelector("[data-file-list]");
    const drop = form.querySelector("[data-drop]");
    const fileError = form.querySelector("[data-file-error]");
    const message = form.querySelector("[data-create-message]");
    const recovery = form.querySelector("[data-recovery]");
    const progress = form.querySelector("[data-upload-progress]");
    const submit = form.querySelector("[data-create-submit]");
    const key = byName(form, "CommandId");
    const returnUrl = byName(form, "ReturnUrl").value;
    const initialKey = key.value;
    const maintenanceRoot = create.dataset.maintenanceRoot;
    const storageKey = "mars.pending-repair." + create.dataset.account + (maintenanceRoot ? "." + initialKey : "");
    let dirty = false, busy = false, selectedFiles = [], refreshing, picker, selectionTimer;
    function stored() {
        try { return sessionStorage.getItem(storageKey) || localStorage.getItem(storageKey); }
        catch { return null; }
    }
    function persist() {
        try {
            sessionStorage.setItem(storageKey, key.value);
            localStorage.setItem(storageKey, key.value);
        } catch { }
    }
    function forget() {
        try {
            if (sessionStorage.getItem(storageKey) === key.value) sessionStorage.removeItem(storageKey);
            if (localStorage.getItem(storageKey) === key.value) localStorage.removeItem(storageKey);
        } catch { }
    }
    const pending = stored();
    if (pending && /^[0-9a-f-]{36}$/i.test(pending)) {
        key.value = pending;
        recovery.hidden = false;
    }
    function showMessage(text, error = false) {
        message.hidden = false;
        message.classList.toggle("form-message--error", error);
        message.classList.toggle("form-message--notice", !error);
        message.textContent = text;
    }
    function leave(url) {
        dirty = false;
        location.assign(url);
    }
    function safeDestination(value) {
        if (typeof value !== "string") return null;
        const url = new URL(value, location.origin);
        const root = path => url.pathname.startsWith(path + "/") && /^\d+$/.test(url.pathname.slice(path.length + 1));
        return url.origin === location.origin && (root(create.dataset.root) || maintenanceRoot && root(maintenanceRoot))
            ? url : null;
    }
    form.addEventListener("input", () => { dirty = true; });
    window.addEventListener("beforeunload", event => {
        if (!dirty) return;
        event.preventDefault();
        event.returnValue = "";
    });
    document.addEventListener("click", event => {
        const link = event.target.closest("a[href]");
        if (!dirty || !link || link.target || link.origin !== location.origin || event.defaultPrevented ||
            event.ctrlKey || event.metaKey || event.shiftKey || event.altKey || event.button !== 0 ||
            link.pathname === location.pathname && link.search === location.search) return;
        event.preventDefault();
        confirm(link, "Покинуть форму? Введённые данные и выбранные файлы будут потеряны.", () => leave(link.href));
    });
    form.querySelector("[data-new-command]").addEventListener("click", event => {
        if (maintenanceRoot) {
            confirm(event.currentTarget, "Вернуться к заданию? Сначала проверьте результат предыдущей отправки.", () => leave(returnUrl));
            return;
        }
        confirm(event.currentTarget, "Начать отдельную заявку? Предыдущая отправка может уже завершиться.", () => {
            forget();
            key.value = globalThis.crypto?.randomUUID?.() ?? initialKey;
            recovery.hidden = true;
            showMessage("Создание новой заявки. Номер присваивается после сохранения.");
        });
    });
    form.querySelector("[data-check-command]").addEventListener("click", async event => {
        const button = event.currentTarget;
        button.disabled = true;
        const url = endpoint("/create-status");
        url.searchParams.set("commandId", key.value);
        try {
            const response = await fetch(url, { headers: background, cache: "no-store" });
            if (response.status === 404) {
                showMessage("Результат пока не найден. Проверьте снова или повторите исходную отправку с прежними данными и файлами.");
                return;
            }
            if (!response.ok) throw new Error(response.status === 401 ? "Сеанс завершён. Войдите снова." : "Не удалось проверить результат.");
            const payload = await response.json();
            const destination = safeDestination(payload.url);
            if (!destination) throw new Error("Не удалось открыть сохранённую заявку.");
            if (!payload.maintenance) destination.searchParams.set("returnUrl", returnUrl);
            forget();
            leave(destination);
        } catch (error) {
            showMessage(error instanceof TypeError ? "Нет связи. Повторите проверку." : error.message, true);
        } finally { button.disabled = false; }
    });

    function changeSelection(document, updatePassport = true) {
        const panel = document.querySelector("[data-repair-machine]");
        const warning = document.querySelector("[data-repair-warning]");
        if (!panel || !warning) return;
        panel.setAttribute("data-changed", "");
        warning.setAttribute("data-changed", "");
        create.querySelector("[data-repair-machine]").replaceWith(panel);
        form.querySelector("[data-repair-warning]").replaceWith(warning);
        form.querySelector("[data-selected-site]").value = panel.dataset.site || "";
        if (updatePassport) byName(form, "EquipmentProof").value = panel.dataset.passport || "";
    }
    async function refreshSelection() {
        clearTimeout(selectionTimer);
        refreshing?.abort();
        const controller = new AbortController();
        refreshing = controller;
        const body = new URLSearchParams({
            equipmentId: equipment.value,
            subject: subject.value,
            returnUrl,
            __RequestVerificationToken: byName(form, "__RequestVerificationToken").value
        });
        try {
            const response = await fetch(endpoint("/selection"), {
                method: "POST", body, headers: background, signal: controller.signal
            });
            if (controller.signal.aborted) return;
            if (!response.ok) {
                if (response.status === 404) byName(form, "EquipmentProof").value = "";
                throw new Error(response.status === 404 ? "Оборудование больше недоступно. Выберите рабочий паспорт повторно." :
                    response.status === 401 ? "Сеанс завершён. Войдите снова." : "Не удалось обновить данные оборудования.");
            }
            const updated = html(await response.text());
            if (!controller.signal.aborted) changeSelection(updated, !byName(form, "EquipmentProof").value);
        } catch (error) {
            if (!controller.signal.aborted) showMessage(error instanceof TypeError ? "Нет связи. Повторите выбор." : error.message, true);
        }
    }
    equipment.addEventListener("change", () => {
        byName(form, "EquipmentProof").value = "";
        form.querySelector("[data-selected-site]").value = "";
        refreshSelection();
    });
    subject.addEventListener("input", () => {
        if (!equipment.value) return;
        clearTimeout(selectionTimer);
        refreshing?.abort();
        const distinct = byName(form, "DistinctFault");
        if (distinct) distinct.checked = false;
        byName(form, "DuplicateProof").value = "";
        selectionTimer = setTimeout(refreshSelection, 400);
    });
    async function findMachines(focus) {
        picker?.abort();
        const request = new AbortController();
        picker = request;
        const field = byName(form, "equipmentSearch");
        const url = endpoint("/equipment-options");
        url.searchParams.set("q", field.value);
        try {
            const response = await fetch(url, { headers: background, signal: request.signal, cache: "no-store" });
            if (!response.ok) throw new Error(response.status === 401 ? "Сеанс завершён. Войдите снова." : "Поиск оборудования недоступен.");
            const items = await response.json();
            if (request.signal.aborted) return;
            const chosen = equipment.selectedOptions[0];
            equipment.replaceChildren(new Option("Выберите оборудование", ""));
            if (chosen?.value && !items.some(item => String(item.id) === chosen.value))
                equipment.add(chosen);
            for (const item of items) equipment.add(new Option(item.name, item.id));
            if (chosen?.value) equipment.value = chosen.value;
            if (focus) equipment.focus();
            if (!items.length) showMessage("Доступных рабочих паспортов по этому поиску нет.");
            else message.hidden = true;
        } catch (error) {
            if (!request.signal.aborted) showMessage(error instanceof TypeError ? "Нет связи. Повторите поиск." : error.message, true);
        }
    }
    let pickerTimer;
    byName(form, "equipmentSearch").addEventListener("input", () => {
        clearTimeout(pickerTimer);
        picker?.abort();
        pickerTimer = setTimeout(() => findMachines(false), 400);
    });

    function fileSize(bytes) {
        const mib = 1024 * 1024;
        return bytes >= mib ? (bytes / mib).toLocaleString("ru-RU", { maximumFractionDigits: 2 }) + " МиБ" :
            Math.max(1, Math.ceil(bytes / 1024)) + " КиБ";
    }
    function validateFiles(batch) {
        const mib = 1024 * 1024;
        if (batch.length > 5) return "Допускается до 5 файлов.";
        let total = 0;
        for (const file of batch) {
            if (!/\.(pdf|jpe?g|png)$/i.test(file.name)) return "Файл «" + file.name + "»: выберите PDF, PNG или JPEG.";
            if ([...file.name].length > 180) return "Файл «" + file.name + "»: имя должно содержать до 180 символов.";
            if (!file.size || file.size > 20 * mib) return "Файл «" + file.name + "»: допустимый размер от 1 байта до 20 МиБ.";
            total += file.size;
        }
        return total > 50 * mib ? "Общий размер файлов должен быть не больше 50 МиБ." : null;
    }
    function synchronizeFiles() {
        const data = new DataTransfer();
        for (const file of selectedFiles) data.items.add(file);
        files.files = data.files;
    }
    function addFiles(batch) {
        dirty = true;
        const proposed = [...selectedFiles, ...batch];
        const error = validateFiles(proposed);
        fileError.hidden = error === null;
        fileError.textContent = error || "";
        files.setCustomValidity(error || "");
        if (!error) {
            selectedFiles = proposed;
            for (const file of batch) {
                const row = document.createElement("li");
                const text = document.createElement("div");
                const name = document.createElement("strong");
                const size = document.createElement("small");
                const remove = document.createElement("button");
                name.textContent = file.name;
                size.textContent = fileSize(file.size);
                remove.type = "button";
                remove.textContent = "×";
                remove.setAttribute("aria-label", "Убрать " + file.name);
                remove.addEventListener("click", () => {
                    if (row.hasAttribute("data-leaving")) return;
                    selectedFiles = selectedFiles.filter(entry => entry !== file);
                    synchronizeFiles();
                    row.setAttribute("data-leaving", "");
                    remove.disabled = true;
                    files.focus();
                    Promise.allSettled(row.getAnimations().map(animation => animation.finished)).then(() => row.remove());
                });
                text.append(name, size);
                row.append(text, remove);
                fileList.append(row);
            }
        } else {
            const dismiss = document.createElement("button");
            dismiss.type = "button";
            dismiss.className = "button button--outline";
            dismiss.textContent = "Продолжить с прежним набором";
            dismiss.addEventListener("click", () => {
                files.setCustomValidity("");
                fileError.hidden = true;
                files.focus();
            });
            fileError.append(" ", dismiss);
        }
        synchronizeFiles();
    }
    files.addEventListener("change", () => addFiles(Array.from(files.files)));
    function dragging(event) {
        if (!event.dataTransfer?.types.includes("Files")) return;
        event.preventDefault();
        drop.setAttribute("data-drag", "");
    }
    drop.addEventListener("dragenter", dragging);
    drop.addEventListener("dragover", dragging);
    drop.addEventListener("dragleave", event => {
        if (!drop.contains(event.relatedTarget)) drop.removeAttribute("data-drag");
    });
    drop.addEventListener("drop", event => {
        event.preventDefault();
        drop.removeAttribute("data-drag");
        addFiles(Array.from(event.dataTransfer.files));
    });

    function busyState(state) {
        busy = state;
        submit.setAttribute("aria-disabled", String(state));
        submit.querySelector("span").textContent = state ? "Сохранение…" : "Создать заявку";
        form.setAttribute("aria-busy", String(state));
        progress.hidden = !state;
        progress.removeAttribute("value");
    }
    form.addEventListener("submit", event => {
        event.preventDefault();
        if (busy) return;
        if (event.submitter?.value === "select") {
            clearTimeout(pickerTimer);
            findMachines(true);
            return;
        }
        clearTimeout(selectionTimer);
        refreshing?.abort();
        persist();
        message.hidden = true;
        const body = new FormData(form);
        const request = new XMLHttpRequest();
        request.open("POST", form.action);
        request.setRequestHeader("X-Requested-With", "XMLHttpRequest");
        request.upload.addEventListener("progress", event => {
            if (!event.lengthComputable) return;
            progress.max = event.total;
            progress.value = event.loaded;
            if (event.loaded === event.total) progress.removeAttribute("value");
        });
        request.addEventListener("load", () => {
            if (request.status === 200) {
                try {
                    const destination = safeDestination(JSON.parse(request.responseText).url);
                    if (destination) {
                        forget();
                        leave(destination);
                        return;
                    }
                } catch { }
            }
            busyState(false);
            if ([400, 409, 422].includes(request.status)) {
                const document = html(request.responseText);
                const errors = document.querySelector(".request-errors");
                if (errors) {
                    form.querySelector(".request-errors").replaceWith(errors);
                    if (document.querySelector("[data-repair-machine]")?.dataset.passport) changeSelection(document);
                    else {
                        byName(form, "EquipmentProof").value = "";
                        equipment.value = "";
                        changeSelection(document);
                    }
                    errors.tabIndex = -1;
                    errors.focus();
                    return;
                }
                if (request.status === 400) { showMessage("Форма устарела. Проверьте сеанс и откройте её заново.", true); return; }
            }
            if (request.status === 413) { showMessage("Размер отправки превышает допустимый. Проверьте вложения.", true); return; }
            recovery.hidden = false;
            const id = request.getResponseHeader("X-Correlation-Id");
            showMessage(request.status === 401 ? "Сеанс завершён. Войдите снова и проверьте результат." :
                "Не удалось получить результат. Проверьте его по ключу отправки." +
                (id ? " Код обращения " + id + "." : ""), true);
        });
        request.addEventListener("error", () => {
            busyState(false);
            recovery.hidden = false;
            showMessage("Связь прервалась. Проверьте результат перед повторной отправкой.", true);
        });
        busyState(true);
        request.send(body);
    });
})();
