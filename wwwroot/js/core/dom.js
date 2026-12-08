// Tiny DOM helpers. All text goes in through textContent or attributes, never innerHTML,
// so file names such as "<img onerror=...>" are shown, not run.

/**
 * Creates an element: h('button', { class: 'primary', onclick: fn, disabled: true }, 'Save').
 * Props starting with "on" become listeners, `dataset` and `style` objects are merged,
 * `false`/`null` props are skipped, everything else is set as an attribute (or property for value/checked).
 */
export function h(tag, props = {}, ...children) {
    const el = document.createElement(tag);
    for (const [key, value] of Object.entries(props ?? {})) {
        if (value === false || value === null || value === undefined) continue;
        if (key.startsWith('on') && typeof value === 'function') {
            el.addEventListener(key.slice(2).toLowerCase(), value);
        } else if (key === 'dataset' || key === 'style') {
            Object.assign(el[key], value);
        } else if (key === 'value' || key === 'checked' || key === 'textContent') {
            el[key] = value;
        } else {
            el.setAttribute(key, value === true ? '' : String(value));
        }
    }
    append(el, children);
    return el;
}

function append(parent, children) {
    for (const child of children) {
        if (child === null || child === undefined || child === false) continue;
        if (Array.isArray(child)) append(parent, child);
        else parent.append(child instanceof Node ? child : String(child));
    }
}

/** Replaces all children of `el`. */
export function replaceChildren(el, ...children) {
    el.replaceChildren();
    append(el, children);
}

/** Sets a property only when it changed: avoids layout work when re-rendering the same data. */
export function setText(el, text) {
    if (el.textContent !== text) el.textContent = text;
}

export function toggleClass(el, name, on) {
    if (el.classList.contains(name) !== on) el.classList.toggle(name, on);
}

/** Calls `fn` once things settle: after `wait` ms without another call. `cancel()` drops a pending call. */
export function debounce(fn, wait) {
    let timer = 0;
    const debounced = (...args) => {
        clearTimeout(timer);
        timer = setTimeout(() => fn(...args), wait);
    };
    debounced.cancel = () => clearTimeout(timer);
    return debounced;
}

/** True when a key event happened in a text field, where shortcuts must not fire. */
export function isTyping(event) {
    const t = event.target;
    return t instanceof HTMLElement && (t.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(t.tagName));
}
