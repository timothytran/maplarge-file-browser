import { h } from '../core/dom.js';
import { icon } from '../core/icons.js';

// Small modal prompts and toast messages. They are created inside the file browser's own
// <dialog> (passed in as `host`) so they stack above it in the top layer and inherit its styles.

/**
 * Asks for a line of text. Resolves to the trimmed text, or null when cancelled.
 * With `onSubmit`, the dialog stays open while it runs and resolves to its result; if it throws, the message is
 * shown under the field and the typed text is kept, so a name that is taken can simply be corrected.
 */
export function askText(host, { title, text, label, value = '', confirmText = 'OK', selectStem = false, iconName = 'rename', tone = 'blue', onSubmit, emptyMessage = 'Enter a name.' }) {
    return new Promise((resolve) => {
        const input = h('input', { type: 'text', value, autocomplete: 'off', spellcheck: 'false' }); // checked on submit
        const error = h('p', { class: 'fb-modal-error', role: 'alert', hidden: true });
        const body = [text && h('p', {}, text), h('label', {}, label, input), error];
        let result = null;
        let pending = false;
        const dialog = modal(host, { title, iconName, tone, body, confirmText }, (ok) => resolve(ok ? result : null));
        const showError = (message) => {
            error.textContent = message;
            error.hidden = false;
            input.setAttribute('aria-invalid', 'true');
            input.focus();
        };
        input.addEventListener('input', () => { error.hidden = true; input.removeAttribute('aria-invalid'); });
        const form = dialog.querySelector('form');
        form.addEventListener('submit', async (event) => {
            event.preventDefault(); // closing is decided here
            const typed = input.value.trim();
            if (!typed && emptyMessage) {
                showError(emptyMessage);
                return;
            }
            if (!onSubmit) {
                result = typed;
                dialog.close('ok');
                return;
            }
            // While the server works, the dialog can't be dismissed: the change may still happen, and closing
            // would leave the list showing the old name.
            const buttons = dialog.querySelectorAll('button');
            buttons.forEach((b) => { b.disabled = true; });
            pending = true;
            try {
                result = await onSubmit(typed);
                pending = false;
                dialog.close('ok');
            } catch (failure) {
                pending = false;
                showError(failure.message);
            } finally {
                buttons.forEach((b) => { b.disabled = false; });
            }
        });
        // Escape: the browser honours only one preventDefault of a dialog's cancel per user action, so stop the key itself.
        dialog.addEventListener('keydown', (event) => { if (pending && event.key === 'Escape') event.preventDefault(); });
        dialog.addEventListener('cancel', (event) => pending && event.preventDefault());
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
