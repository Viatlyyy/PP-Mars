(() => {
    'use strict';
    const print = document.querySelector('[data-report-print]');
    if (print) {
        print.hidden = false;
        print.addEventListener('click', () => window.print());
        return;
    }

    let page = document.querySelector('[data-report-page]');
    if (!page) return;
    let renderedPath = location.pathname;
    let navigation;
    let generation;
    let download;
    const restricted = (response) => [401, 403, 404, 410].includes(response.status);
    const find = (selector) => page.querySelector(selector);

    function showError(text) {
        const banner = find('[data-report-error]');
        banner.textContent = text;
        banner.hidden = false;
    }

    function busy(form, button, status, message) {
        if (form) form.setAttribute('aria-busy', 'true');
        if (button) button.setAttribute('aria-disabled', 'true');
        if (status) {
            status.hidden = false;
            status.textContent = message;
        }
        return () => {
            if (form) form.removeAttribute('aria-busy');
            if (button) button.removeAttribute('aria-disabled');
        };
    }

    async function navigate(url, { form, button, pop = false, forceFull = false } = {}) {
        navigation?.abort();
        download?.abort();
        const request = new AbortController();
        navigation = request;
        if (form) generation = request;
        if (pop && new URL(url).pathname !== renderedPath) find('[data-report-protected]')?.setAttribute('hidden', '');
        const banner = find('[data-report-error]');
        banner.hidden = true;
        const status = form ? find('[data-report-search-state]') : null;
        const body = form ? new URLSearchParams(new FormData(form)) : undefined;
        const clear = busy(form, button, status, 'Формируем отчёт…');
        try {
            const response = await fetch(url, {
                method: form ? 'POST' : 'GET', body, cache: 'no-store', signal: request.signal
            });
            if (navigation !== request) return;
            if (restricted(response)) find('[data-report-protected]')?.remove();
            const documentHtml = new DOMParser().parseFromString(await response.text(), 'text/html');
            if (navigation !== request) return;
            const replacement = documentHtml.querySelector('[data-report-page]');
            if (!replacement) {
                if (!form || response.redirected || restricted(response)) {
                    page.hidden = true;
                    location.assign(response.redirected ? response.url : form ? location.href : url);
                    return;
                }
                throw new Error('Report page missing');
            }
            const sameReport = response.ok && new URL(response.url).pathname === renderedPath;
            if (response.ok && !pop) history.pushState({ reportPage: true }, '', response.url);
            if (!form && sameReport && !forceFull) {
                const oldPart = find('[data-report-page-part]');
                const newPart = replacement.querySelector('[data-report-page-part]');
                if (oldPart && newPart) {
                    oldPart.replaceWith(newPart);
                    if (!pop) find('[data-report-equipment-focus]')?.focus({ preventScroll: true });
                    return;
                }
            }
            page.replaceWith(replacement);
            page = replacement;
            renderedPath = location.pathname;
            document.title = documentHtml.title;
            (find('[data-report-validation]') ??
                find(form || pop ? '[data-report-focus]' : '[data-report-equipment-focus]'))?.focus({ preventScroll: !form });
        } catch {
            if (!request.signal.aborted) {
                if (pop) {
                    page.hidden = true;
                    location.reload();
                } else {
                    if (status) status.textContent = '';
                    showError(form
                        ? 'Сформировать отчёт не удалось. Повторите попытку.'
                        : 'Страницу отчёта загрузить не удалось. Повторите попытку.');
                }
            }
        } finally {
            clear();
            if (status) status.textContent = '';
            if (generation === request) generation = undefined;
            if (navigation === request) navigation = undefined;
        }
    }

    async function exportCsv(form, button) {
        const request = new AbortController();
        download = request;
        const status = find('[data-report-export-state]');
        const clear = busy(form, button, status, 'Подготавливаем CSV…');
        try {
            const response = await fetch(form.action, {
                method: 'POST', body: new URLSearchParams(new FormData(form)), cache: 'no-store', signal: request.signal
            });
            if (download !== request || request.signal.aborted) return;
            if (restricted(response) || response.redirected) {
                find('[data-report-protected]')?.remove();
                location.assign(response.redirected ? response.url : location.href);
                return;
            }
            const contentType = response.headers.get('Content-Type');
            if (!response.ok || !contentType?.toLowerCase().startsWith('text/csv'))
                throw new Error('CSV unavailable');
            const blob = await response.blob();
            if (download !== request || request.signal.aborted) return;
            const url = URL.createObjectURL(blob);
            const link = document.createElement('a');
            const attachment = response.headers.get('Content-Disposition') ?? '';
            link.download = /filename="?([A-Za-z0-9_+.\-]+\.csv)"?(?:;|$)/i.exec(attachment)?.[1] ?? 'mars-report.csv';
            link.href = url;
            link.click();
            setTimeout(() => URL.revokeObjectURL(url), 1000);
            status.textContent = 'CSV подготовлен.';
        } catch {
            if (!request.signal.aborted) status.textContent = 'Не удалось подготовить CSV. Повторите попытку.';
        } finally {
            clear();
            if (download === request) download = undefined;
        }
    }

    document.addEventListener('submit', event => {
        const form = event.target;
        if (!page.contains(form)) return;
        if (form.matches('[data-report-generate]')) {
            if (event.submitter?.matches('[data-report-find]')) return;
            event.preventDefault();
            if (!navigation) navigate(form.action, { form, button: form.querySelector('.report-generate') });
        } else if (form.matches('[data-report-export]')) {
            event.preventDefault();
            if (!download && !navigation) exportCsv(form, event.submitter ?? form.querySelector('button'));
        }
    });

    document.addEventListener('click', event => {
        const sites = find('[data-report-sites][open]');
        if (sites && !sites.contains(event.target)) sites.open = false;
        const link = event.target.closest('[data-report-turn]');
        if (!link || !page.contains(link) || event.defaultPrevented || event.button !== 0 ||
            event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
        event.preventDefault();
        navigate(link.href);
    });

    document.addEventListener('keydown', event => {
        const sites = find('[data-report-sites][open]');
        if (event.key !== 'Escape' || !sites) return;
        sites.open = false;
        sites.querySelector('summary').focus();
    });

    document.addEventListener('change', event => {
        if (!event.target.closest('[data-report-generate]') || !page.contains(event.target)) return;
        generation?.abort();
        const note = find('[data-report-filter-changed]');
        if (note) note.hidden = false;
        if (event.target.name === 'siteId') {
            const count = page.querySelectorAll('[data-report-sites] input:checked').length;
            find('[data-report-sites-label]').textContent = count ? 'Выбрано: ' + count : 'Все участки';
        }
    });

    history.replaceState({ ...history.state, reportPage: true }, '', location.href);
    window.addEventListener('popstate', event => {
        if (event.state?.reportPage) navigate(location.href, { pop: true });
    });
    window.addEventListener('pagehide', () => {
        navigation?.abort();
        download?.abort();
        find('[data-report-protected]')?.setAttribute('hidden', '');
    });
    window.addEventListener('pageshow', event => {
        if (event.persisted) navigate(location.href, { pop: true, forceFull: true });
    });
})();
