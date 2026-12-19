(() => {
    'use strict';
    const disclosure = document.querySelector('[data-notifications]');
    if (!disclosure) return;
    const toggle = disclosure.querySelector('[data-notification-toggle]');
    const panel = disclosure.querySelector('[data-notification-panel]');
    const count = disclosure.querySelector('[data-notification-count]');
    const list = panel.querySelector('[data-notification-list]');
    const markAll = panel.querySelector('[data-notification-read-all]');
    const retry = panel.querySelector('[data-notification-retry]');
    const status = panel.querySelector('[data-notification-status]');
    const statusText = panel.querySelector('[data-notification-status-text]');
    const spinner = panel.querySelector('[data-notification-spinner]');
    const root = disclosure.dataset.notificationRoot;
    const headers = { 'X-Requested-With': 'XMLHttpRequest', 'Accept': 'application/json' };
    const dateFormat = new Intl.DateTimeFormat('ru-RU', { timeZone: 'Europe/Moscow', dateStyle: 'short', timeStyle: 'short' });
    const csrf = panel.querySelector('input[name=__RequestVerificationToken]').value;
    const normalInterval = 60_000;
    const recent = new Map();
    let interval = normalInterval;
    let last = 0;
    let timer;
    let inFlight;
    let submission;
    let unread;
    let disposed = false;

    function announce(text, { loading = false, error = false } = {}) {
        status.hidden = !text;
        spinner.hidden = !loading;
        statusText.textContent = text;
        status.toggleAttribute('data-error', error);
        retry.hidden = !error;
    }

    function replaceCount(amount) {
        if (unread === amount) return;
        unread = amount;
        count.hidden = !amount;
        count.textContent = amount > 99 ? '99+' : String(amount);
        if (amount > 0) {
            delete count.dataset.notificationUpdated;
            requestAnimationFrame(() => { if (!count.hidden) count.dataset.notificationUpdated = ''; });
        }
        toggle.setAttribute('aria-label', 'Уведомления. Непрочитанных: ' + amount);
        markAll.hidden = amount === 0;
    }

    function element(tag, className = '') {
        const node = document.createElement(tag);
        if (className) node.className = className;
        return node;
    }

    function rowFor(item) {
        const id = String(item.id);
        const destination = new URL(item.href, location.href);
        if (!/^[1-9]\d*$/.test(id) || destination.origin !== location.origin ||
            !/\/(requests|maintenance)\/[1-9]\d*$/.test(destination.pathname) || destination.search || destination.hash)
            throw new Error('Invalid notification');
        let row = recent.get(id);
        if (!row) {
            row = element('li', 'notification-row');
            row.dataset.notificationRow = id;
            row.dataset.notificationNew = '';
            const body = element('div', 'notification-row-body');
            body.append(element('a'), element('time'), element('span', 'notification-read-state'));
            const button = element('button', 'button button--outline');
            button.dataset.notificationRead = id;
            button.type = 'button';
            button.textContent = 'Прочитано';
            button.setAttribute('aria-label', 'Отметить уведомление прочитанным');
            row.append(body, button);
        }
        const link = row.querySelector('a');
        link.href = destination.href;
        link.textContent = item.message;
        const timestamp = row.querySelector('time');
        timestamp.dateTime = item.createdAt;
        timestamp.textContent = dateFormat.format(new Date(item.createdAt)) + ' · Москва';
        row.dataset.unread = String(item.readAt == null);
        row.querySelector('.notification-read-state').textContent = item.readAt == null ? 'Новое' : 'Прочитано';
        const mark = row.querySelector('[data-notification-read]');
        if (item.readAt != null && document.activeElement === mark) link.focus({ preventScroll: true });
        mark.hidden = item.readAt != null;
        return row;
    }

    function show(feed) {
        if (!Number.isSafeInteger(feed.unreadCount) || feed.unreadCount < 0 || !Array.isArray(feed.items) || feed.items.length > 20)
            throw new Error('Invalid notification summary');
        const next = new Map();
        for (const item of feed.items) {
            const row = rowFor(item);
            next.set(row.dataset.notificationRow, row);
        }
        for (const [id, row] of recent) {
            if (next.has(id)) continue;
            if (row.contains(document.activeElement)) toggle.focus({ preventScroll: true });
            row.remove();
        }
        recent.clear();
        let cursor = list.firstElementChild;
        for (const [id, row] of next) {
            if (row !== cursor) list.insertBefore(row, cursor);
            cursor = row.nextElementSibling;
            recent.set(id, row);
        }
        replaceCount(feed.unreadCount);
        announce(feed.items.length ? '' : 'Нет уведомлений.');
    }

    function stopPolling() {
        clearTimeout(timer);
        inFlight?.abort();
        inFlight = undefined;
    }

    function clearPrivateState() {
        disposed = true;
        stopPolling();
        submission?.abort();
        submission = undefined;
        recent.clear();
        list.replaceChildren();
        count.hidden = true;
        count.textContent = '';
        toggle.setAttribute('aria-label', 'Уведомления');
        markAll.hidden = true;
        announce('');
        close();
    }

    function loseAccess() {
        clearPrivateState();
        window.dispatchEvent(new Event('mars:access-ended'));
        location.reload();
    }

    function schedule() {
        clearTimeout(timer);
        if (!document.hidden && !disposed) timer = setTimeout(() => refresh(), interval);
    }

    async function refresh() {
        if (document.hidden || disposed || inFlight || submission) return;
        clearTimeout(timer);
        const active = new AbortController();
        inFlight = active;
        if (disclosure.open) announce('Обновление…', {loading: true});
        try {
            const response = await fetch(disclosure.dataset.notificationSummary,
                { headers, cache: 'no-store', signal: active.signal, redirect: 'manual' });
            if (active !== inFlight) return;
            if (response.status === 401 || response.status === 403 || response.type === 'opaqueredirect') {
                loseAccess();
                return;
            }
            if (!response.ok) throw new Error('Notification read failed');
            const feed = await response.json();
            if (active !== inFlight) return;
            show(feed);
            interval = normalInterval;
            last = Date.now();
        } catch (error) {
            if (active !== inFlight || error.name === 'AbortError') return;
            interval = Math.min(interval * 2, 300_000);
            announce(unread === undefined ? 'Не удалось получить уведомления.' :
                'Не удалось обновить уведомления. Показаны последние полученные данные.', {error: true});
        } finally {
            if (active === inFlight) {
                inFlight = undefined;
                schedule();
            }
        }
    }

    async function mark(button) {
        if (disposed || submission) return;
        stopPolling();
        const active = new AbortController();
        submission = active;
        const id = button.dataset.notificationRead;
        const action = id ? root + '/' + id + '/read' : root + '/read-all';
        button.disabled = true;
        announce('Сохранение…', {loading: true});
        try {
            const response = await fetch(action, { method: 'POST', headers, cache: 'no-store', redirect: 'manual',
                signal: active.signal, body: new URLSearchParams({__RequestVerificationToken: csrf}) });
            if (active !== submission) return;
            if (response.status === 401 || response.status === 403 || response.type === 'opaqueredirect') {
                loseAccess();
                return;
            }
            if (!response.ok) throw new Error('Notification write failed');
            const result = await response.json();
            if (active !== submission) return;
            if (Number.isSafeInteger(result.unreadCount) && result.unreadCount >= 0) replaceCount(result.unreadCount);
            submission = undefined;
            await refresh();
        } catch (error) {
            if (error.name !== 'AbortError')
                announce('Не удалось подтвердить прочтение. Обновите список.', {error: true});
        } finally {
            if (active === submission) {
                submission = undefined;
                schedule();
            }
            button.disabled = false;
        }
    }

    panel.addEventListener('click', event => {
        if (event.target.closest('[data-notification-retry]')) refresh();
        const button = event.target.closest('[data-notification-read], [data-notification-read-all]');
        if (button) mark(button);
    });
    disclosure.addEventListener('toggle', () => {
        panel.inert = !disclosure.open;
        if (disclosure.open && Date.now() - last > 10_000) {
            if (inFlight) announce('Обновление…', {loading: true});
            else refresh();
        }
    });
    panel.inert = !disclosure.open;
    function close() {
        if (!disclosure.open) return;
        if (disclosure.contains(document.activeElement)) toggle.focus({ preventScroll: true });
        disclosure.open = false;
    }
    document.addEventListener('click', event => { if (!disclosure.contains(event.target)) close(); });
    disclosure.addEventListener('keydown', event => {
        if (event.key === 'Escape' && disclosure.open) {
            event.preventDefault();
            close();
        }
    });
    document.addEventListener('visibilitychange', () => {
        if (document.hidden) stopPolling();
        else if (Date.now() - last >= normalInterval) refresh();
        else schedule();
    });
    window.addEventListener('pagehide', clearPrivateState);
    refresh();
})();
