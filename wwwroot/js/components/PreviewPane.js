import { h, replaceChildren } from '../core/dom.js';
import { formatBytes, formatCount, formatDate, isImage, isTextLike, kindOf, parentOf, plural } from '../core/format.js';
import { icon, kindStyle } from '../core/icons.js';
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
        const key = entry ? `${entry.path}|${entry.modified}|${size?.bytes}|${state.sizes?.pending}` : `none|${state.selected.size}`;
        if (key === this.#shownKey) return;
        this.#shownKey = key;
        this.#request?.abort();

        const close = h('button', {
            type: 'button', class: 'icon-btn', 'aria-label': 'Close details', 'data-tip': 'Close · Space', 'data-tip-align': 'end',
            onclick: () => this.actions.togglePreview(),
        }, icon('close'));

        if (!entry) {
            replaceChildren(this.el,
                h('div', { class: 'pv-head' }, h('div', { class: 'pv-title' }), close),
                h('div', { class: 'empty-state', style: { margin: 'auto' } },
                    h('span', { class: 'badge-icon xl tone-slate' }, icon('preview')),
                    h('h3', {}, state.selected.size > 1 ? `${formatCount(state.selected.size)} items selected` : 'Nothing selected'),
                    h('p', {}, state.selected.size > 1 ? 'Focus a single item to see its details.' : 'Select a file to see its details and a preview.')));
            return;
        }

        const { name: iconName, tone } = kindStyle(entry);
        const sizeText = entry.isDirectory
            ? (size ? formatBytes(size.bytes) : state.sizes?.pending ? 'Calculating…' : '—')
            : formatBytes(entry.size);
        const facts = [
            ['Location', `/${parentOf(entry.path)}`],
            ['Modified', formatDate(entry.modified)],
            entry.isDirectory
                ? ['Contains', size ? `${plural(size.files, 'file')}, ${plural(size.folders, 'folder')}` : '—']
                : ['Size', `${formatCount(entry.size)} bytes`],
        ];

        const media = h('div', { class: 'pv-media' });
        replaceChildren(this.el,
            h('div', { class: 'pv-head' },
                h('span', { class: `badge-icon xl tone-${tone}` }, icon(iconName)),
                h('div', { class: 'pv-title' },
                    h('strong', { title: entry.name }, entry.name),
                    h('div', { class: 'chips' },
                        h('span', { class: 'chip' }, kindOf(entry)),
                        h('span', { class: 'chip accent' }, sizeText))),
                close),
            h('div', { class: 'pv-actions' },
                entry.isDirectory
                    ? h('button', { type: 'button', class: 'btn small', onclick: () => this.actions.openFolder(entry.path) }, icon('open'), 'Open')
                    : h('a', { class: 'btn small', href: this.#api.downloadUrl([entry.path]), download: entry.name }, icon('download'), 'Download'),
                entry.isDirectory && h('a', { class: 'btn small ghost', href: this.#api.downloadUrl([entry.path]), download: '' }, icon('archive'), 'Zip'),
                h('button', { type: 'button', class: 'btn small ghost', 'data-tip': 'Copy a link to exactly this view', onclick: () => this.actions.copyLink(entry.path) }, icon('link'), 'Copy link')),
            h('dl', { class: 'pv-facts' }, facts.map(([k, v]) => [h('dt', {}, k), h('dd', {}, v)])),
            media);

        if (entry.isDirectory) return;
        if (isImage(entry)) {
            media.append(h('img', { src: this.#api.downloadUrl([entry.path], { inline: true }), alt: entry.name, loading: 'lazy' }));
        } else if (isTextLike(entry)) {
            this.#showText(entry, media);
        } else {
            media.append(h('div', { class: 'pv-note' }, icon('info'), 'No preview for this kind of file. Download it to open it.'));
        }
    }

    async #showText(entry, media) {
        const controller = new AbortController();
        this.#request = controller;
        const pre = h('pre', {}, h('span', { class: 'skeleton', style: { width: '70%' } }));
        media.append(pre);
        try {
            const response = await fetch(this.#api.downloadUrl([entry.path], { inline: true }), {
                signal: controller.signal,
                headers: { Range: `bytes=0-${MAX_TEXT_PREVIEW - 1}` }, // the server supports ranges: no need to fetch it all
            });
            if (!response.ok) throw new Error(`HTTP ${response.status}`);
            let text = await response.text();
            if (entry.size > MAX_TEXT_PREVIEW) text += `\n\n… ${formatBytes(entry.size - MAX_TEXT_PREVIEW)} more`;
            pre.textContent = text || '(empty file)';
        } catch (error) {
            if (!isAbort(error)) pre.textContent = `Preview failed: ${error.message}`;
        }
    }
}
