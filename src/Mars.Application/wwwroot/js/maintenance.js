(() => {
    'use strict';
    let page = document.querySelector('[data-maintenance-page]');
    if (!page) return;

    const headers = { 'X-Requested-With': 'XMLHttpRequest' };
    let navigation;
    let writing = false;
    let searchTimer;
    let lastLocation = location.href;
    let canLeave = false;
    let pendingRetry;
    let loadingNotice;
    const pendingKey = 'mars:maintenance:pending:' + document.body.dataset.marsAccount;
    let pendingReceipt;

    function savedReceipt() {
        try {
            const value = JSON.parse(sessionStorage.getItem(pendingKey));
            if (value?.page === location.pathname && Date.now() - value.at < 24 * 60 * 60 * 1000)
                return value;
        } catch { }
        return null;
    }

    function storeReceipt(value) {
        pendingReceipt = value;
        try {
            if (value) sessionStorage.setItem(pendingKey, JSON.stringify(value));
            else sessionStorage.removeItem(pendingKey);
        } catch { }
    }

    function dirty() {
        return page.querySelector('form[data-maint-dirty][data-dirty]');
    }

    function permitExit() {
        return !dirty() || window.confirm('В форме есть несохранённые изменения. Покинуть её?');
    }

    function targetUrl(address) {
        const url = new URL(address, location.href);
        if (url.origin !== location.origin) throw new Error('Invalid destination');
        return url;
    }

    function notice(kind, message, retry) {
        let bar = page.querySelector('[data-maint-network]');
        if (!bar) {
            bar = document.createElement('div');
            bar.className = 'maintenance-network';
            bar.dataset.maintNetwork = '';
            bar.setAttribute('role', 'status');
            bar.innerHTML = '<span class="maintenance-spinner" data-maint-spinner aria-hidden="true"></span><span data-maint-message></span><button type="button" class="button button--outline" data-maint-retry hidden>Повторить</button>';
            page.append(bar);
        }
        loadingNotice?.cancel();
        pendingRetry = retry;
        if (!kind) {
            if (bar.hidden) return;
            loadingNotice = bar.animate([{ opacity: 1 }, { opacity: 0 }], {
                duration: motion('--motion-active'), easing: ease(), fill: 'forwards'
            });
            loadingNotice.finished.then(() => {
                if (!bar.isConnected) return;
                bar.hidden = true;
                loadingNotice.cancel();
            }).catch(() => {});
            return;
        }
        bar.hidden = false;
        bar.querySelector('[data-maint-spinner]').hidden = kind !== 'loading';
        bar.querySelector('[data-maint-message]').textContent = message;
        const button = bar.querySelector('[data-maint-retry]');
        button.hidden = !retry;
        button.textContent = kind === 'error' && message.includes('Проверьте результат') ? 'Проверить результат' : 'Повторить';
    }

    const motion = name => parseFloat(getComputedStyle(document.documentElement).getPropertyValue(name)) || 170;
    const ease = () => getComputedStyle(document.documentElement).getPropertyValue('--ease').trim();

    function privateShellExit(address = '') {
        canLeave = true;
        document.querySelector('.overview-layout')?.replaceChildren();
        const login = document.querySelector('link[rel=icon]')?.getAttribute('href')?.replace(/\/img\/favicon\.svg.*$/, '/account/login') || '/account/login';
        location.replace(address || login + '?returnUrl=' + encodeURIComponent(location.pathname + location.search));
    }

    function responsePage(html) {
        const parsed = new DOMParser().parseFromString(html, 'text/html');
        const replacement = parsed.querySelector('[data-maintenance-page]');
        if (!replacement) throw new Error('No maintenance page');
        return { replacement, title: parsed.querySelector('title')?.textContent };
    }

    function restoreFiles(form, previous) {
        if (!form) return;
        previous.forEach((files, index) => {
            const input = form.querySelectorAll('input[type=file]')[index];
            if (!input || !files.length) return;
            setFiles(input, files);
        });
    }

    function itemEdit(payload, form) {
        const intent = payload.get('intent');
        const rows = form.querySelectorAll('.maintenance-edit-item');
        if (intent === 'add-item') return { action: intent, index: rows.length, rows };
        return typeof intent === 'string' && /^(move-up|move-down|remove-item):(\d+)$/.test(intent) ?
            { action: intent.split(':')[0], index: Number(intent.split(':')[1]), rows } : null;
    }

    function animateEditedItems(edit) {
        const rows = page.querySelectorAll('.maintenance-edit-item');
        if (!rows.length) return null;
        const {action, index, positions} = edit;
        const destination = action === 'move-up' ? index - 1 : action === 'move-down' ? index + 1 : index;
        const row = rows[Math.min(destination, rows.length - 1)];
        const timing = { duration: motion('--motion-toggle'), easing: ease() };
        if (action === 'add-item' && rows[index]) {
            row.animate([{ opacity: 0, transform: 'translateY(-.35rem)' }, { opacity: 1, transform: 'translateY(0)' }], timing);
        } else if (positions && rows[index] && rows[destination]) {
            for (const [from, to] of [[index, destination], [destination, index]]) {
                const offset = positions[from] - (rows[to].offsetTop - rows[0].offsetTop);
                rows[to].animate([{ transform: 'translateY(' + offset + 'px)' }, { transform: 'translateY(0)' }], timing);
            }
        }
        return row?.querySelector('[data-maint-item-text]');
    }

    function apply(html, url, options = {}) {
        const { replacement, title } = responsePage(html);
        const oldPanel = page.querySelector('[data-maint-panel]');
        const marker = options.key;
        const oldChecks = new Map(Array.from(page.querySelectorAll('[data-check-position]'),
            item => [item.dataset.checkPosition, item.dataset.checkOutcome]));
        const oldProgress = page.querySelector('.maintenance-progress progress')?.value;
        const oldStatus = page.querySelector('[data-maint-task-status]')?.textContent.trim();
        page.replaceWith(replacement);
        page = replacement;
        page.dataset.maintSwapped = '';
        if (title) document.title = title;
        else if (page.dataset.maintTitle) document.title = page.dataset.maintTitle + ' — МАРС';

        if (options.push && lastLocation !== url.href) history.pushState({ maintenance: true }, '', url.href);
        lastLocation = url.href;

        if (options.command) {
            for (const item of page.querySelectorAll('[data-check-position]')) {
                if (oldChecks.has(item.dataset.checkPosition) && oldChecks.get(item.dataset.checkPosition) !== item.dataset.checkOutcome)
                    item.dataset.maintUpdated = '';
            }
            const progress = page.querySelector('.maintenance-progress');
            if (progress && progress.querySelector('progress').value !== oldProgress) progress.dataset.maintUpdated = '';
            const status = page.querySelector('[data-maint-task-status]');
            if (status && status.textContent.trim() !== oldStatus) status.dataset.maintUpdated = '';
        }
        if (options.openFilters) {
            const filters = page.querySelector('.maintenance-filter-more');
            if (filters) filters.open = true;
        }
        const editedItem = options.itemEdit && animateEditedItems(options.itemEdit);
        const form = options.failedAction && Array.from(page.querySelectorAll('form[data-maint-command]')).find(candidate =>
            candidate.action === options.failedAction && candidate.closest('details')?.open !== false);
        restoreFiles(form, options.files || []);
        if (options.dirty && form) form.dataset.dirty = '';
        if (options.searchName && !page.querySelector('[role=alert]')) {
            const input = page.querySelector('input[type=search][name="' + CSS.escape(options.searchName) + '"]');
            if (input) {
                input.focus({ preventScroll: true });
                if (input.setSelectionRange) {
                    try { input.setSelectionRange(input.value.length, input.value.length); } catch { }
                }
                return;
            }
        }

        const alert = page.querySelector('[role=alert][tabindex], .validation-summary-errors[tabindex]');
        const hash = url.hash.length > 1 ? document.getElementById(decodeURIComponent(url.hash.slice(1))) : null;
        const returningDay = marker === 'back-to-day' && url.searchParams.get('day');
        const dayCell = returningDay && page.querySelector('[data-day="' + CSS.escape(returningDay) + '"]');
        const sameControl = dayCell ?
            dayCell.querySelector('.maintenance-more') || dayCell.querySelector('.maintenance-day-number') :
            marker && page.querySelector('[data-maint-key="' + CSS.escape(marker) + '"]');
        const isCalendarSelection = marker?.startsWith('day-') || marker?.startsWith('task-');
        const newPanel = page.querySelector('[data-maint-panel]');
        const selectPanel = (!oldPanel || options.newPanel || oldPanel.id !== newPanel?.id) && isCalendarSelection;
        const focus = alert || editedItem || (hash ? hash.querySelector('[data-maint-focus]') : null) ||
            (selectPanel ? newPanel?.querySelector('[data-maint-focus]') : null) ||
            sameControl || page.querySelector('[data-maint-focus], #page-title');
        focus?.focus({ preventScroll: true });
        if (hash) hash.scrollIntoView({ block: 'start' });
        else if (dayCell && sameControl) sameControl.scrollIntoView({ block: 'nearest', inline: 'nearest' });
        else if (!options.keepScroll) window.scrollTo(0, 0);
    }

    async function read(address, options = {}) {
        const url = targetUrl(address);
        const control = new AbortController();
        navigation?.abort();
        navigation = control;
        const panel = page.contains(options.closePanel) ? options.closePanel : null;
        let closed;
        if (panel) {
            panel.dataset.maintClosing = '';
            control.signal.addEventListener('abort', () => { delete panel.dataset.maintClosing; }, { once: true });
            const animation = panel.getAnimations().find(effect => effect.animationName === 'maintenance-close');
            closed = animation?.finished.catch(() => {});
        }
        notice('loading', 'Загрузка…');
        try {
            const response = await fetch(url, { headers, signal: control.signal, cache: 'no-store' });
            if (control !== navigation) return false;
            if (response.status === 401 || response.redirected && new URL(response.url).pathname.endsWith('/account/login')) {
                privateShellExit(response.redirected ? response.url : '');
                return false;
            }
            if (response.status === 403 && !options.command) {
                canLeave = true;
                document.querySelector('.overview-layout')?.replaceChildren();
                location.assign(url);
                return false;
            }
            if (response.status === 404 && location.pathname === url.pathname) {
                canLeave = true;
                document.querySelector('.overview-layout')?.replaceChildren();
                location.assign(url);
                return false;
            }
            if (!response.ok && response.status !== 422) throw new Error('Read failed');
            const html = await response.text();
            if (control !== navigation) return false;
            const active = document.activeElement;
            if (options.searchName && active instanceof HTMLInputElement && active.name === options.searchName &&
                active.value.trim() !== (url.searchParams.get(active.name) || '')) {
                notice(null);
                return false;
            }
            if (closed) await closed;
            if (control !== navigation) return false;
            apply(html, url, options);
            return true;
        } catch (error) {
            if (control === navigation && error.name !== 'AbortError') {
                notice('error', 'Не удалось обновить страницу. Повторите загрузку.', () => read(url, options));
            }
            return false;
        } finally {
            if (control === navigation) {
                navigation = undefined;
                if (panel?.isConnected) delete panel.dataset.maintClosing;
            }
        }
    }

    function filter(form, input) {
        const url = targetUrl(form.action);
        url.search = '';
        for (const [key, value] of new FormData(form)) if (value !== '') url.searchParams.append(key, value);
        return read(url, {
            push: true, keepScroll: true, searchName: input?.name,
            openFilters: Boolean(form.querySelector('details[open]'))
        });
    }

    function receiptUrl(form, payload, action) {
        const key = payload.get('CommandId');
        const url = targetUrl(form.dataset.maintStatusUrl || form.dataset.maintStatus || action);
        if (!form.dataset.maintStatusUrl && !form.dataset.maintStatus) url.pathname += '/status';
        if (key) url.searchParams.set('commandId', key);
        for (const name of ['ReturnUrl', 'historyPage', 'beforeComment', 'afterComment', 'filePage']) {
            if (payload.get(name) && !url.searchParams.has(name))
                url.searchParams.set(name, payload.get(name));
        }
        return url;
    }

    async function recover(url, retry, afterReload = false) {
        try {
            const receipt = await fetch(url, { headers, cache: 'no-store' });
            if (receipt.status === 401 || receipt.status === 403) {
                privateShellExit();
                return;
            }
            if (receipt.ok && receipt.headers.get('Content-Type')?.includes('json')) {
                const state = await receipt.json();
                if (state.url) {
                    storeReceipt(null);
                    const destination = targetUrl(state.url);
                    if (destination.pathname.endsWith('/maintenance/templates')) {
                        canLeave = true;
                        location.assign(destination);
                        return;
                    }
                    if (await read(destination, { command: true, push: true, keepScroll: true })) return;
                }
            }
        } catch { }
        if (afterReload) {
            notice('error', 'Результат пока не подтверждён. Проверьте его повторно или начните новую операцию осознанно.', retry);
            return;
        }
        notice('error', 'Результат не подтверждён. Можно повторить отправку той же формы.', retry);
    }

    async function send(form, payload, action) {
        if (writing) return;
        writing = true;
        const business = !payload.get('intent') || payload.get('intent') === 'save';
        const statusUrl = business ? receiptUrl(form, payload, action) : null;
        if (statusUrl)
            storeReceipt({ page: location.pathname, url: statusUrl.href, at: Date.now() });
        navigation?.abort();
        navigation = undefined;
        const submitters = form.querySelectorAll('button[type=submit], input[type=submit]');
        submitters.forEach(button => button.setAttribute('aria-disabled', 'true'));
        form.setAttribute('aria-busy', 'true');
        notice('loading', 'Отправка…');
        try {
            const response = await fetch(action, { headers, method: 'POST', body: payload, cache: 'no-store' });
            if (response.status === 401 || response.redirected && new URL(response.url).pathname.endsWith('/account/login')) {
                privateShellExit(response.redirected ? response.url : '');
                return;
            }
            if (response.status === 403 || response.status === 404) {
                if (business) storeReceipt(null);
                if (response.status === 404) {
                    canLeave = true;
                    document.querySelector('.overview-layout')?.replaceChildren();
                    location.reload();
                    return;
                }
                notice('error', 'Действие недоступно. Обновите карточку для проверки доступа.', () => {
                    canLeave = true;
                    location.reload();
                });
                return;
            }
            if (response.ok && response.headers.get('Content-Type')?.includes('json')) {
                const { url } = await response.json();
                if (!url) throw new Error('Missing receipt');
                if (business) storeReceipt(null);
                const destination = targetUrl(url);
                if (destination.pathname.endsWith('/maintenance/templates')) {
                    canLeave = true;
                    location.assign(destination);
                    return;
                }
                if (!await read(destination, { command: true, push: true, keepScroll: true }))
                    notice('error', 'Изменение сохранено. Откройте актуальную карточку.', () =>
                        read(destination, { command: true, push: true, keepScroll: true }));
                return;
            }
            if (response.ok || [400, 409, 422].includes(response.status)) {
                if (business) storeReceipt(null);
                const files = Array.from(form.querySelectorAll('input[type=file]'), input => Array.from(input.files));
                const html = await response.text();
                const edit = response.ok ? itemEdit(payload, form) : null;
                if (edit?.action === 'remove-item' && edit.rows[edit.index]) {
                    await edit.rows[edit.index].animate([{ opacity: 1 }, { opacity: 0 }], {
                        duration: motion('--motion-active'), easing: ease(), fill: 'forwards'
                    }).finished.catch(() => {});
                }
                if (edit?.action.startsWith('move-'))
                    edit.positions = Array.from(edit.rows, row => row.offsetTop - edit.rows[0].offsetTop);
                apply(html, targetUrl(location.href), {
                    keepScroll: true, failedAction: form.action, files, itemEdit: edit, dirty: Boolean(form.dataset.dirty !== undefined)
                });
                return;
            }
            throw new Error('Write failed');
        } catch {
            if (payload.get('intent') && payload.get('intent') !== 'save') {
                notice('error', 'Не удалось обновить форму. Введённые данные сохранены.', () => send(form, payload, action));
            } else {
                notice('error', 'Ответ не получен. Проверьте результат перед повтором.',
                    () => recover(statusUrl, () => send(form, payload, action)));
            }
        } finally {
            writing = false;
            if (form.isConnected) {
                form.removeAttribute('aria-busy');
                submitters.forEach(button => button.removeAttribute('aria-disabled'));
            }
        }
    }

    function setFiles(input, files) {
        const transfer = new DataTransfer();
        files.forEach(file => transfer.items.add(file));
        input.files = transfer.files;
        input.dispatchEvent(new Event('input', { bubbles: true }));
        input.dispatchEvent(new Event('change', { bubbles: true }));
    }

    function fileList(input) {
        const list = input.closest('[data-maint-upload]')?.querySelector('.maintenance-selected-files');
        if (!list) return;
        list.replaceChildren(...Array.from(input.files, (file, index) => {
            const row = document.createElement('li');
            const name = document.createElement('span');
            name.textContent = file.name;
            const remove = document.createElement('button');
            remove.className = 'button button--outline';
            remove.type = 'button';
            remove.textContent = 'Удалить';
            remove.setAttribute('aria-label', 'Убрать файл ' + file.name);
            remove.addEventListener('click', () => {
                const remaining = Array.from(input.files).filter((_, position) => position !== index);
                const animation = row.animate([{ opacity: 1 }, { opacity: 0 }], {
                    duration: motion('--motion-active'), easing: ease(), fill: 'forwards'
                });
                animation.finished.then(() => {
                    setFiles(input, remaining);
                    input.focus();
                }).catch(() => {});
            }, { once: true });
            row.append(name, remove);
            return row;
        }));
    }

    function plannedEnd(form) {
        const start = form.querySelector('[name=PlannedStart]')?.value;
        const minutes = Number(form.querySelector('[name=PlannedMinutes]')?.value);
        const end = form.querySelector('[data-maint-end]');
        if (!end || !start || !Number.isInteger(minutes) || minutes < 15 || minutes > 1440) return;
        const future = new Date(Date.parse(start + 'Z') + minutes * 60_000);
        if (Number.isNaN(future.getTime())) return;
        const formatted = new Intl.DateTimeFormat('ru-RU', {
            timeZone: 'UTC', dateStyle: 'short', timeStyle: 'short'
        }).format(future);
        if (end.value !== undefined) end.value = formatted;
        else end.textContent = formatted;
    }

    document.addEventListener('submit', event => {
        const form = event.target;
        if (!page.contains(form)) return;
        if (event.submitter?.matches('[data-maint-find]')) {
            clearTimeout(searchTimer);
            if (writing || !permitExit()) event.preventDefault();
            return;
        }
        if (form.matches('[data-maint-filter]')) {
            event.preventDefault();
            if (!writing && permitExit()) filter(form);
        } else if (form.matches('[data-maint-command]')) {
            event.preventDefault();
            if (!writing) {
                const payload = new FormData(form, event.submitter);
                const action = targetUrl(form.action);
                if (pendingReceipt && pendingReceipt.page === location.pathname &&
                    (!payload.get('intent') || payload.get('intent') === 'save') &&
                    receiptUrl(form, payload, action).href !== pendingReceipt.url &&
                    !window.confirm('Результат предыдущей отправки ещё не подтверждён. Начать новую операцию?')) return;
                send(form, payload, action);
            }
        } else if (form.matches('[data-maint-dirty]')) {
            canLeave = true;
        }
    });

    document.addEventListener('input', event => {
        if (!page.contains(event.target)) return;
        const control = event.target;
        const form = control.closest('form');
        if (form?.matches('[data-maint-dirty]')) form.dataset.dirty = '';
        if (form && control.matches('[name=PlannedStart], [name=PlannedMinutes]')) plannedEnd(form);
        if (control.matches('[data-maint-search]') && form?.matches('[data-maint-filter]')) {
            clearTimeout(searchTimer);
            searchTimer = setTimeout(() => {
                if (control.isConnected && !writing && !dirty()) filter(form, control);
            }, 400);
        }
    });

    document.addEventListener('change', event => {
        const control = event.target;
        if (!page.contains(control)) return;
        if (control.matches('[data-maint-site]') && !writing && !dirty()) filter(control.form);
        if (control.matches('[data-maint-upload] input[type=file]')) fileList(control);
    });

    document.addEventListener('click', event => {
        if (!page.contains(event.target)) return;
        if (event.target.closest('[data-maint-retry]')) pendingRetry?.();
        const collapse = event.target.closest('[data-maint-collapse]');
        if (collapse) {
            const details = collapse.closest('details');
            if (details && permitExit()) {
                const form = collapse.closest('form');
                if (form) delete form.dataset.dirty;
                details.open = false;
                details.querySelector('summary')?.focus();
            }
            return;
        }
        const filters = event.target.closest('.maintenance-filter-more > summary');
        if (filters && filters.parentElement.open) {
            event.preventDefault();
            const parent = filters.parentElement;
            const panel = parent.querySelector('.maintenance-filter-fields');
            if (panel.getAnimations().some(animation => animation.id === 'filter-close')) return;
            const transition = panel.animate([{ opacity: 1, transform: 'translateY(0)' }, { opacity: 0, transform: 'translateY(-3px)' }], {
                id: 'filter-close', duration: motion('--motion-toggle'), easing: ease()
            });
            transition.finished.then(() => { parent.open = false; }).catch(() => {});
            return;
        }
        const link = event.target.closest('a[data-maint-nav]');
        if (!link || !link.pathname.split("/").includes("maintenance") || link.target || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
        event.preventDefault();
        if (writing || !permitExit()) return;
        clearTimeout(searchTimer);
        const key = link.dataset.maintKey || '';
        const close = link.hasAttribute('data-maint-close');
        read(link.href, {
            push: true, key, closePanel: close ? link.closest('[data-maint-panel]') : null, newPanel: !close,
            keepScroll: key.startsWith('day-') || key.startsWith('task-') || Boolean(link.hash)
        });
    });

    document.addEventListener('keydown', event => {
        if (event.key !== 'Escape' || !page.contains(event.target)) return;
        const details = event.target.closest('details[open]');
        if (details && details.closest('[data-maintenance-page]')) {
            const summary = details.querySelector(':scope > summary');
            if (details.classList.contains('maintenance-filter-more')) summary?.click();
            else if (permitExit()) {
                details.open = false;
                summary?.focus();
            }
            event.preventDefault();
        } else {
            const close = page.querySelector('[data-maint-close]');
            if (close) { close.click(); event.preventDefault(); }
        }
    });

    for (const type of ['dragover', 'dragleave', 'drop']) {
        document.addEventListener(type, event => {
            const upload = event.target.closest('[data-maint-upload]');
            if (!upload || !page.contains(upload)) return;
            if (type === 'dragover') {
                event.preventDefault();
                upload.dataset.dragover = '';
            } else if (type === 'dragleave' && !upload.contains(event.relatedTarget) || type === 'drop') {
                delete upload.dataset.dragover;
                if (type === 'drop') {
                    event.preventDefault();
                    const input = upload.querySelector('input[type=file]');
                    if (input && event.dataTransfer?.files.length)
                        setFiles(input, [...input.files, ...event.dataTransfer.files]);
                }
            }
        });
    }

    addEventListener('popstate', () => {
        if (writing || !permitExit()) {
            history.pushState({ maintenance: true }, '', lastLocation);
            return;
        }
        clearTimeout(searchTimer);
        read(location.href, { keepScroll: true });
    });
    const restoredReceipt = savedReceipt();
    if (restoredReceipt) {
        pendingReceipt = restoredReceipt;
        const check = () => recover(targetUrl(restoredReceipt.url), check, true);
        notice('error', 'Предыдущая отправка осталась без ответа. Проверьте результат.', check);
        const retry = page.querySelector('[data-maint-retry]');
        if (retry) retry.textContent = 'Проверить результат';
    }

    addEventListener('beforeunload', event => {
        if (!canLeave && dirty()) { event.preventDefault(); event.returnValue = ''; }
    });
    addEventListener('pageshow', event => {
        if (event.persisted) {
            canLeave = true;
            document.querySelector('.overview-layout')?.replaceChildren();
            location.reload();
        }
    });
})();
