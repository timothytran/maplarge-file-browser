import { h, replaceChildren } from '../core/dom.js';
import { formatBytes, formatCount, formatDate, iconOf, isImage, isTextLike, kindOf, parentOf } from '../core/format.js';
import { isAbort } from '../core/api.js';

const MAX_TEXT_PREVIEW = 256 * 1024; // larger files show their first 256 KB

/**
 * Details for the focused item, plus a preview of images and text files.
 * Text is fetched and inserted with textContent, never parsed as HTML; the server also sends
 * previews as text/plain with a sandbox CSP, so a malicious .html file cannot run here.
 */
export class PreviewPane {
    #api;
    #shownKey = '';
    #request = null;

    constructor(api, actions) {
        this.#api = api;
        this.actions = actions;
        this.el = h('aside', { class: 'fb-preview', 'aria-label': 'Details', hidden: true });
    }

    update(state, entry) {
        this.el.hidden = !state.preview;
        if (!state.preview) {
            this.#shownKey = '';
            this.#request?.abort();
            return;
        }
        const size = entry?.isDirectory ? state.sizes?.children?.get(entry.name) : null;
        const key = entry ? `${entry.path}|${entry.modified}|${size?.bytes}` : '';
        if (key === this.#shownKey) return;
        this.#shownKey = key;
        this.#request?.abort();

        if (!entry) {
            replaceChildren(this.el, h('p', { class: 'fb-muted' }, 'Select a file or folder to see its details.'));
            return;
        }

        const facts = [
            ['Type', kindOf(entry)],
            ['Location', `/${parentOf(entry.path)}`],
            ['Size', entry.isDirectory
                ? (size ? `${formatBytes(size.bytes)} · ${formatCount(size.files)} files · ${formatCount(size.folders)} folders` : '—')
                : `${formatBytes(entry.size)} (${formatCount(entry.size)} bytes)`],
            ['Modified', formatDate(entry.modified)],
        ];
        const body = h('div', { class: 'fb-preview-body' });
        replaceChildren(this.el,
            h('div', { class: 'fb-preview-title' }, h('span', { 'aria-hidden': 'true' }, iconOf(entry)), h('strong', {}, entry.name)),
            h('dl', {}, facts.map(([k, v]) => [h('dt', {}, k), h('dd', {}, v)])),
            h('div', { class: 'fb-preview-actions' },
                entry.isDirectory
                    ? h('button', { type: 'button', onclick: () => this.actions.openFolder(entry.path) }, 'Open folder')
                    : h('a', { class: 'button', href: this.#api.downloadUrl([entry.path]), download: entry.name }, 'Download')),
            body);

        if (entry.isDirectory) return;
        if (isImage(entry)) {
            body.append(h('img', { src: this.#api.downloadUrl([entry.path], { inline: true }), alt: entry.name, loading: 'lazy' }));
        } else if (isTextLike(entry)) {
            this.#showText(entry, body);
        } else {
            body.append(h('p', { class: 'fb-muted' }, 'No preview for this type of file.'));
        }
    }

    async #showText(entry, body) {
        const controller = new AbortController();
        this.#request = controller;
        const pre = h('pre', { class: 'fb-muted' }, 'Loading…');
        body.append(pre);
        try {
            const response = await fetch(this.#api.downloadUrl([entry.path], { inline: true }), {
                signal: controller.signal,
                headers: { Range: `bytes=0-${MAX_TEXT_PREVIEW - 1}` }, // the server supports ranges: no need to fetch it all
            });
            if (!response.ok) throw new Error(`HTTP ${response.status}`);
            let text = await response.text();
            if (entry.size > MAX_TEXT_PREVIEW) text += `\n\n… (${formatBytes(entry.size - MAX_TEXT_PREVIEW)} more)`;
            pre.classList.remove('fb-muted');
            pre.textContent = text;
        } catch (error) {
            if (!isAbort(error)) pre.textContent = `Preview failed: ${error.message}`;
        }
    }
}
