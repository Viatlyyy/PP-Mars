"use strict";

(() => {
    const page = document.querySelector("[data-equipment-page]");
    if (!page) return;

    const panel = page.querySelector("[data-equipment-panel]");
    const isPlainClick = event => event.button === 0 && !event.ctrlKey && !event.metaKey && !event.shiftKey && !event.altKey;
    const formSnapshot = form => JSON.stringify(Array.from(form.elements)
        .filter(control => ["input", "select", "textarea"].includes(control.localName) && control.type !== "hidden")
        .map(control => control.type === "file"
            ? Array.from(control.files, file => [file.name, file.size, file.lastModified])
            : control.type === "checkbox" ? control.checked : control.value));
    const original = new Map(Array.from(page.querySelectorAll("[data-equipment-edit]"), form => [form, formSnapshot(form)]));
    let sending = false;
    let leaving = false;

    function dirty() {
        return [...original].some(([form, value]) => form.dataset.equipmentRejected || formSnapshot(form) !== value);
    }

    addEventListener("beforeunload", event => {
        if (sending || leaving || !dirty()) return;
        event.preventDefault();
        event.returnValue = "";
    });
    addEventListener("pageshow", () => {
        sending = false;
        leaving = false;
        page.querySelectorAll('button[aria-disabled="true"]').forEach(button => button.removeAttribute("aria-disabled"));
    });

    function closePanel(link) {
        if (leaving || !panel) return;
        if (dirty() && !confirm("Закрыть форму? Несохранённые изменения будут потеряны.")) return;
        leaving = true;
        panel.inert = true;
        panel.classList.add("equipment-panel--closing");
        const afterMotion = panel.getAnimations().map(animation => animation.finished);
        Promise.allSettled(afterMotion).then(() => location.assign(link.href));
    }

    page.addEventListener("click", event => {
        const link = event.target.closest("[data-equipment-close]");
        if (link && isPlainClick(event)) {
            event.preventDefault();
            closePanel(link);
            return;
        }
        const row = event.target.closest("[data-equipment-row]");
        if (row && isPlainClick(event) && !event.target.closest("a, button, input, select, label") && !getSelection().toString())
            row.querySelector("a").click();

        const menu = page.querySelector(".equipment-action-menu[open]");
        if (menu && !event.target.closest(".equipment-action-menu"))
            menu.open = false;
    });

    page.addEventListener("keydown", event => {
        if (event.key !== "Escape" || event.defaultPrevented) return;
        const discloser = event.target.closest("details[open]");
        if (discloser) {
            event.preventDefault();
            discloser.open = false;
            discloser.querySelector("summary").focus();
        } else if (panel) {
            event.preventDefault();
            closePanel(panel.querySelector("[data-equipment-close]"));
        }
    });

    function validateFiles(form) {
        const inputs = Array.from(form.querySelectorAll('input[type="file"]:not(:disabled)'));
        const files = inputs.flatMap(input => Array.from(input.files, file => ({ file, input })));
        if (files.length > 5) return "За одну отправку можно выбрать до пяти файлов.";
        if (files.reduce((total, item) => total + item.file.size, 0) > 50 * 1024 ** 2)
            return "Суммарный размер файлов превышает 50 МиБ.";
        for (const { file, input } of files) {
            const isPhoto = input.matches("[data-equipment-document-file]") &&
                input.closest("[data-equipment-file-row]").querySelector("[data-equipment-document-kind]").value === "Photo";
            const extension = isPhoto ? /\.(?:jpe?g|png)$/i : /\.(?:pdf|jpe?g|png)$/i;
            if (!extension.test(file.name))
                return `Формат файла «${file.name}» не поддерживается.`;
            if (file.size === 0) return `Файл «${file.name}» пуст.`;
            if (file.size > 20 * 1024 ** 2) return `Файл «${file.name}» превышает 20 МиБ.`;
        }
        return "";
    }

    function fileMessage(form, message) {
        const feedback = form.querySelector("[data-equipment-file-message]");
        if (!feedback) return;
        feedback.textContent = message;
        feedback.hidden = !message;
        if (message) feedback.focus();
    }

    page.addEventListener("submit", event => {
        const form = event.target.closest("[data-equipment-edit]");
        if (!form) return;
        if (sending) {
            event.preventDefault();
            return;
        }
        const message = validateFiles(form);
        if (message) {
            event.preventDefault();
            fileMessage(form, message);
            return;
        }
        sending = true;
        event.submitter?.setAttribute("aria-disabled", "true");
    });

    function setupPeople() {
        const site = panel?.querySelector("[data-equipment-site]");
        const people = panel?.querySelector("[data-equipment-person]");
        if (!site || !people) return;
        const update = () => {
            for (const option of [...people.options].slice(1)) {
                option.disabled = !site.value || !option.dataset.sites.split(" ").includes(site.value);
                option.hidden = option.disabled;
            }
            if (people.selectedOptions[0]?.disabled) people.value = "";
        };
        update();
        site.addEventListener("change", update);
        original.set(people.form, formSnapshot(people.form));
    }

    function setupUploads(form) {
        const list = form.querySelector("[data-equipment-upload-list]");
        const add = form.querySelector("[data-equipment-add-document]");
        const rowTemplate = form.querySelector("template[data-equipment-document-template]");

        function updateKind(row) {
            const kind = row.querySelector("[data-equipment-document-kind]").value;
            const evidence = row.querySelector("[data-equipment-photo-evidence]");
            evidence.hidden = kind !== "Photo";
            evidence.open = kind === "Photo";
            for (const input of evidence.querySelectorAll("input, textarea")) input.disabled = evidence.hidden;
            const file = row.querySelector("[data-equipment-document-file]");
            file.accept = kind === "Photo" ? ".jpg,.jpeg,.png" : ".pdf,.jpg,.jpeg,.png";
            const replace = row.querySelector("[data-equipment-document-replace]");
            if (replace) {
                for (const option of [...replace.options].slice(1)) {
                    option.disabled = option.dataset.kind !== kind;
                    option.hidden = option.disabled;
                }
                if (replace.selectedOptions[0]?.disabled) replace.value = "";
            }
        }

        function updateRows() {
            const rows = [...list.children];
            for (const [index, row] of rows.entries()) {
                row.querySelector("[data-equipment-document-number]").textContent = index + 1;
                for (const control of row.querySelectorAll("[name], [id], [for]")) {
                    for (const attribute of ["name", "id", "for"]) {
                        const value = control.getAttribute(attribute);
                        if (value) control.setAttribute(attribute, value.replace(/DOC_INDEX|(?<=Documents\[)\d+|(?<=document-)\d+/g, index));
                    }
                }
                row.querySelector("[data-equipment-remove-document]").hidden = rows.length === 1;
                updateKind(row);
            }
            add.hidden = rows.length === 5;
        }

        add.addEventListener("click", () => {
            if (list.children.length >= 5) return;
            list.append(rowTemplate.content.cloneNode(true));
            updateRows();
            list.lastElementChild.querySelector("select").focus();
        });
        list.addEventListener("click", event => {
            const remove = event.target.closest("[data-equipment-remove-document]");
            if (!remove || list.children.length < 2) return;
            const row = remove.closest("[data-equipment-file-row]");
            const next = row.nextElementSibling ?? row.previousElementSibling;
            row.remove();
            updateRows();
            fileMessage(form, "");
            next.querySelector("select").focus();
        });
        list.addEventListener("change", event => {
            const kind = event.target.closest("[data-equipment-document-kind]");
            if (kind) updateKind(kind.closest("[data-equipment-file-row]"));
            if (kind || event.target.type === "file") fileMessage(form, validateFiles(form));
        });
        updateRows();
        original.set(form, formSnapshot(form));
    }

    setupPeople();
    for (const form of page.querySelectorAll("[data-equipment-upload]")) setupUploads(form);
    if (panel)
        (panel.querySelector(".validation-summary-errors") ?? panel.querySelector("h2")).focus({ preventScroll: false });
    else
        if (page.querySelector(".validation-summary-errors"))
            page.querySelector(".validation-summary-errors").focus();
        else if (location.hash.startsWith("#equipment-"))
            document.getElementById(location.hash.slice(1))?.focus();

    const filters = page.querySelector("[data-equipment-filters]");
    if (!filters || panel) return;

    const search = filters.elements.q;
    const results = page.querySelector("[data-equipment-results]");
    const status = page.querySelector("[data-equipment-status]");
    const errorPanel = page.querySelector("[data-equipment-error]");
    const create = page.querySelector("[data-equipment-create]");
    let debounce;
    let pending;
    let latestUrl;

    function listUrl() {
        const url = new URL(filters.action);
        for (const [key, value] of new FormData(filters)) {
            const item = key === "q" ? value.trim() : value;
            if (item && (key !== "size" || item !== "10")) url.searchParams.append(key, item);
        }
        return url;
    }

    function setBusy(busy) {
        results.toggleAttribute("data-equipment-pending", busy);
        results.querySelector("section").setAttribute("aria-busy", String(busy));
        status.textContent = busy ? "Обновляем реестр…" : "";
    }

    function stopPending() {
        clearTimeout(debounce);
        pending?.abort();
        pending = undefined;
        setBusy(false);
    }

    function syncFilters(url) {
        for (const field of filters.querySelectorAll("input, select")) {
            if (field.type === "checkbox")
                field.checked = url.searchParams.get(field.name) === field.value;
            else field.value = url.searchParams.get(field.name) ?? (field.name === "size" ? "10" : "");
        }
        if (filters.elements.archived) {
            const archived = filters.elements.archived.checked;
            filters.elements.attention.disabled = archived;
            filters.elements.status.disabled = archived;
        }
    }

    async function load(url, { remember = true, focus = false } = {}) {
        stopPending();
        const request = new AbortController();
        latestUrl = url;
        pending = request;
        errorPanel.hidden = true;
        setBusy(true);
        try {
            const response = await fetch(url, { cache: "no-store", headers: { "X-Equipment-Fragment": "list" }, signal: request.signal });
            if (pending !== request) return;
            if (response.redirected || response.status === 401 || response.status === 403) {
                location.assign(url);
                return;
            }
            if (!response.ok) throw new Error("Реестр недоступен");
            const html = await response.text();
            if (pending !== request) return;
            const fragment = new DOMParser().parseFromString(html, "text/html").querySelector("[data-equipment-fragment]");
            if (!fragment) throw new Error("Неполный ответ");
            const canonical = new URL(fragment.dataset.listUrl, location.origin);
            results.querySelector("[data-equipment-fragment]").replaceWith(fragment);
            if (create && fragment.dataset.createUrl) create.href = fragment.dataset.createUrl;
            syncFilters(canonical);
            if (remember && canonical.href !== location.href) history.pushState(null, "", canonical);
            if (focus) fragment.querySelector(".equipment-table-scroll, .equipment-empty")?.focus({ preventScroll: true });
            status.textContent = `Найдено: ${fragment.dataset.total}`;
        } catch (error) {
            if (pending === request && error.name !== "AbortError") errorPanel.hidden = false;
        } finally {
            if (pending === request) {
                pending = undefined;
                results.removeAttribute("data-equipment-pending");
                results.querySelector("section").setAttribute("aria-busy", "false");
                if (!errorPanel.hidden) status.textContent = "";
            }
        }
    }

    const schedule = () => {
        stopPending();
        debounce = setTimeout(() => load(listUrl()), 400);
    };

    filters.addEventListener("submit", event => {
        event.preventDefault();
        load(listUrl());
    });
    filters.addEventListener("change", event => {
        if (event.target !== search) load(listUrl());
    });
    search.addEventListener("input", event => {
        if (!event.isComposing) schedule();
    });
    search.addEventListener("compositionend", schedule);
    page.querySelector("[data-equipment-retry]").addEventListener("click", () => {
        if (latestUrl) load(latestUrl, { focus: true });
    });
    page.addEventListener("click", event => {
        const link = event.target.closest("[data-equipment-list-link]");
        if (link && isPlainClick(event)) {
            event.preventDefault();
            load(new URL(link.href), { focus: true });
        }
    });
    addEventListener("popstate", () => {
        syncFilters(new URL(location.href));
        load(new URL(location.href), { remember: false });
    });
})();
