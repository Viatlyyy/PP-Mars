"use strict";
(() => {
    const dashboard = document.querySelector("[data-dashboard]");
    if (!dashboard) return;
    dashboard.dataset.enhanced = "";
    const message = dashboard.querySelector("[data-dashboard-message]");
    let controller, generation = 0, pending;
    function notify(text, error = false, retryRequest = null) {
        message.removeAttribute("data-leaving");
        message.replaceChildren(document.createTextNode(text));
        message.toggleAttribute("data-error", error);
        const close = document.createElement("button");
        close.className = "button button--outline"; close.type = "button"; close.textContent = "Скрыть";
        close.addEventListener("click", () => {
            message.dataset.leaving = "";
            const finish = () => { if (message.hasAttribute("data-leaving")) { message.replaceChildren(); message.removeAttribute("data-leaving"); } };
            Promise.allSettled(message.getAnimations().map(a => a.finished)).then(finish);
            dashboard.querySelector("[data-dashboard-refresh]")?.focus();
        });
        message.append(" ", close);
        if (error) {
            const retry = document.createElement("button"); retry.type = "button"; retry.className = "button button--outline"; retry.textContent = "Повторить";
            retry.addEventListener("click", () => refresh(retryRequest?.url ?? new URL(location.href), retryRequest?.push ?? false)); message.append(" ", retry);
        }
    }
    function busy(value) {
        dashboard.toggleAttribute("aria-busy", value);
        if(value) dashboard.setAttribute("aria-busy", "true");
        dashboard.querySelector("[data-dashboard-refresh]")?.setAttribute("aria-disabled", String(value));
    }
    async function refresh(url, push) {
        if (pending === url.href) return;
        controller?.abort();
        const version = ++generation;
        controller = new AbortController(); pending = url.href; busy(true);
        const hasSnapshot = Boolean(dashboard.querySelector("[data-kpi-value]"));
        try {
            const response = await fetch(url, {headers:{"X-Requested-With":"XMLHttpRequest"},cache:"no-store",signal:controller.signal,redirect:"error"});
            if(version !== generation) return;
            if(response.status === 401 || response.status === 403) {
                dashboard.querySelector("[data-dashboard-results]")?.remove();
                window.dispatchEvent(new Event("mars:access-ended"));
                location.assign(dashboard.dataset.login + "?ReturnUrl=" + encodeURIComponent(url.pathname + url.search));
                return;
            }
            const body = await response.text();
            if(version !== generation) return;
            const updated = new DOMParser().parseFromString(body,"text/html").querySelector("[data-dashboard-results]");
            if(response.status === 422 && updated?.querySelector("[data-dashboard-error]")) {
                dashboard.querySelector("[data-dashboard-form]").replaceWith(updated.querySelector("[data-dashboard-form]"));
                dashboard.querySelector("[data-dashboard-error]")?.remove();
                dashboard.querySelector(".dashboard-heading").after(updated.querySelector("[data-dashboard-error]"));
                notify(hasSnapshot ? "Данные не обновлены: исправьте период. Показана последняя успешная версия с указанным временем." : "Данные недоступны. Исправьте период.",true);
                dashboard.querySelector("#dashboard-month")?.focus(); return;
            }
            if(!response.ok || response.headers.get("X-Mars-Dashboard") !== "1" || !updated || !updated.querySelector("[data-kpi-value]"))
                throw new Error((hasSnapshot ? "Данные не обновлены. Сохранена последняя успешная версия с указанным временем." : "Данные недоступны. Повторите загрузку.") + (response.headers.get("X-Correlation-Id")?" Код обращения " + response.headers.get("X-Correlation-Id") + ".":""));
            const canonical = new URL(updated.dataset.dashboardUrl,location.origin);
            if(canonical.origin !== location.origin) throw new Error("Не удалось проверить адрес ответа.");
            const active = document.activeElement;
            const restore = dashboard.contains(active) ? {id:active.id,refresh:active.hasAttribute("data-dashboard-refresh")} : null;
            updated.dataset.updated = "";
            dashboard.querySelector("[data-dashboard-results]").replaceWith(updated);
            if(push && canonical.href !== location.href) history.pushState({dashboard:true},"",canonical);
            else if(!push && canonical.href !== location.href) history.replaceState({dashboard:true},"",canonical);
            if(restore?.id) document.getElementById(restore.id)?.focus({preventScroll:true});
            else if(restore?.refresh) dashboard.querySelector("[data-dashboard-refresh]")?.focus({preventScroll:true});
            notify("Обзор обновлён. Показаны актуальные доступные данные.");
        } catch(error) {
            if(version === generation && error.name !== "AbortError") notify(error instanceof TypeError ? (hasSnapshot ? "Данные не обновлены: нет связи с сервером. Сохранена последняя успешная версия с указанным временем." : "Данные недоступны: нет связи с сервером. Повторите загрузку.") : error.message,true,{url,push});
        } finally { if(version === generation) { pending = null; busy(false); } }
    }
    dashboard.addEventListener("submit", event => {
        if(!event.target.matches("[data-dashboard-form]")) return;
        event.preventDefault();
        const url = new URL(event.target.action);
        for(const [key,value] of new FormData(event.target)) if(value !== "") url.searchParams.append(key,value);
        refresh(url,true);
    });
    dashboard.addEventListener("input", event => {
        if (event.target.id !== "dashboard-month") return;
        const label = dashboard.querySelector("[data-month-label]");
        if (/^\d{4}-\d{2}$/.test(event.target.value)) {
            const [year,month] = event.target.value.split("-").map(Number);
            const date = new Date(0); date.setUTCFullYear(year,month-1,15);
            const text = new Intl.DateTimeFormat("ru-RU",{month:"long",year:"numeric",timeZone:"UTC"}).format(date).replace(/\s*г\.$/,"");
            label.textContent = text[0].toUpperCase()+text.slice(1);
        } else label.textContent = "Выберите месяц";
        if (!pending) return;
        const next = new URL(event.target.form.action);
        if (event.target.value) next.searchParams.set("month",event.target.value);
        dashboard.querySelector("[data-dashboard-refresh]")?.setAttribute("aria-disabled",String(next.href === pending));
    });
    window.addEventListener("popstate", () => refresh(new URL(location.href),false));
    window.addEventListener("pagehide", () => { ++generation; controller?.abort(); dashboard.hidden = true; });
    window.addEventListener("pageshow", event => { if(event.persisted) location.reload(); });
})();
