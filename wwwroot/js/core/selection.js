// Selection follows desktop file manager rules. Pure functions over an immutable
// { selected: Set<path>, anchor: path, focus: path } value, unit tested in Tests/js.

export const EMPTY_SELECTION = Object.freeze({ selected: new Set(), anchor: '', focus: '' });

/**
 * Applies a click (or Space/arrow key) on `path`.
 *   plain   - select only it
 *   toggle  - (Ctrl/Cmd) add or remove it, keep the rest
 *   range   - (Shift) select everything between the anchor and it; with toggle, add the range
 * `order` is the list of paths as currently displayed (sorted), which defines a range.
 */
export function select(selection, order, path, { toggle = false, range = false } = {}) {
    if (range) {
        const anchor = order.includes(selection.anchor) ? selection.anchor : path;
        const from = order.indexOf(anchor);
        const to = order.indexOf(path);
        const [start, end] = from <= to ? [from, to] : [to, from];
        const selected = toggle ? new Set(selection.selected) : new Set();
        for (let i = start; i <= end; i++) selected.add(order[i]);
        return { selected, anchor, focus: path };
    }

    if (toggle) {
        const selected = new Set(selection.selected);
        if (selected.has(path)) selected.delete(path);
        else selected.add(path);
        return { selected, anchor: path, focus: path };
    }

    return { selected: new Set([path]), anchor: path, focus: path };
}

export function selectAll(order) {
    return { selected: new Set(order), anchor: order[0] ?? '', focus: order[0] ?? '' };
}

/** Moves the focus by `delta` rows (arrow keys, Page Up/Down) and selects like a click would. */
export function moveFocus(selection, order, delta, modifiers = {}) {
    if (order.length === 0) return selection;
    const current = order.indexOf(selection.focus);
    const next = current < 0 ? (delta > 0 ? 0 : order.length - 1) : clamp(current + delta, 0, order.length - 1);
    if (modifiers.toggle && !modifiers.range) {
        return { ...selection, focus: order[next] }; // Ctrl+arrow moves focus without selecting
    }
    return select(selection, order, order[next], modifiers);
}

/** Drops selected paths that are no longer displayed (after a reload, delete or search). */
export function retain(selection, order) {
    const visible = new Set(order);
    const selected = new Set([...selection.selected].filter((p) => visible.has(p)));
    const same = selected.size === selection.selected.size;
    const focus = visible.has(selection.focus) ? selection.focus : '';
    if (same && focus === selection.focus) return selection;
    return { selected, anchor: visible.has(selection.anchor) ? selection.anchor : focus, focus };
}

const clamp = (n, min, max) => Math.min(max, Math.max(min, n));
