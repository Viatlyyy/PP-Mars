(() => {
    "use strict";
    const card = document.querySelector("[data-repair-detail]");
    if (!card) return;
    const initialized = new WeakSet();
    const drafts = new WeakSet();
    const operationRoute = form => form.dataset.eventOperation;
    const submitButton = form => form.querySelector('button[type="submit"]:not([data-event-refresh])');
    const pendingPrefix = `mars-event:${card.dataset.repairActor}:${card.dataset.repairRequest}:`;
    const focusKey = `mars-event-focus:${card.dataset.repairActor}:${card.dataset.repairRequest}`;
    const storageKey = form => `mars-event:${card.dataset.repairActor}:${card.dataset.repairRequest}:${new URL(form.action).pathname}`;
    function savedKey(form) { try { return sessionStorage.getItem(storageKey(form)); } catch { return null; } }
    function saveKey(form, value) { try { if (value) sessionStorage.setItem(storageKey(form), value); else sessionStorage.removeItem(storageKey(form)); } catch { } }
    function message(form, text, error = false) {
        const element = form.querySelector("[data-event-message]");
        if (!element) return;
        element.textContent = text;
        element.hidden = !text;
        element.classList.toggle("form-message--error", error);
    }
    function checkButton(form) {
        let button = form.querySelector("[data-event-check]");
        if (!button) { button = document.createElement("button"); button.type = "button"; button.className = "button button--outline"; button.dataset.eventCheck = ""; button.textContent = "Проверить результат"; form.append(button); }
        return button;
    }
    async function confirmModeration(form) {
        const dialog=card.querySelector("[data-event-confirm]");
        if(!dialog)return false;
        const trigger=document.activeElement;
        dialog.querySelector("[data-event-confirm-message]").textContent=operationRoute(form)==="hide-comment"
            ? "Комментарий и все его вложения станут недоступны. Оригинал и след модерации сохранятся; восстановление через карточку не предусмотрено."
            : "Файл результата станет недоступен. Сам результат и решение приёмки сохранятся неизменными.";
        dialog.removeAttribute("data-leaving");dialog.showModal();
        return new Promise(resolve=>{
            let closing=false;
            const finish=async accepted=>{
                if(closing)return;closing=true;dialog.setAttribute("data-leaving","");
                getComputedStyle(dialog).animationName;
                await Promise.all(dialog.getAnimations().map(a=>a.finished.catch(()=>{})));
                dialog.close();dialog.removeAttribute("data-leaving");trigger?.focus();
                dialog.removeEventListener("submit",submit);dialog.removeEventListener("cancel",cancel);resolve(accepted);
            };
            const submit=event=>{event.preventDefault();finish(event.submitter?.value==="confirm");};
            const cancel=event=>{event.preventDefault();finish(false);};
            dialog.addEventListener("submit",submit);dialog.addEventListener("cancel",cancel);
        });
    }
    function initialize() {
        for (const form of card.querySelectorAll("[data-event-form]")) {
            if (initialized.has(form)) continue;
            initialized.add(form);
            const pending = savedKey(form);
            if (pending) {
                form.elements.CommandId.value = pending;
                form.dataset.uncertain = "true";
                checkButton(form).hidden = false;
                submitButton(form).disabled = true;
                message(form, "Предыдущий ответ не подтверждён. Сначала проверьте результат операции.");
            }
        }
    }
    function showPending() {
        const area=card.querySelector("[data-event-pending]");
        if(!area)return;
        const buttons=area.querySelector("[data-event-pending-buttons]");
        buttons.replaceChildren();
        try {
            for(let index=0;index<sessionStorage.length;index++){
                const key=sessionStorage.key(index);
                if(!key?.startsWith(pendingPrefix))continue;
                const pathname=key.slice(pendingPrefix.length);
                const cardPath=new URL(card.dataset.repairCardUrl,location.origin).pathname;
                if(!pathname.startsWith(cardPath+"/"))continue;
                const suffix=pathname.slice(cardPath.length);
                const match=/^\/(?:results\/(submit|accept|return|reopen)|comments(?:\/(\d+)\/hide)?|results\/files\/([a-f0-9-]+)\/hide)$/.exec(suffix);
                if(!match)continue;
                const operation=match[1]|| (match[2]?"hide-comment":match[3]?"hide-file":"comment");
                const button=document.createElement("button");button.type="button";button.className="button button--outline";
                button.dataset.pendingKey=key;button.dataset.pendingOperation=operation;
                button.textContent="Проверить результат · "+({submit:"передача ремонта",accept:"приёмка",return:"возврат",reopen:"повторное открытие",comment:"комментарий","hide-comment":"модерация","hide-file":"скрытие файла"})[operation];
                buttons.append(button);
            }
        } catch { return; }
        area.hidden=buttons.childElementCount===0;
        area.querySelector("[data-event-pending-message]").textContent="Есть отправки без подтверждённого ответа. Проверьте их перед новым действием.";
    }
    async function checkPending(button) {
        const operation=button.dataset.pendingOperation;
        const route=["submit","accept","return","reopen"].includes(operation)?`results/${operation}`:`discussion/${operation}`;
        const url=new URL(`${new URL(card.dataset.repairCardUrl,location.origin).pathname}/${route}/status`,location.origin);
        url.search=new URL(card.dataset.repairCardUrl,location.origin).search;
        url.searchParams.set("commandId",sessionStorage.getItem(button.dataset.pendingKey));
        button.disabled=true;
        const status=card.querySelector("[data-event-pending-message]");
        try{
            const response=await fetch(url,{headers:{"X-Requested-With":"XMLHttpRequest"},signal:AbortSignal.timeout(30000)});
            if(response.ok&&response.headers.get("content-type")?.includes("application/json")){
                const receipt=await response.json();sessionStorage.removeItem(button.dataset.pendingKey);location.assign(receipt.url);
            }else if(response.status===404){
                status.textContent="Операция не найдена. Перед новой отправкой проверьте актуальные сведения заявки.";
                if(window.confirm("Результат операции не найден. Снять состояние неопределённости и проверить заявку перед новой отправкой?")){
                    sessionStorage.removeItem(button.dataset.pendingKey);location.reload();
                }
            }else status.textContent="Проверка недоступна с текущими правами или сеансом. Повторите вход с действующими полномочиями.";
        }catch{status.textContent="Ответ проверки не получен. Ключ сохранён, повторите проверку позже.";}
        finally{button.disabled=false;}
    }
    initialize();
    showPending();
    new MutationObserver(initialize).observe(card, { childList: true, subtree: true });
    card.addEventListener("mars:repair-view-changing",event=>{
        const forms=[...card.querySelectorAll("[data-event-form]")];
        if(forms.some(form=>form.dataset.busy||form.dataset.uncertain)){
            event.preventDefault();
            const form=forms.find(form=>form.dataset.busy||form.dataset.uncertain);
            message(form,"Дождитесь ответа или проверьте результат перед переходом.");return;
        }
        if(forms.some(form=>drafts.has(form))){
            if(!window.confirm("Перейти в другой раздел? Неотправленный текст и выбранные файлы будут потеряны."))event.preventDefault();
            else forms.forEach(form=>drafts.delete(form));
        }
    });
    const activePanel = card.querySelector("[data-result-panel]");
    if (activePanel) {
        activePanel.removeAttribute("open");
        activePanel.showModal();
        activePanel.querySelector("h2").focus();
        activePanel.addEventListener("cancel", event => { event.preventDefault(); closePanel(); });
    }
    async function closePanel() {
        if (!activePanel || activePanel.dataset.closing) return;
        const form = activePanel.querySelector("form");
        if (form.dataset.busy || form.dataset.uncertain) { message(form, "Дождитесь ответа или проверьте результат перед закрытием."); return; }
        if (drafts.has(form) && !window.confirm("Закрыть форму? Неотправленный текст не сохранится.")) return;
        drafts.delete(form);
        activePanel.dataset.closing = "true";
        await Promise.all(activePanel.getAnimations().map(animation => animation.finished.catch(() => {})));
        let target="page-title";try{target=sessionStorage.getItem(focusKey)||target;sessionStorage.removeItem(focusKey);}catch{}
        location.assign(activePanel.dataset.resultCloseUrl + "#"+target);
    }
    function validate(form) {
        for (const field of form.querySelectorAll("[data-max-runes]")) {
            const length = Array.from(field.value.trim()).length;
            const min = field.value.trim() ? Number(field.dataset.minRunes || 0) : 0;
            if (length > Number(field.dataset.maxRunes) || length < min) return `Проверьте длину текста: от ${min || 1} до ${field.dataset.maxRunes} символов.`;
        }
        const files = [...form.querySelectorAll("input[type=file]")].flatMap(field => [...field.files]);
        const copies = [...form.querySelectorAll("[name=CopyDocumentIds]:checked")];
        if (files.length + copies.length > 5) return "Можно передать до пяти файлов вместе с копиями документов.";
        if (files.some(file => file.size < 1 || file.size > 20 * 1024 * 1024)) return "Размер файла должен быть от 1 байта до 20 МиБ.";
        if (files.some(file => !/\.(pdf|jpe?g|png)$/i.test(file.name))) return "Выберите PDF, JPEG или PNG.";
        if (files.reduce((sum, file) => sum + file.size, 0) + copies.reduce((sum, field) => sum + Number(field.dataset.size || 0), 0) > 50 * 1024 * 1024) return "Общий размер отправки — до 50 МиБ.";
        return null;
    }
    async function check(form) {
        if (form.dataset.busy) return;
        const key = form.elements.CommandId.value;
        const operation = operationRoute(form);
        const route = ["submit", "accept", "return", "reopen"].includes(operation) ? `results/${operation}` : `discussion/${operation}`;
        const url = new URL(`${location.origin}${location.pathname}/${route}/status`);
        url.search = new URL(form.action).search;
        url.searchParams.set("commandId", key);
        form.dataset.busy = "true";
        message(form, "Проверяем результат…");
        try {
            const response = await fetch(url, { headers: { "X-Requested-With": "XMLHttpRequest" }, signal: AbortSignal.timeout(30000) });
            if (response.ok && response.headers.get("content-type")?.includes("application/json")) {
                const receipt = await response.json();
                saveKey(form, null); drafts.delete(form); delete form.dataset.uncertain;
                location.assign(receipt.url);
            } else if (response.status === 404) {
                message(form, "Операция не найдена. Можно начать новую отправку после проверки введённых данных.");
                const retry = checkButton(form);
                retry.dataset.eventRetry = "true"; retry.textContent = "Начать новую отправку";
            } else message(form, "Проверка недоступна с текущими правами или сеансом. Повторите вход и проверьте заявку.", true);
        } catch { message(form, "Проверка ответа пока недоступна. Повторите её позже.", true); }
        finally { delete form.dataset.busy; }
    }
    async function send(form) {
        if (form.dataset.busy || form.dataset.uncertain || form.dataset.confirming) return;
        const failure = validate(form);
        if (failure) { message(form, failure, true); return; }
        if(["hide-comment","hide-file"].includes(operationRoute(form))){
            form.dataset.confirming="true";
            let accepted;try{accepted=await confirmModeration(form);}finally{delete form.dataset.confirming;}
            if(!accepted)return;
        }
        const body = new FormData(form);
        saveKey(form, form.elements.CommandId.value);
        form.dataset.busy = "true";
        form.setAttribute("aria-busy", "true");
        const submit = submitButton(form);
        submit.setAttribute("aria-disabled", "true");
        message(form, "Сохраняем…");
        try {
            const response = await fetch(form.action, { method: "POST", body, headers: { "X-Requested-With": "XMLHttpRequest" }, signal: AbortSignal.timeout(60000) });
            if (response.ok && response.headers.get("content-type")?.includes("application/json")) {
                const receipt = await response.json();
                saveKey(form, null); drafts.delete(form); location.assign(receipt.url); return;
            }
            if (response.status >= 500) throw new Error("Uncertain commit");
            saveKey(form, null);
            const text = await response.text();
            const parsed = new DOMParser().parseFromString(text, "text/html");
            for(const error of parsed.querySelectorAll("[data-valmsg-for]")){
                const field=error.dataset.valmsgFor;
                const target=form.querySelector(`[data-valmsg-for="${CSS.escape(field)}"]`);
                if(target){target.textContent=error.textContent;target.className=error.className;}
                const control=form.elements.namedItem(field);
                if(control instanceof Element && error.textContent.trim())control.setAttribute("aria-invalid","true");
            }
            const errors = [...parsed.querySelectorAll(".request-errors li")].map(item => item.textContent.trim()).filter(Boolean);
            message(form, errors.join(" ") || (response.status === 401 ? "Сеанс завершён. Войдите снова." : response.status === 403 ? "Действие запрещено с текущими полномочиями." : response.status === 404 ? "Заявка или событие недоступны." : "Проверьте значения полей формы."), true);
            if (response.status === 409) {
                const current = parsed.querySelector("[data-current-version]")?.dataset.currentVersion;
                if (current && form.elements.Version && current !== form.elements.Version.value) {
                    form.dataset.currentVersion = current;
                    form.dataset.currentResult = parsed.querySelector("[data-current-result]")?.dataset.currentResult || "";
                    submit.disabled = true;
                    let refresh = form.querySelector("[data-event-refresh]");
                    if (!refresh) { refresh = document.createElement("button"); refresh.type = "button"; refresh.className = "button button--outline"; refresh.dataset.eventRefresh = ""; refresh.textContent = "Проверить актуальные данные и подтвердить заново"; form.append(refresh); }
                }
            }
            if ([401, 403, 404].includes(response.status)) submit.disabled = true;
        } catch {
            form.dataset.uncertain = "true";
            submit.disabled = true; checkButton(form).hidden = false;
            message(form, "Ответ не получен. Не создавайте новую операцию: проверьте результат. Текст и выбранные файлы сохранены в этой форме.", true);
        } finally {
            delete form.dataset.busy; form.removeAttribute("aria-busy"); submit.removeAttribute("aria-disabled");
        }
    }
    document.addEventListener("submit", event => {
        const form = event.target.closest("[data-event-form]");
        if (!form) return;
        event.preventDefault();
        if(!event.submitter?.hasAttribute("data-event-refresh"))send(form);
    });
    document.addEventListener("input", event => {
        const form = event.target.closest("[data-event-form]");
        if (form) drafts.add(form);
    });
    document.addEventListener("change",event=>{
        const field=event.target;
        if(!field.matches('[data-event-form] input[type="file"]'))return;
        const form=field.closest("form");drafts.add(form);
        let list=field.nextElementSibling;
        if(!list?.matches("[data-event-files]")){list=document.createElement("ul");list.dataset.eventFiles="";list.className="repair-draft-files";field.after(list);}
        list.replaceChildren();
        [...field.files].forEach((file,index)=>{
            const item=document.createElement("li");const name=document.createElement("span");
            name.textContent=`${file.name} · ${(file.size/1048576).toLocaleString("ru-RU",{maximumFractionDigits:2})} МиБ`;
            const remove=document.createElement("button");remove.type="button";remove.className="button button--outline";
            remove.textContent="Убрать";remove.setAttribute("aria-label","Убрать "+file.name);
            remove.addEventListener("click",()=>{
                const transfer=new DataTransfer();[...field.files].filter((_,current)=>current!==index).forEach(f=>transfer.items.add(f));
                field.files=transfer.files;field.dispatchEvent(new Event("change",{bubbles:true}));field.focus();
            });
            item.append(name,remove);list.append(item);
        });
    });
    document.addEventListener("click", event => {
        const pending=event.target.closest("[data-pending-key]");
        if(pending){checkPending(pending);return;}
        const opening=event.target.closest("[data-result-open]");
        if(opening?.id){try{sessionStorage.setItem(focusKey,opening.id);}catch{}}
        const close = event.target.closest("[data-result-close]");
        if (close && activePanel) { event.preventDefault(); closePanel(); return; }
        const correct = event.target.closest("[data-correct-comment]");
        if (correct) {
            const field = card.querySelector("#comment-related");
            if (field) { field.value = correct.dataset.correctComment; field.closest("details").open = true; card.querySelector("#comment-body").focus(); }
        }
        const form = event.target.closest("[data-event-form]");
        if (!form) return;
        const button = event.target.closest("button");
        if (button?.hasAttribute("data-event-check")) {
            if (button.dataset.eventRetry) {
                saveKey(form, null); delete form.dataset.uncertain; form.elements.CommandId.value = crypto.randomUUID();
                submitButton(form).disabled = false; button.hidden = true; delete button.dataset.eventRetry; button.textContent = "Проверить результат";
                message(form, "Проверьте текст и файлы перед новой отправкой.");
            } else check(form);
        }
        if (button?.hasAttribute("data-event-refresh")) {
            event.preventDefault();
            if(!window.confirm("Открыть актуальные сведения в новой вкладке? Сверьте изменения перед повторной отправкой."))return;
            window.open(card.dataset.repairCardUrl, "_blank", "noopener");
            form.elements.Version.value = form.dataset.currentVersion; form.elements.CommandId.value = crypto.randomUUID();
            if(form.elements.ResultEventId)form.elements.ResultEventId.value=form.dataset.currentResult||"";
            submitButton(form).disabled = false; button.remove();
        }
    });
    window.addEventListener("beforeunload", event => {
        if ([...card.querySelectorAll("[data-event-form]")].some(form => drafts.has(form))) { event.preventDefault(); event.returnValue = ""; }
    });
    if(/^#result-(?:action|primary)-[a-z]+$/.test(location.hash))document.getElementById(location.hash.slice(1))?.focus();
})();
