import { h, setText } from '../core/dom.js';
import { formatBytes, plural } from '../core/format.js';
import { icon, setIcon } from '../core/icons.js';

/**
 * Turns a drop into a flat list of { file, relativePath }, walking into dropped folders.
 * (dataTransfer.files alone lists a folder as one useless zero-byte "file".)
 * The list also carries `emptyFolders`: relative paths of dropped folders with nothing inside, which an
 * upload of files alone would lose.
 */
export async function collectDroppedFiles(dataTransfer) {
    const entries = [...dataTransfer.items]
        .filter((item) => item.kind === 'file')
        .map((item) => item.webkitGetAsEntry?.())
        .filter(Boolean);

    if (entries.length === 0) {
        return [...dataTransfer.files].map((file) => ({ file, relativePath: file.name }));
    }

    const files = [];
    files.emptyFolders = [];
    // The entries must be read before the event handler returns, which is why they are collected above.
    await Promise.all(entries.map((entry) => walk(entry, '', files)));
    return files;
}

// Finder's and Explorer's own bookkeeping files: never what the user meant to upload.
const SYSTEM_FILES = new Set(['.DS_Store', 'Thumbs.db', 'desktop.ini']);

async function walk(entry, prefix, out) {
    const path = prefix ? `${prefix}/${entry.name}` : entry.name;
    if (entry.isFile) {
        const file = await new Promise((resolve, reject) => entry.file(resolve, reject));
        out.push({ file, relativePath: path });
        return;
    }
    const reader = entry.createReader();
    let any = false;
    // readEntries returns results in batches (100 in Chrome) and must be called until it returns none.
    for (;;) {
        const batch = await new Promise((resolve, reject) => reader.readEntries(resolve, reject));
        if (batch.length === 0) break;
        const wanted = batch.filter((child) => !(child.isFile && SYSTEM_FILES.has(child.name)));
        if (wanted.length) any = true;
        await Promise.all(wanted.map((child) => walk(child, path, out)));
    }
    if (!any) out.emptyFolders.push(path);
}

/**
 * The upload tray: one card per upload, the same shape as every status card in the app:
 * a round tinted icon, a bold title, the percentage at the right, a gradient progress bar and a
 * small meta row. Finished cards turn green and leave by themselves; failed ones stay until dismissed.
 */
export class UploadTray {
    constructor() {
        this.el = h('div', { class: 'fb-uploads', 'aria-live': 'polite' });
    }

    /** Adds a card for an upload of `files` into `destinationLabel`; returns callbacks to drive it. */
    add(files, destinationLabel, abort) {
        const total = files.reduce((sum, f) => sum + f.file.size, 0);
        const title = files.length === 1 ? files[0].relativePath : plural(files.length, 'file');

        const badge = h('span', { class: 'badge-icon tone-blue' }, icon('upload'));
        const pct = h('span', { class: 'pct' }, '0%');
        const fill = h('span', { style: { width: '0%' } });
        const bar = h('span', { class: 'bar', role: 'progressbar', 'aria-valuemin': '0', 'aria-valuemax': '100', 'aria-valuenow': '0', 'aria-label': `Uploading ${title}` }, fill);
        const meta = h('span', { class: 'up-meta' }, `0 B of ${formatBytes(total)} · to ${destinationLabel}`);
        const action = h('button', { type: 'button', class: 'icon-btn', 'aria-label': 'Cancel upload', 'data-tip': 'Cancel upload', 'data-tip-align': 'end', 'data-tip-pos': 'above', onclick: abort }, icon('close'));
        const card = h('div', { class: 'up-card' },
            badge,
            h('div', { class: 'up-title' }, h('strong', { title }, title), pct),
            action,
            bar,
            meta);
        this.el.append(card);

        const finish = (kind, iconName, tone) => {
            action.disabled = false; // it may have been turned off while the server was saving
            card.classList.add(kind);
            badge.className = `badge-icon tone-${tone}`;
            setIcon(badge.firstChild, iconName);
        };

        return {
            progress(loaded, size) {
                const p = Math.min(100, Math.round((loaded / size) * 100));
                fill.style.width = `${p}%`;
                bar.setAttribute('aria-valuenow', String(p));
                setText(pct, `${p}%`);
                if (loaded >= size) {
                    // All sent: the server is putting the files in place, and a cancel now could no longer stop it.
                    action.disabled = true;
                    action.dataset.tip = 'Saving…';
                    setText(meta, `Saving ${formatBytes(size)} to ${destinationLabel}…`);
                } else {
                    setText(meta, `${formatBytes(loaded)} of ${formatBytes(size)} · to ${destinationLabel}`);
                }
            },
            done(message, { partial = false } = {}) {
                // Some files failed: amber, and it stays until dismissed (the toasts say which and why).
                finish(partial ? 'partial' : 'done', partial ? 'alert' : 'check', partial ? 'amber' : 'green');
                bar.classList.add(partial ? 'partial' : 'ok');
                fill.style.width = '100%';
                setText(pct, '100%');
                setText(meta, `${message} · to ${destinationLabel}`);
                if (partial) {
                    action.setAttribute('aria-label', 'Dismiss');
                    action.dataset.tip = 'Dismiss';
                    action.onclick = () => card.remove();
                } else {
                    action.remove();
                    setTimeout(() => card.remove(), 3000);
                }
            },
            cancelled() {
                // The user's own choice, not an error: neutral, and it goes away by itself.
                finish('cancelled', 'close', 'slate');
                setText(pct, '');
                setText(meta, `Cancelled · nothing was saved to ${destinationLabel}`);
                action.remove();
                setTimeout(() => card.remove(), 3000);
            },
            failed(message) {
                finish('failed', 'alert', 'red');
                bar.classList.add('failed');
                setText(pct, '');
                setText(meta, message);
                action.setAttribute('aria-label', 'Dismiss');
                action.dataset.tip = 'Dismiss';
                action.onclick = () => card.remove();
            },
        };
    }
}
