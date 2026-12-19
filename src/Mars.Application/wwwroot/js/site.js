"use strict";

const passwordToggles = document.querySelectorAll("[data-password-toggle]");
const pendingSelections = new WeakMap();

function setPasswordVisibility(button, field, visible) {
    const pending = pendingSelections.get(field);
    const selection = pending?.value === field.value ? pending : {
        start: field.selectionStart,
        end: field.selectionEnd,
        direction: field.selectionDirection,
        value: field.value
    };

    field.type = visible ? "text" : "password";
    if (selection.start !== null && selection.end !== null) {
        field.setSelectionRange(selection.start, selection.end, selection.direction ?? "none");
        const restore = { ...selection };
        pendingSelections.set(field, restore);
        requestAnimationFrame(() => {
            if (pendingSelections.get(field) !== restore) return;
            pendingSelections.delete(field);
            if (field.value === restore.value && field.selectionStart === 0 && field.selectionEnd === 0) {
                field.setSelectionRange(restore.start, restore.end, restore.direction ?? "none");
            }
        });
    }
    button.setAttribute("aria-pressed", String(visible));
}

for (const button of passwordToggles) {
    const field = document.getElementById(button.getAttribute("aria-controls"));
    button.hidden = false;

    button.addEventListener("pointerdown", (event) => {
        if (event.button === 0 && document.activeElement === field) {
            event.preventDefault();
        }
    });

    button.addEventListener("click", (event) => {
        event.preventDefault();
        setPasswordVisibility(button, field, field.type === "password");
    });

    field.addEventListener("keydown", () => pendingSelections.delete(field));
    field.addEventListener("pointerdown", () => pendingSelections.delete(field));
}

const forms = document.querySelectorAll("[data-lock-submit]");

for (const form of forms) {
    const button = form.querySelector("[data-submit-button]");
    const label = button.querySelector("[data-submit-label]");
    const status = form.querySelector("[data-submit-status]");
    const idleLabel = label.textContent;
    let submitting = false;

    form.addEventListener("submit", (event) => {
        if (submitting) {
            event.preventDefault();
            return;
        }
        if (event.defaultPrevented) {
            return;
        }

        submitting = true;
        button.setAttribute("aria-disabled", "true");
        label.textContent = button.dataset.busyLabel;
        status.textContent = button.dataset.busyLabel;
    });

    window.addEventListener("pageshow", (event) => {
        if (!event.persisted && performance.getEntriesByType("navigation")[0]?.type !== "back_forward") {
            return;
        }

        submitting = false;
        button.removeAttribute("aria-disabled");
        label.textContent = idleLabel;
        status.textContent = "";

        for (const toggle of form.querySelectorAll("[data-password-toggle][aria-pressed='true']")) {
            const field = document.getElementById(toggle.getAttribute("aria-controls"));
            setPasswordVisibility(toggle, field, false);
        }
    });
}
