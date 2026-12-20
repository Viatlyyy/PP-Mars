"use strict";

const marsScroll = (() => {
    const vertical = { position: "scrollTop", size: "clientHeight", span: "scrollHeight", edge: "top",
        border: "clientTop", overflow: "overflowY", chain: "overscrollBehaviorY", active: new Map() };
    const horizontal = { position: "scrollLeft", size: "clientWidth", span: "scrollWidth", edge: "left",
        border: "clientLeft", overflow: "overflowX", chain: "overscrollBehaviorX", active: new Map() };
    const root = document.scrollingElement;

    function stop() {
        for (const axis of [vertical, horizontal]) {
            for (const motion of axis.active.values()) cancelAnimationFrame(motion.frame);
            axis.active.clear();
        }
    }

    function move(box, axis, destination, duration) {
        const start = box[axis.position];
        const end = Math.max(0, Math.min(destination, box[axis.span] - box[axis.size]));
        const current = axis.active.get(box);
        if (start === end) {
            if (current) cancelAnimationFrame(current.frame);
            axis.active.delete(box);
            return 0;
        }
        if (current) {
            if (current.end !== end) {
                current.start = current.last = start;
                current.end = end;
                current.duration = duration;
                current.started = current.previous;
            }
            return end - start;
        }

        const now = performance.now();
        const motion = { start, end, duration, started: now, previous: now, last: start, frame: 0 };
        function tick(time) {
            if (!box.isConnected || Math.abs(box[axis.position] - motion.last) > 1) {
                axis.active.delete(box);
                return;
            }
            motion.previous = time;
            const t = Math.min(1, Math.max(0, (time - motion.started) / motion.duration));
            motion.last = motion.end + (motion.start - motion.end) * (1 - t) ** 3;
            box.scrollTo({ [axis.edge]: motion.last, behavior: "instant" });
            if (t < 1) motion.frame = requestAnimationFrame(tick);
            else axis.active.delete(box);
        }
        motion.frame = requestAnimationFrame(tick);
        axis.active.set(box, motion);
        return end - start;
    }

    function* containers(element, axis) {
        for (let box = element; box; box = box.parentElement) {
            const style = getComputedStyle(box);
            if (box === root) {
                if (style[axis.overflow] !== "hidden" && getComputedStyle(document.body)[axis.overflow] !== "hidden") {
                    yield box;
                }
                return;
            }
            if (style[axis.overflow] === "auto" || style[axis.overflow] === "scroll") {
                if (box[axis.span] > box[axis.size]) yield box;
                if (style[axis.chain] !== "auto") return;
            }
            if (box.matches("dialog[open]") || style.position === "fixed") return;
        }
    }

    function offset(element, axis, amount, unit, duration) {
        if (!amount) return false;
        for (const box of containers(element, axis)) {
            const position = box[axis.position];
            const limit = box[axis.span] - box[axis.size];
            if (amount < 0 ? position <= 0 : position >= limit) {
                if (axis.active.has(box)) {
                    move(box, axis, position, duration);
                    return true;
                }
                continue;
            }
            const size = unit === 2 ? box[axis.size] : unit === 1 ? parseFloat(getComputedStyle(box).lineHeight) || 16 : 1;
            const pending = axis.active.get(box)?.end ?? position;
            const base = (pending - position) * amount > 0 ? pending : position;
            move(box, axis, base + amount * size, duration);
            return true;
        }
        return false;
    }

    window.addEventListener("wheel", event => {
        if (event.defaultPrevented || !event.cancelable || event.ctrlKey || event.metaKey || event.altKey ||
            !(event.target instanceof Element) || event.target.closest("select:focus, input[type=number]:focus, [contenteditable=true]")) return;
        const unit = event.deltaMode;
        const dx = event.deltaX || (event.shiftKey ? event.deltaY : 0);
        const dy = event.shiftKey ? 0 : event.deltaY;
        const duration = unit === 0 && Math.max(Math.abs(dx), Math.abs(dy)) < 45 ? 95 : 185;
        const x = offset(event.target, horizontal, dx, unit, duration);
        const y = offset(event.target, vertical, dy, unit, duration);
        if (x || y) event.preventDefault();
    }, { passive: false });

    const keys = new Map([
        ["ArrowUp", [vertical, -40]], ["ArrowDown", [vertical, 40]],
        ["ArrowLeft", [horizontal, -40]], ["ArrowRight", [horizontal, 40]],
        ["PageUp", [vertical, -.875, 2]], ["PageDown", [vertical, .875, 2]],
        ["Home", [vertical, -Infinity]], ["End", [vertical, Infinity]],
        [" ", [vertical, .875, 2]]
    ]);

    window.addEventListener("keydown", event => {
        const target = event.target;
        const key = keys.get(event.key);
        if (!key || event.defaultPrevented || event.isComposing || event.ctrlKey || event.altKey || event.metaKey ||
            event.shiftKey && event.key !== " " || !(target instanceof HTMLElement) || target.isContentEditable ||
            target.closest("input, textarea, select, [role=slider], [role=listbox], [role=tablist]") ||
            event.key === " " && target.closest("button, summary, [role=button], [role=checkbox]")) {
            if (event.key === "Tab" || event.key === "Escape") stop();
            return;
        }
        const [axis, amount, unit] = key;
        if (offset(target, axis, event.shiftKey ? -amount : amount, unit, Math.abs(amount) === 40 ? 140 : 265)) {
            event.preventDefault();
        }
    });

    function intoView(element, block = "nearest") {
        stop();
        const rect = element.getBoundingClientRect();
        const margin = parseFloat(getComputedStyle(element).scrollMarginTop) || 0;
        for (const axis of [vertical, horizontal]) {
            let start = rect[axis.edge] - (axis === vertical ? margin : 0);
            let end = axis === vertical ? rect.bottom : rect.right;
            for (const box of containers(element.parentElement, axis)) {
                const near = box === root ? 0 : box.getBoundingClientRect()[axis.edge] + box[axis.border];
                const far = near + box[axis.size];
                let delta = 0;
                if (axis === vertical && block === "start") delta = start - near;
                else if (start < near && end < far || end > far && start > near) {
                    const leading = start - near, trailing = end - far;
                    delta = Math.abs(leading) < Math.abs(trailing) ? leading : trailing;
                }
                if (!delta) continue;
                const change = move(box, axis, box[axis.position] + delta, 270);
                start -= change;
                end -= change;
            }
        }
    }

    window.addEventListener("click", event => {
        if (event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) return;
        const link = event.target.closest?.('a[href^="#"]');
        if (!link || link.target || link.hasAttribute("download")) return;
        const target = document.getElementById(link.hash.slice(1));
        if (!target) return;
        event.preventDefault();
        if (location.hash !== link.hash) history.pushState(history.state, "", link.hash);
        if (!target.hasAttribute("tabindex") && target.tabIndex < 0) {
            target.tabIndex = -1;
            target.addEventListener("blur", () => target.removeAttribute("tabindex"), { once: true });
        }
        target.focus({ preventScroll: true });
        intoView(target, "start");
    });

    for (const name of ["pointerdown", "touchstart", "pagehide", "popstate", "resize"]) {
        window.addEventListener(name, stop, { passive: true, capture: true });
    }

    return { intoView, top() { stop(); move(root, vertical, 0, 270); } };
})();
