import { h, setText } from '../core/dom.js';
import { formatBytes, plural } from '../core/format.js';

/**
 * Turns a drop into a flat list of { file, relativePath }, walking into dropped folders.
 * (dataTransfer.files alone lists a folder as one useless zero-byte "file".)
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
    // The entries must be read before the event handler returns, which is why they are collected above.
    await Promise.all(entries.map((entry) => walk(entry, '', files)));
    return files;
}

async function walk(entry, prefix, out) {
    const path = prefix ? `${prefix}/${entry.name}` : entry.name;
    if (entry.isFile) {
        const file = await new Promise((resolve, reject) => entry.file(resolve, reject));
        out.push({ file, relativePath: path });
        return;
    }
    const reader = entry.createReader();
    // readEntries returns results in batches (100 in Chrome) and must be called until it returns none.
    for (;;) {
        const batch = await new Promise((resolve, reject) => reader.readEntries(resolve, reject));
        if (batch.length === 0) break;
        await Promise.all(batch.map((child) => walk(child, path, out)));
    }
}

/**
 * The upload tray: one line per upload with a progress bar and a cancel button.
 * Finished lines disappear after a moment; failed ones stay until dismissed.
 */
export class UploadTray {
    constructor() {
        this.el = h('div', { class: 'fb-uploads', 'aria-live': 'polite' });
    }

    /** Adds a line for an upload of `files` into `destinationLabel`; returns callbacks to drive it. */
    add(files, destinationLabel, abort) {
        const total = files.reduce((sum, f) => sum + f.file.size, 0);
        const label = files.length === 1 ? files[0].relativePath : plural(files.length, 'file');
        const bar = h('progress', { max: '100', value: '0' });
        const text = h('span', { class: 'fb-upload-text' }, `${label} → ${destinationLabel} · ${formatBytes(total)}`);
        const percent = h('span', { class: 'fb-upload-percent' }, '0%');
        const cancel = h('button', { type: 'button', class: 'link', title: 'Cancel upload', onclick: abort }, '✕');
        const line = h('div', { class: 'fb-upload' }, text, bar, percent, cancel);
        this.el.append(line);

        const dismiss = (delay) => setTimeout(() => line.remove(), delay);
        return {
            progress(loaded, size) {
                const p = Math.round((loaded / size) * 100);
                bar.value = p;
                setText(percent, `${p}%`);
            },
            done(message) {
                bar.value = 100;
                setText(percent, '✓');
                setText(text, message);
                cancel.remove();
                dismiss(2500);
            },
            failed(message) {
                line.classList.add('failed');
                setText(text, message);
                setText(cancel, 'Dismiss');
                cancel.onclick = () => line.remove();
            },
        };
    }
}
