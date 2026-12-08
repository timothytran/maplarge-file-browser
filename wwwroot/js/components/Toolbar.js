import { debounce, h, replaceChildren, setText, toggleClass } from '../core/dom.js';
import { DRAG_TYPE } from './FileList.js';

const SEARCH_DELAY_MS = 250;

/**
 * Header of the browser: breadcrumbs, search box and the action buttons. Buttons are
 * enabled from the state (selection, clipboard, read-only) and call `actions.<name>()`.
 */
export class Toolbar {
    #actions;
    #buttons = {};
    #crumbsKey = null;

    constructor(actions) {
        this.#actions = actions;

        const button = (name, label, title, extra = {}) => {
            const b = h('button', { type: 'button', title, 'aria-label': title, onclick: () => actions[name](), ...extra }, label);
            this.#buttons[name] = b;
            return b;
        };

        this.crumbs = h('nav', { class: 'fb-crumbs', 'aria-label': 'Folder path' });

        this.search = h('input', {
            type: 'search', class: 'fb-search', placeholder: 'Search this folder and below…  (*.pdf, ext:cs, type:folder)',
            'aria-label': 'Search', spellcheck: 'false', autocomplete: 'off',
        });
        const runSearch = debounce(() => actions.search(this.search.value), SEARCH_DELAY_MS);
        this.search.addEventListener('input', runSearch);
        this.search.addEventListener('keydown', (e) => {
            if (e.key === 'Enter') {
                runSearch.cancel();
                actions.search(this.search.value);
            } else if (e.key === 'Escape' && this.search.value) {
                e.preventDefault(); // clear the search instead of closing the dialog
                e.stopPropagation();
                runSearch.cancel();
                this.search.value = '';
                actions.search('');
            } else if (e.key === 'ArrowDown') {
                e.preventDefault();
                actions.focusList();
            }
        });

        this.fileInput = h('input', { type: 'file', multiple: true, hidden: true, onchange: () => this.#pick(this.fileInput) });
        this.folderInput = h('input', { type: 'file', multiple: true, hidden: true, webkitdirectory: true, onchange: () => this.#pick(this.folderInput) });

        this.el = h('div', { class: 'fb-toolbar' },
            h('div', { class: 'fb-row' },
                button('up', '↑', 'Up one folder (Backspace)'),
                this.crumbs,
                this.search),
            h('div', { class: 'fb-row fb-actions' },
                h('div', { class: 'fb-group' },
                    button('newFolder', '＋ Folder', 'New folder (Shift+N)'),
                    button('uploadFiles', '⇪ Upload', 'Upload files (or drop them on the list)', { onclick: () => this.fileInput.click() }),
                    button('uploadFolder', '⇪ Folder', 'Upload a folder', { onclick: () => this.folderInput.click() }),
                    button('download', '⇩ Download', 'Download the selection (folders and multiple items as .zip)')),
                h('div', { class: 'fb-group' },
                    button('cut', '✂ Cut', 'Cut (Ctrl+X)'),
                    button('copy', '⧉ Copy', 'Copy (Ctrl+C)'),
                    button('paste', '📋 Paste', 'Paste into this folder (Ctrl+V)'),
                    button('rename', '✎ Rename', 'Rename (F2)'),
                    button('remove', '🗑 Delete', 'Delete (Delete key)', { class: 'danger' })),
                h('div', { class: 'fb-group' },
                    button('togglePreview', '👁 Preview', 'Show details and preview (Space)', { 'aria-pressed': 'false' }),
                    button('refresh', '⟳', 'Refresh (R)'))),
            this.fileInput,
            this.folderInput);
    }

    update(state) {
        const selection = state.selected.size;
        const writable = !state.info?.readOnly;
        const enable = (name, on) => { this.#buttons[name].disabled = !on; };

        enable('up', state.path !== '' || state.query !== '');
        enable('newFolder', writable && !state.query);
        enable('uploadFiles', writable && !state.query);
        enable('uploadFolder', writable && !state.query);
        enable('download', selection > 0);
        enable('cut', writable && selection > 0);
        enable('copy', writable && selection > 0);
        enable('paste', writable && !state.query && !!state.clipboard);
        enable('rename', writable && selection === 1);
        enable('remove', writable && selection > 0);
        this.#buttons.togglePreview.setAttribute('aria-pressed', String(state.preview));
        toggleClass(this.#buttons.togglePreview, 'active', state.preview);
        setText(this.#buttons.paste, state.clipboard ? `📋 Paste (${state.clipboard.paths.length})` : '📋 Paste');

        // Don't fight the user: only overwrite the box when the URL changed the query (Back, deep link).
        if (document.activeElement !== this.search && this.search.value !== state.query) {
            this.search.value = state.query;
        }
        this.#renderCrumbs(state);
    }

    focusSearch() {
        this.search.focus();
        this.search.select();
    }

    #renderCrumbs(state) {
        const key = `${state.info?.homeName}|${state.path}|${state.query}`;
        if (key === this.#crumbsKey) return;
        this.#crumbsKey = key;

        const segments = state.path ? state.path.split('/') : [];
        const crumb = (label, path, current) => {
            const b = h('button', { type: 'button', class: 'fb-crumb', 'aria-current': current ? 'page' : false, onclick: () => this.#actions.openFolder(path) }, label);
            // Crumbs are drop targets too: drag items onto a parent folder to move them up.
            b.addEventListener('dragover', (e) => {
                if (!current && e.dataTransfer.types.includes(DRAG_TYPE)) {
                    e.preventDefault();
                    b.classList.add('drop-target');
                }
            });
            b.addEventListener('dragleave', () => b.classList.remove('drop-target'));
            b.addEventListener('drop', (e) => {
                b.classList.remove('drop-target');
                const data = e.dataTransfer.getData(DRAG_TYPE);
                if (data) {
                    e.preventDefault();
                    this.#actions.moveInto(JSON.parse(data), path, e.altKey || e.ctrlKey || e.metaKey);
                }
            });
            return b;
        };

        const items = [crumb(`🏠 ${state.info?.homeName ?? 'Home'}`, '', segments.length === 0 && !state.query)];
        segments.forEach((name, i) => {
            items.push(h('span', { class: 'fb-sep', 'aria-hidden': 'true' }, '/'));
            items.push(crumb(name, segments.slice(0, i + 1).join('/'), i === segments.length - 1 && !state.query));
        });
        if (state.query) {
            items.push(h('span', { class: 'fb-sep', 'aria-hidden': 'true' }, '/'));
            items.push(h('span', { class: 'fb-crumb-search' }, `Search: “${state.query}”`));
        }
        replaceChildren(this.crumbs, items);
    }

    #pick(input) {
        const files = [...input.files].map((file) => ({ file, relativePath: file.webkitRelativePath || file.name }));
        input.value = ''; // allow picking the same files again
        if (files.length) this.#actions.upload(files);
    }
}
