(() => {
    'use strict';
    const picker = document.querySelector('[data-filter-picker]');
    if (!picker) return;
    const search = picker.querySelector('[data-filter-picker-search]');
    const form = picker.querySelector('[data-filter-picker-form]');
    const status = picker.querySelector('[data-filter-picker-status]');
    let results = picker.querySelector('[data-filter-picker-results]');
    let timer;
    let active;

    function invalidate() {
        clearTimeout(timer);
        active?.abort();
        active = undefined;
    }

    async function read() {
        invalidate();
        const url = new URL(form.action);
        url.search = new URLSearchParams(new FormData(form));
        const request = new AbortController();
        active = request;
        results.hidden = true;
        status.hidden = false;
        status.textContent = 'Поиск вариантов…';
        form.setAttribute('aria-busy', 'true');
        try {
            const response = await fetch(url, {
                headers: { 'X-Requested-With': 'XMLHttpRequest' }, cache: 'no-store', signal: request.signal
            });
            if (active !== request) return;
            if (response.status === 401 || response.redirected) {
                location.assign(url);
                return;
            }
            if (!response.ok) throw new Error('Search failed');
            const html = await response.text();
            if (active !== request) return;
            const replacement = new DOMParser().parseFromString(html, 'text/html').querySelector('[data-filter-picker-results]');
            if (!replacement) throw new Error('Missing search results');
            results.replaceWith(replacement);
            results = replacement;
            const count = results.querySelectorAll('[data-filter-picker-option]').length;
            status.textContent = count ? 'Вариантов на странице: ' + count : 'Поиск завершён.';
            history.replaceState(history.state, '', url);
        } catch {
            if (active === request)
                status.textContent = 'Не удалось загрузить варианты. Нажмите «Найти», чтобы повторить.';
        } finally {
            if (active === request) {
                form.removeAttribute('aria-busy');
                active = undefined;
            }
        }
    }

    search.addEventListener('input', event => {
        invalidate();
        results.hidden = true;
        status.hidden = true;
        form.removeAttribute('aria-busy');
        if (!event.isComposing) timer = setTimeout(read, 260);
    });
    search.addEventListener('compositionend', () => {
        invalidate();
        timer = setTimeout(read, 260);
    });
    form.addEventListener('submit', event => {
        event.preventDefault();
        read();
    });
})();
