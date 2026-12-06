export function watchUndo(planner) {
    const events = new AbortController();
    document.addEventListener("keydown", event => {
        if (!planner.isConnected) return;
        if (event.defaultPrevented || event.isComposing || event.repeat || event.altKey || event.shiftKey ||
            !(event.ctrlKey || event.metaKey) || event.key.toLowerCase() !== "z") return;

        const target = event.target;
        if (target instanceof Element && (target.isContentEditable ||
            target.closest("input:not([type=checkbox]), textarea, [role=dialog]"))) return;

        const button = planner.querySelector("[data-trip-undo]:enabled");
        if (!button) return;

        event.preventDefault();
        button.click();
    }, { signal: events.signal });

    return { disconnect: () => events.abort() };
}

/**
 * Routes the editor save shortcut through the same visible button as pointer activation.
 * @param planner The mounted editor root; navigation removes its shortcut scope.
 * @return The registration to disconnect when the editor closes.
 */
export function watchSave(planner) {
    const events = new AbortController();
    document.addEventListener("keydown", event => {
        if (event.defaultPrevented || event.isComposing || event.altKey || event.shiftKey ||
            !(event.ctrlKey || event.metaKey) || event.key.toLowerCase() !== "s" || !planner.isConnected) return;

        const target = event.target;
        if (target instanceof Element && (target.closest("[role=dialog], [role=alertdialog], dialog") ||
            !planner.contains(target) && target !== document.body && target !== document.documentElement)) return;

        const button = planner.querySelector("[data-trip-save]");
        if (!button) return;

        // Suppress native Save Page even during an in-flight save, without submitting twice.
        event.preventDefault();
        if (event.repeat || button.disabled) return;

        // Programmatic clicks do not blur: commit onchange-bound values before Blazor handles save.
        if (target instanceof Element && target.matches("input, textarea, select") && planner.contains(target))
            target.dispatchEvent(new Event("change", { bubbles: true }));
        button.click();
    }, { signal: events.signal });

    return { disconnect: () => events.abort() };
}

/**
 * Registers the editor's shortcuts and stop reordering for one component lifetime.
 * @param planner The mounted editor root.
 * @param editor The Blazor editor that applies itinerary changes.
 * @return The combined registration released on navigation.
 */
export function watchEditorShortcuts(planner, editor) {
    const undo = watchUndo(planner);
    const save = watchSave(planner);
    const events = new AbortController();
    document.addEventListener("keydown", event => {
        if (event.key !== "Delete" || event.defaultPrevented || event.repeat || event.isComposing ||
            event.ctrlKey || event.metaKey || event.altKey || event.shiftKey || !planner.isConnected) return;
        const target = event.target;
        if (!(target instanceof Element) || target.isContentEditable ||
            target.matches("input, textarea, select") || target.closest("dialog, [role=dialog], [role=alertdialog]") ||
            !planner.contains(target) && target !== document.body && target !== document.documentElement) return;
        const button = planner.querySelector("[data-trip-delete]:enabled");
        if (!button) return;
        event.preventDefault();
        button.click();
    }, { signal: events.signal });
    const order = watchItineraryOrder(planner, editor, events.signal);
    return {
        focusStop: order.focusStop,
        disconnect: () => { undo.disconnect(); save.disconnect(); events.abort(); }
    };
}

/**
 * Lets travellers drag stop cards or reorder a focused card with Alt and the arrow keys.
 * @param planner The mounted editor root.
 * @param editor The Blazor editor that applies the move.
 * @param signal Stops listening when the editor closes.
 * @return An operation to restore card focus after the itinerary renders.
 */
function watchItineraryOrder(planner, editor, signal) {
    const selector = "button[data-stop-order]:enabled";
    const cardAt = index => planner.querySelector(`button[data-stop-order="${index}"]:enabled`);
    const options = { signal };
    let drag;
    let dropCard;
    let suppressClick = false;

    function move(from, to) {
        editor.invokeMethodAsync("ReorderStop", from, to).catch(error => console.error("Trip stop reorder failed", error));
    }

    function highlight(card) {
        dropCard?.removeAttribute("data-stop-drop");
        dropCard = card;
        dropCard?.setAttribute("data-stop-drop", "");
    }

    planner.addEventListener("pointerdown", event => {
        if (!event.isPrimary || event.button !== 0) return;
        suppressClick = false;
        const card = event.target.closest(selector);
        if (!card || event.pointerType === "touch" && !event.target.closest(".trip-stop-grip")) return;
        drag = { card, from: Number(card.dataset.stopOrder), id: event.pointerId, x: event.clientX, y: event.clientY };
        card.setPointerCapture(event.pointerId);
    }, options);

    function targetAt(event) {
        const target = document.elementFromPoint(event.clientX, event.clientY)?.closest(selector);
        return target && target !== drag.card && planner.contains(target) ? target : null;
    }

    planner.addEventListener("pointermove", event => {
        if (drag?.id !== event.pointerId) return;
        if (!suppressClick && Math.hypot(event.clientX - drag.x, event.clientY - drag.y) < 6) return;
        suppressClick = true;
        drag.card.setAttribute("data-stop-dragging", "");
        highlight(targetAt(event));
    }, options);

    function finish(event) {
        if (drag?.id !== event.pointerId) return;
        const target = event.type === "pointerup" && suppressClick && targetAt(event);
        if (target && drag.card.matches(selector) && Number(drag.card.dataset.stopOrder) === drag.from)
            move(drag.from, Number(target.dataset.stopOrder));
        drag.card.removeAttribute("data-stop-dragging");
        highlight(null);
        drag = undefined;
    }

    planner.addEventListener("pointerup", finish, options);
    planner.addEventListener("pointercancel", finish, options);
    planner.addEventListener("lostpointercapture", finish, options);
    planner.addEventListener("click", event => {
        if (!suppressClick || event.detail === 0) return;
        suppressClick = false;
        event.preventDefault();
        event.stopPropagation();
    }, { capture: true, signal });

    planner.addEventListener("keydown", event => {
        if (event.defaultPrevented || !event.altKey || event.ctrlKey || event.metaKey || event.shiftKey || event.isComposing) return;
        const offset = event.key === "ArrowUp" ? -1 : event.key === "ArrowDown" ? 1 : 0;
        const card = event.target.closest(selector);
        if (!offset || !card) return;
        event.preventDefault();
        const from = Number(card.dataset.stopOrder);
        if (!event.repeat && cardAt(from + offset)) move(from, from + offset);
    }, options);

    return { focusStop: index => cardAt(index)?.focus({ preventScroll: true }) };
}
