import { h } from '../core/dom.js';

// Small modal prompts and toast messages. They are created inside the file browser's own
// <dialog> (passed in as `host`) so they stack above it in the top layer and inherit its styles.

/** Asks for a line of text. Resolves to the trimmed text, or null when cancelled. */
export function askText(host, { title, label, value = '', confirmText = 'OK', selectStem = false }) {
    return new Promise((resolve) => {
        const input = h('input', { type: 'text', value, required: true, autocomplete: 'off', spellcheck: 'false' });
        const dialog = modal(host, title, [h('label', {}, label, input)], confirmText, false, (ok) => resolve(ok ? input.value.trim() || null : null));
        dialog.showModal();
        input.focus();
        // Like desktop file managers: select "report" in "report.pdf" so typing keeps the extension.
        const dot = value.lastIndexOf('.');
        input.setSelectionRange(0, selectStem && dot > 0 ? dot : value.length);
    });
}

/** Asks a yes/no question. Resolves to true when confirmed. */
export function confirmAction(host, { title, message, confirmText = 'OK', danger = false }) {
    return new Promise((resolve) => {
        const dialog = modal(host, title, [h('p', {}, message)], confirmText, danger, resolve);
        dialog.showModal();
        dialog.querySelector('button[value="ok"]').focus();
    });
}

function modal(host, title, body, confirmText, danger, done) {
    const dialog = h('dialog', { class: 'fb-modal' },
        h('form', { method: 'dialog' },
            h('h3', {}, title),
            body,
            h('div', { class: 'fb-modal-actions' },
                // Cancel is a plain button: Enter in the text field submits with the form's first
                // submit button, which must be OK.
                h('button', { type: 'button', onclick: () => dialog.close('cancel') }, 'Cancel'),
                h('button', { value: 'ok', type: 'submit', class: danger ? 'danger' : 'primary' }, confirmText))));
    // Keep Escape inside: without this the key would also reach the outer dialog and close the browser.
    dialog.addEventListener('keydown', (e) => e.key === 'Escape' && e.stopPropagation());
    dialog.addEventListener('close', () => {
        done(dialog.returnValue === 'ok');
        dialog.remove();
    }, { once: true });
    host.append(dialog);
    return dialog;
}

/** Shows a short message that disappears by itself (errors stay longer). */
export function toast(host, message, kind = 'info') {
    let tray = host.querySelector('.fb-toasts');
    if (!tray) {
        tray = h('div', { class: 'fb-toasts', role: 'status', 'aria-live': 'polite' });
        host.append(tray);
    }
    const item = h('div', { class: `fb-toast ${kind}` }, message);
    tray.append(item);
    setTimeout(() => item.remove(), kind === 'error' ? 8000 : 3500);
}
