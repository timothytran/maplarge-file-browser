import { h } from '../core/dom.js';
import { icon } from '../core/icons.js';

// Small modal prompts and toast messages. They are created inside the file browser's own
// <dialog> (passed in as `host`) so they stack above it in the top layer and inherit its styles.

/** Asks for a line of text. Resolves to the trimmed text, or null when cancelled. */
export function askText(host, { title, text, label, value = '', confirmText = 'OK', selectStem = false, iconName = 'rename', tone = 'blue' }) {
    return new Promise((resolve) => {
        const input = h('input', { type: 'text', value, required: true, autocomplete: 'off', spellcheck: 'false' });
        const body = [text && h('p', {}, text), h('label', {}, label, input)];
        const dialog = modal(host, { title, iconName, tone, body, confirmText }, (ok) => resolve(ok ? input.value.trim() || null : null));
        dialog.showModal();
        input.focus();
        // Like desktop file managers: select "report" in "report.pdf" so typing keeps the extension.
        const dot = value.lastIndexOf('.');
        input.setSelectionRange(0, selectStem && dot > 0 ? dot : value.length);
    });
}

/** Asks a yes/no question. Resolves to true when confirmed. */
export function confirmAction(host, { title, message, confirmText = 'OK', danger = false, iconName = danger ? 'trash' : 'info' }) {
    return new Promise((resolve) => {
        const dialog = modal(host, { title, iconName, tone: danger ? 'red' : 'blue', body: [h('p', {}, message)], confirmText, danger }, resolve);
        dialog.showModal();
        dialog.querySelector('button[value="ok"]').focus();
    });
}

function modal(host, { title, iconName, tone, body, confirmText, danger = false }, done) {
    const dialog = h('dialog', { class: 'fb-modal' },
        h('form', { method: 'dialog' },
            h('span', { class: `badge-icon lg tone-${tone}` }, icon(iconName)),
            h('h3', {}, title),
            body,
            h('div', { class: 'fb-modal-actions' },
                // Cancel is a plain button: Enter in the text field submits with the form's first
                // submit button, which must be OK.
                h('button', { type: 'button', class: 'btn ghost', onclick: () => dialog.close('cancel') }, 'Cancel'),
                h('button', { value: 'ok', type: 'submit', class: `btn ${danger ? 'danger' : ''}` }, confirmText))));
    // Keep Escape inside: without this the key would also reach the outer dialog and close the browser.
    dialog.addEventListener('keydown', (e) => e.key === 'Escape' && e.stopPropagation());
    dialog.addEventListener('close', () => {
        done(dialog.returnValue === 'ok');
        dialog.remove();
    }, { once: true });
    host.append(dialog);
    return dialog;
}

const TOAST_ICONS = { success: 'check', error: 'alert', info: 'info' };

/** Shows a short message that disappears by itself (errors stay longer). */
export function toast(host, message, kind = 'info') {
    let tray = host.querySelector('.fb-toasts');
    if (!tray) {
        tray = h('div', { class: 'fb-toasts', role: 'status', 'aria-live': 'polite' });
        host.append(tray);
    }
    const item = h('div', { class: `fb-toast ${kind}` }, icon(TOAST_ICONS[kind] ?? 'info'), h('span', {}, message));
    tray.append(item);
    while (tray.children.length > 3) tray.firstChild.remove(); // never a wall of toasts
    setTimeout(() => {
        item.classList.add('leaving');
        setTimeout(() => item.remove(), 220);
    }, kind === 'error' ? 7000 : 3200);
}
