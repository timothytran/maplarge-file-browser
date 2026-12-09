import { h, replaceChildren } from '../core/dom.js';
import { folderSizeText, formatBytes, formatCount, formatDate, extensionOf, isImage, isTextLike, isUnreachableLink, kindOf, linkNote, parentOf, plural } from '../core/format.js';
import { icon, kindStyle } from '../core/icons.js';
import { isAbort } from '../core/api.js';

const MAX_TEXT_PREVIEW = 256 * 1024; // larger files show their first 256 KB
const MAX_SVG_PREVIEW = 2 * 1024 * 1024;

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
        // A folder's facts change when its size arrives; a file's do not, so the sizes scan finishing
        // must not rebuild (and re-fetch) a file preview.
        const sizeKey = entry?.isDirectory ? `${size?.bytes}|${state.sizes?.pending}` : '';
        const key = entry ? `${entry.path}|${entry.modified}|${entry.size}|${sizeKey}` : `none|${state.selected.size}`;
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
        const unreachable = isUnreachableLink(entry);
        const sizeText = entry.isDirectory
            ? (size ? folderSizeText(size) : state.sizes?.pending ? 'Calculating…' : '—')
            : entry.size == null ? '—' : formatBytes(entry.size);
        const facts = [
            ['Location', `/${parentOf(entry.path)}`],
            ['Modified', formatDate(entry.modified)],
            entry.isDirectory
                ? ['Contains', size ? `${plural(size.files, 'file')}, ${plural(size.folders, 'folder')}${size.unreadable ? ' (some could not be read)' : ''}` : '—']
                : ['Size', entry.size == null ? '—' : `${formatCount(entry.size)} bytes`],
            entry.link && ['Link', { Inside: 'To an item in this home folder', Outside: 'To a place outside the home folder', Broken: 'To nothing (its target is gone)' }[entry.link] ?? entry.link],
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
                unreachable ? null
                    : entry.isDirectory
                        ? h('button', { type: 'button', class: 'btn small', onclick: () => this.actions.openFolder(entry.path) }, icon('open'), 'Open')
                        : h('button', { type: 'button', class: 'btn small', onclick: () => this.actions.downloadPath(entry.path) }, icon('download'), 'Download'),
                !unreachable && entry.isDirectory && h('button', { type: 'button', class: 'btn small ghost', onclick: () => this.actions.downloadPath(entry.path) }, icon('archive'), 'Zip'),
                h('button', { type: 'button', class: 'btn small ghost', 'data-tip': 'Copy a link to exactly this view', onclick: () => this.actions.copyLink(entry.path) }, icon('link'), 'Copy link')),
            h('dl', { class: 'pv-facts' }, facts.filter(Boolean).map(([k, v]) => [h('dt', {}, k), h('dd', {}, v)])),
            media);

        if (entry.isDirectory) return;
        if (unreachable) {
            media.append(h('div', { class: 'pv-note' }, icon('info'), linkNote(entry)));
            return;
        }
        if (isImage(entry)) {
            media.append(this.#image(this.#api.downloadUrl([entry.path], { inline: true }), entry.name, media));
        } else if (extensionOf(entry.name) === 'svg') {
            this.#showSvg(entry, media);
        } else if (isTextLike(entry)) {
            this.#showText(entry, media);
        } else {
            media.append(h('div', { class: 'pv-note' }, icon('info'), 'No preview for this kind of file. Download it to open it.'));
        }
    }

    /** An <img> that turns into a short note, instead of the browser's broken-image icon, if it cannot be shown. */
    #image(src, alt, media) {
        const img = h('img', { src, alt, loading: 'lazy' });
        img.addEventListener('error', () => img.replaceWith(
            h('div', { class: 'pv-note' }, icon('alert'), 'This image could not be shown. It may be damaged or in a format the browser cannot read.')), { once: true });
        return img;
    }

    /**
     * SVG can carry script, so the server never serves it as an image from this origin. Here its text is fetched
     * (as plain text) and shown through an <img> pointing at a blob: an image element never runs a picture's script.
     */
    async #showSvg(entry, media) {
        if (entry.size > MAX_SVG_PREVIEW) {
            media.append(h('div', { class: 'pv-note' }, icon('info'), 'This SVG is too large to preview. Download it to open it.'));
            return;
        }
        const controller = new AbortController();
        this.#request = controller;
        try {
            const response = await fetch(this.#api.downloadUrl([entry.path], { inline: true }), { signal: controller.signal });
            if (!response.ok) throw new Error(`HTTP ${response.status}`);
            const url = URL.createObjectURL(new Blob([await response.text()], { type: 'image/svg+xml' }));
            const img = this.#image(url, entry.name, media);
            img.addEventListener('load', () => URL.revokeObjectURL(url), { once: true });
            img.addEventListener('error', () => URL.revokeObjectURL(url), { once: true });
            media.append(img);
        } catch (error) {
            if (!isAbort(error)) media.append(h('div', { class: 'pv-note' }, icon('alert'), `Preview failed: ${error.message}`));
        }
    }

    async #showText(entry, media) {
        const controller = new AbortController();
        this.#request = controller;
        const pre = h('pre', {}, h('span', { class: 'skeleton', style: { width: '70%' } }));
        media.append(pre);
        if (entry.size === 0) {
            pre.textContent = '(empty file)'; // nothing to fetch, and a range request on 0 bytes is a 416
            return;
        }
        try {
            const response = await fetch(this.#api.downloadUrl([entry.path], { inline: true }), {
                signal: controller.signal,
                headers: { Range: `bytes=0-${MAX_TEXT_PREVIEW - 1}` }, // the server supports ranges: no need to fetch it all
            });
            if (response.status === 416) { // emptied since the listing was loaded
                pre.textContent = '(empty file)';
                return;
            }
            if (!response.ok) throw new Error(`HTTP ${response.status}`);
            let text = await response.text();
            if (entry.size > MAX_TEXT_PREVIEW) text += `\n\n… ${formatBytes(entry.size - MAX_TEXT_PREVIEW)} more`;
            pre.textContent = text || '(empty file)';
        } catch (error) {
            if (!isAbort(error)) pre.textContent = `Preview failed: ${error.message}`;
        }
    }
}
