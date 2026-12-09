import { debounce, h, replaceChildren, setText, toggleClass } from '../core/dom.js';
import { icon } from '../core/icons.js';
import { DRAG_TYPE } from './FileList.js';

const SEARCH_DELAY_MS = 250;
const MAX_CRUMBS = 4; // deeper paths show "home / … / parent / current"

export const MOD = /Mac|iPhone|iPad/.test(globalThis.navigator?.platform ?? '') ? '⌘' : 'Ctrl+';

/**
 * Header of the browser: breadcrumbs, search box and the action buttons. Buttons are enabled from
 * the state (selection, clipboard, read-only) and call `actions.<name>()`. Every button says what it
 * does, and its shortcut, in a bubble on hover and keyboard focus.
 */
export class Toolbar {
    #actions;
    #buttons = {};
    #crumbsKey = null;
    #lastQuery = '';
    #sentQuery = null; // the last query this box asked for, so its own search coming back is not "from elsewhere"

    constructor(actions) {
        this.#actions = actions;

        // kind: 'primary' | 'ghost' (pill with a label) or 'icon' (round, label only in the bubble)
        const button = (name, iconName, label, tip, { kind = 'icon', onclick, align, extraClass = '' } = {}) => {
            const props = {
                type: 'button', 'aria-label': label, 'data-tip': tip, 'data-tip-align': align,
                onclick: onclick ?? (() => actions[name]()),
            };
            const b = kind === 'icon'
                ? h('button', { ...props, class: `icon-btn ${extraClass}`.trim() }, icon(iconName))
                : h('button', { ...props, class: `btn small ${kind === 'ghost' ? 'ghost' : ''} ${extraClass}`.trim() }, icon(iconName), h('span', { class: 'btn-label' }, label));
            this.#buttons[name] = b;
            return b;
        };

        this.crumbs = h('nav', { class: 'fb-crumbs', 'aria-label': 'Folder path' });

        this.searchInput = h('input', {
            type: 'search', placeholder: 'Search this folder and below', 'aria-label': 'Search files and folders',
            spellcheck: 'false', autocomplete: 'off', enterkeyhint: 'search',
        });
        this.clearButton = h('button', {
            type: 'button', class: 'icon-btn', 'aria-label': 'Clear search', 'data-tip': 'Clear search · Esc', 'data-tip-align': 'end', hidden: true,
            onclick: () => this.#clearSearch(),
        }, icon('close'));
        const hint = h('kbd', { 'aria-hidden': 'true', 'data-tip': 'Tip: *.pdf, ext:cs,js, type:folder, "exact phrase"', 'data-tip-align': 'end' }, '/');
        this.search = h('div', { class: 'fb-search', role: 'search' }, icon('search'), this.searchInput, hint, this.clearButton);

        this.runSearch = debounce(() => {
            this.#noteSent();
            actions.search(this.searchInput.value);
        }, SEARCH_DELAY_MS);
        this.searchInput.addEventListener('input', () => {
            this.clearButton.hidden = !this.searchInput.value;
            hint.hidden = !!this.searchInput.value;
            this.runSearch();
        });
        this.searchInput.addEventListener('keydown', (e) => {
            if (e.key === 'Enter') {
                this.runSearch.cancel();
                this.#noteSent();
                actions.search(this.searchInput.value);
            } else if (e.key === 'Escape' && this.searchInput.value) {
                e.preventDefault(); // clear the search instead of closing the dialog
                e.stopPropagation();
                this.#clearSearch();
            } else if (e.key === 'ArrowDown') {
                e.preventDefault();
                actions.focusList();
            }
        });

        this.fileInput = h('input', { type: 'file', multiple: true, hidden: true, onchange: () => this.#pick(this.fileInput) });
        this.folderInput = h('input', { type: 'file', multiple: true, hidden: true, webkitdirectory: true, onchange: () => this.#pick(this.folderInput) });

        this.el = h('div', { class: 'fb-toolbar' },
            h('div', { class: 'fb-row top' },
                button('up', 'up', 'Up one folder', 'Up one folder · Backspace', { align: 'start' }),
                this.crumbs,
                this.search),
            h('div', { class: 'fb-row fb-actions' },
                h('div', { class: 'fb-group' },
                    button('uploadFiles', 'upload', 'Upload', 'Upload files, or drop them on the list', { kind: 'primary', align: 'start', onclick: () => this.pickFiles() }),
                    button('uploadFolder', 'uploadFolder', 'Upload folder', 'Upload a whole folder', { onclick: () => this.pickFolder(), extraClass: 'hide-phone' }),
                    button('newFolder', 'folderPlus', 'New folder', 'New folder · Shift+N', { kind: 'ghost' })),
                h('div', { class: 'fb-segment', role: 'group', 'aria-label': 'Edit' },
                    button('cut', 'cut', 'Cut', `Cut · ${MOD}X`),
                    button('copy', 'copy', 'Copy', `Copy · ${MOD}C`),
                    button('paste', 'paste', 'Paste', `Paste here · ${MOD}V`),
                    button('rename', 'rename', 'Rename', 'Rename · F2'),
                    button('remove', 'trash', 'Delete', 'Delete · Del', { extraClass: 'danger' })),
                h('div', { class: 'fb-group' },
                    button('download', 'download', 'Download', 'Download (folders and several items as .zip)', { kind: 'ghost' }),
                    button('togglePreview', 'preview', 'Details', 'Details and preview · Space', { align: 'end' }),
                    button('refresh', 'refresh', 'Refresh', 'Refresh · R', { align: 'end', extraClass: 'hide-phone' }))),
            this.fileInput,
            this.folderInput);

        this.pasteBadge = h('span', { class: 'badge', hidden: true });
        this.#buttons.paste.append(this.pasteBadge);
    }

    pickFiles() {
        this.fileInput.click();
    }

    pickFolder() {
        this.folderInput.click();
    }

    update(state) {
        const selection = state.selected.size;
        const writable = !state.info?.readOnly;
        const inFolder = !state.query;
        const enable = (name, on) => { this.#buttons[name].disabled = !on; };

        enable('up', state.path !== '' || state.query !== '');
        enable('newFolder', writable && inFolder);
        enable('uploadFiles', writable && inFolder);
        enable('uploadFolder', writable && inFolder);
        enable('download', selection > 0);
        enable('cut', writable && selection > 0);
        enable('copy', writable && selection > 0);
        enable('paste', writable && inFolder && !!state.clipboard);
        enable('rename', writable && selection === 1);
        enable('remove', writable && selection > 0);

        const preview = this.#buttons.togglePreview;
        preview.setAttribute('aria-pressed', String(state.preview));
        toggleClass(preview, 'on', state.preview);

        const count = state.clipboard?.paths.length ?? 0;
        this.pasteBadge.hidden = count === 0;
        setText(this.pasteBadge, String(count));
        this.#buttons.paste.dataset.tip = count
            ? `Paste ${count} ${state.clipboard.mode === 'cut' ? 'cut' : 'copied'} item${count === 1 ? '' : 's'} here · ${MOD}V`
            : `Paste here · ${MOD}V`;

        // Don't fight the user: overwrite the box only when the URL changed the query (Back, a deep link), not
        // while they type (their text is ahead of the debounced search, so the query has not caught up yet).
        const queryChangedElsewhere = state.query !== this.#lastQuery && state.query !== this.#sentQuery;
        this.#lastQuery = state.query;
        // Once the URL has caught up with what the box asked for, forget it: a later Back/Forward to that same
        // query is history, not the box's own search.
        if (state.query === this.#sentQuery) this.#sentQuery = null;
        if (queryChangedElsewhere && this.searchInput.value.trim() !== state.query) {
            this.runSearch.cancel?.();
            this.searchInput.value = state.query;
            this.clearButton.hidden = !state.query;
            this.search.querySelector('kbd').hidden = !!state.query;
        }
        this.#renderCrumbs(state);
    }

    /** Remembers the query this box is about to ask for; a search that changes nothing leaves nothing to remember. */
    #noteSent() {
        const query = this.searchInput.value.trim();
        this.#sentQuery = query !== this.#lastQuery ? query : null;
    }

    focusSearch() {
        this.searchInput.focus();
        this.searchInput.select();
    }

    #clearSearch() {
        this.runSearch.cancel();
        this.searchInput.value = '';
        this.clearButton.hidden = true;
        this.search.querySelector('kbd').hidden = false;
        this.#noteSent(); // a clear when nothing is searched changes nothing, so leaves nothing to remember
        this.#actions.search('');
        this.searchInput.focus();
    }

    #renderCrumbs(state) {
        const key = `${state.info?.homeName}|${state.path}|${state.query}`;
        if (key === this.#crumbsKey) return;
        this.#crumbsKey = key;

        const segments = state.path ? state.path.split('/') : [];
        const pathAt = (i) => segments.slice(0, i + 1).join('/');
        const items = [this.#crumb([icon('home'), h('span', {}, state.info?.homeName ?? 'Home')], '', segments.length === 0 && !state.query, 'home')];
        items[0].setAttribute('aria-label', state.info?.homeName ?? 'Home'); // its label is hidden on a phone

        // Long paths keep the home, the parent and the current folder; the middle folds into "…".
        // On a phone (CSS) only home, "…" and the current folder show, and there "…" always opens the parent,
        // so it is a separate crumb from the desktop one (which stands for the folders above the parent).
        const last = segments.length - 1;
        let start = 0;
        const addMore = (upTo, extraClass) => {
            const hidden = segments.slice(0, upTo + 1).join(' / ');
            items.push(icon('chevron', `fb-sep ${extraClass}`));
            const more = this.#crumb([h('span', {}, '…')], pathAt(upTo), false, `more ${extraClass}`);
            more.dataset.tip = hidden;
            more.setAttribute('aria-label', `Open ${hidden}`);
            items.push(more);
        };
        if (segments.length > MAX_CRUMBS - 1) {
            start = segments.length - 2;
            addMore(start - 1, 'fb-mid'); // desktop only
        }
        if (segments.length >= 2) addMore(last - 1, 'fb-phone-only');
        for (let i = start; i < segments.length; i++) {
            const mid = i < last ? ' fb-mid' : ''; // hidden on a phone, where "…" stands for them
            items.push(icon('chevron', `fb-sep${mid}`));
            items.push(this.#crumb([h('span', {}, segments[i])], pathAt(i), i === last && !state.query, mid.trim()));
        }
        if (state.query) {
            items.push(icon('chevron', 'fb-sep'));
            items.push(h('span', { class: 'chip accent fb-crumb-search' }, icon('search'), 'Results'));
        }
        replaceChildren(this.crumbs, items);
    }

    #crumb(content, path, current, extraClass = '') {
        const b = h('button', { type: 'button', class: `fb-crumb ${extraClass}`.trim(), 'aria-current': current ? 'page' : false, onclick: () => this.#actions.openFolder(path) }, content);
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
    }

    #pick(input) {
        const files = [...input.files].map((file) => ({ file, relativePath: file.webkitRelativePath || file.name }));
        input.value = ''; // allow picking the same files again
        if (files.length) this.#actions.upload(files);
    }
}
