"use strict";

const navigationDisclosure = document.querySelector(".sidebar-menu");
const profileDisclosure = document.querySelector(".profile-menu");
const compactNavigation = matchMedia("(max-width: 64em)");
const disclosures = [navigationDisclosure, profileDisclosure].filter(Boolean);

window.addEventListener("pagehide", () => { const main=document.querySelector("#main"); if(main) main.hidden = true; });
window.addEventListener("pageshow", event => { if (event.persisted) location.reload(); });
window.addEventListener("mars:access-ended", () => {
    document.querySelector(".overview-layout")?.remove();
    const message=document.createElement("main");
    message.className="auth-card service-error page-enter";
    message.textContent="Доступ завершён. Выполняется переход для повторной проверки полномочий.";
    document.body.append(message);
});

function closeDisclosure(disclosure) {
    const summary = disclosure.querySelector("summary");
    if (disclosure.contains(document.activeElement)) summary.focus();
    disclosure.open = false;
}

function updateNavigation() {
    if (compactNavigation.matches) {
        closeDisclosure(navigationDisclosure);
        return;
    }

    navigationDisclosure.open = true;
    if (document.activeElement === navigationDisclosure.querySelector("summary")) {
        (navigationDisclosure.querySelector("nav a[aria-current]") ?? navigationDisclosure.querySelector("nav a")).focus();
    }
}

for (const disclosure of disclosures) {
    const content = disclosure.querySelector("summary").nextElementSibling;
    const syncDisclosure = () => { content.inert = !disclosure.open; };
    syncDisclosure();
    disclosure.addEventListener("toggle", syncDisclosure);
}

navigationDisclosure.dataset.enhanced = "";
updateNavigation();
compactNavigation.addEventListener("change", updateNavigation);

document.addEventListener("click", event => {
    for (const disclosure of disclosures) {
        if (disclosure === navigationDisclosure && !compactNavigation.matches) continue;
        if (disclosure.open && !disclosure.contains(event.target)) closeDisclosure(disclosure);
    }
});

document.addEventListener("keydown", event => {
    if (event.defaultPrevented || event.key !== "Escape") return;
    const disclosure = disclosures.find(item => item.open && item.contains(event.target) &&
        (item !== navigationDisclosure || compactNavigation.matches));
    if (!disclosure) return;
    event.preventDefault();
    closeDisclosure(disclosure);
});
