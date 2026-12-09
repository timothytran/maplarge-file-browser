import { h, isTyping, replaceChildren } from '../core/dom.js';
import { ApiError, isAbort } from '../core/api.js';
import { formatBytes, formatCount, isUnreachableLink, linkNote, parentOf, plural } from '../core/format.js';
import { moveFocus, retain, select, selectAll } from '../core/selection.js';
import { sortEntries } from '../core/sorting.js';
import { Store } from '../core/store.js';
import { icon } from '../core/icons.js';
import { buildUrl, DEFAULT_STATE, parseUrl, pickUrlState } from '../core/urlState.js';
import { ContextMenu } from './ContextMenu.js';
import { askText, confirmAction, toast } from './Dialogs.js';
import { FileList } from './FileList.js';
import { PreviewPane } from './PreviewPane.js';
import { StatusBar } from './StatusBar.js';
import { MOD, Toolbar } from './Toolbar.js';
import { collectDroppedFiles, UploadTray } from './Uploads.js';

const FOCUS_URL_DELAY_MS = 300;    // arrow-key focus changes are written to the URL once they settle
const CLIPBOARD_KEY = 'fileBrowser.clipboard';

/**
 * The file browser component: owns the state, talks to the API and wires the parts together.
 *
 * Data flows one way:
 *   user action -> navigate() -> URL (history) -> applyUrl() -> store -> render() -> components
 * Back/Forward and deep links enter the same path through applyUrl(), so a URL always renders the
 * same view however it was reached. State that is not worth a URL (the loaded data, selection
 * beyond the focused item, the clipboard) lives only in the store.
 *
 * The whole component lives inside a <dialog>; opening and closing it is part of the URL too.
 */
export class FileBrowser {
    #api;
    #dialog;
    #store;
    #loadController = null;
    #sizesController = null;
    #focusUrlTimer = 0;
    #rowsCache = { key: null, rows: [] };
    #lastPath = '';

    constructor({ dialog, api }) {
        this.#api = api;
        this.#dialog = dialog;
        this.#store = new Store({
            ...DEFAULT_STATE,
            info: null,
            status: 'idle',          // idle | loading | ready | error
            error: '',
            view: null,              // { mode: 'list'|'search', entries, totals, truncated?, scanned?, elapsedMs? }
            sizes: null,             // { path, pending, total, children: Map, partial }
            selected: new Set(),
            anchor: '',
            clipboard: readClipboard(), // { mode: 'cut'|'copy', paths }
        });

        const actions = this.#actions();
        this.toolbar = new Toolbar(actions);
        this.list = new FileList({
            onSelect: (path, modifiers) => this.#select(path, modifiers),
            onClearSelection: () => this.#setSelection({ selected: new Set(), anchor: '', focus: '' }),
            onActivate: (entry) => this.#activate(entry),
            onSort: (key) => this.#sortBy(key),
            onKeyDown: (event) => this.#onListKey(event),
            onDropFiles: (dataTransfer, folder) => this.#dropFiles(dataTransfer, folder),
            onMoveInto: (paths, folder, copy) => actions.moveInto(paths, folder, copy),
            onContextMenu: (entry, x, y) => this.#openContextMenu(entry, x, y),
        });
        this.preview = new PreviewPane(api, actions);
        this.status = new StatusBar({ onClearSelection: () => this.#setSelection({ selected: new Set(), anchor: '', focus: '' }) });
        this.uploads = new UploadTray();
        this.menu = new ContextMenu(dialog);
        this.titleChips = h('div', { class: 'chips' });

        dialog.replaceChildren(
            h('header', { class: 'fb-titlebar' },
                h('span', { class: 'badge-icon' }, icon('layers')),
                h('h2', { id: 'fb-title' }, 'File Browser'),
                this.titleChips,
                h('span', { class: 'spacer' }),
                h('button', { type: 'button', class: 'icon-btn', 'aria-label': 'Close', 'data-tip': 'Close · Esc', 'data-tip-align': 'end', onclick: () => this.close() }, icon('close'))),
            this.toolbar.el,
            h('div', { class: 'fb-main' }, this.list.el, this.preview.el),
            this.uploads.el,
            this.status.el);
        dialog.setAttribute('aria-labelledby', 'fb-title');
    }

    async start() {
        this.#store.subscribe((state, previous) => this.#render(state, previous));
        window.addEventListener('popstate', () => this.#applyUrl(parseUrl(location.href)));
        // Esc or the close button: the dialog closes itself, then the URL follows.
        this.#dialog.addEventListener('close', () => {
            if (this.#store.state.open) this.navigate({ open: false });
        });
        this.#dialog.addEventListener('keydown', (e) => this.#onDialogKey(e));

        this.#applyUrl(parseUrl(location.href));
        try {
            this.#store.set({ info: await this.#api.info() });
        } catch (error) {
            toast(this.#dialog, `Could not reach the server: ${error.message}`, 'error');
        }
    }

    /** Opens the browser where it was last left (the trigger button calls this). */
    open() {
        this.navigate({ open: true, path: this.#lastPath });
    }

    close() {
        this.navigate({ open: false });
    }

    /**
     * Changes what is shown by changing the URL. `patch` holds URL fields (path, query, sort...).
     * Pushes a history entry unless `replace` is set (used for changes not worth a Back step).
     */
    navigate(patch, { replace = false } = {}) {
        const current = pickUrlState(this.#store.state);
        const next = patch.open === false ? { ...DEFAULT_STATE } : { ...current, ...patch, open: true };
        // "Location" only exists as a column in search results: leaving them drops that sort.
        if (!next.query && next.sort === 'location') {
            next.sort = DEFAULT_STATE.sort;
            next.desc = DEFAULT_STATE.desc;
        }
        const url = buildUrl(next);
        if (url !== location.pathname + location.search) {
            history[replace ? 'replaceState' : 'pushState'](null, '', url);
        }
        this.#applyUrl(next);
    }

    // ------------------------------------------------------------------ state changes

    #applyUrl(next) {
        clearTimeout(this.#focusUrlTimer);
        const previous = this.#store.state;
        const folderChanged = next.path !== previous.path || next.query !== previous.query;

        const patch = { ...next };
        if (folderChanged || !previous.open) {
            // A deep link may name a focused item: select it once the folder has loaded.
            patch.selected = next.focus ? new Set([next.focus]) : new Set();
            patch.anchor = next.focus;
        } else if (next.focus !== previous.focus) {
            patch.selected = next.focus ? new Set([next.focus]) : previous.selected;
            patch.anchor = next.focus || previous.anchor;
        }
        this.#store.set(patch);

        if (next.open && !this.#dialog.open) {
            this.#dialog.showModal();
            this.list.focus();
        } else if (!next.open && this.#dialog.open) {
            this.#dialog.close();
        }

        if (next.open) {
            this.#lastPath = next.path;
            if (folderChanged || !previous.open || previous.status === 'idle') this.#load();
        } else {
            this.#loadController?.abort();
            this.#sizesController?.abort();
        }
    }

    /** Loads the folder listing or the search results for the current URL. Cancels any load in flight. */
    async #load({ focus } = {}) {
        this.#loadController?.abort();
        this.#sizesController?.abort();
        const controller = new AbortController();
        this.#loadController = controller;

        const { path, query } = this.#store.state;
        this.#store.set({ status: 'loading', error: '' });
        try {
            const view = query
                ? { mode: 'search', ...(await this.#api.search(path, query, controller.signal)) }
                : { mode: 'list', ...(await this.#api.list(path, controller.signal)) };
            view.entries = view.entries ?? view.results;

            const state = this.#store.state;
            const order = view.entries.map((e) => e.path);
            let selection = retain({ selected: state.selected, anchor: state.anchor, focus: state.focus }, order);
            if (focus && order.includes(focus)) selection = select(selection, order, focus);
            this.#store.set({
                status: 'ready', view, ...selection,
                sizes: query ? null : { path, pending: true, children: this.#store.state.sizes?.path === path ? this.#store.state.sizes.children : new Map() },
            });
            this.#writeFocusToUrl(); // the focused item may be gone (deleted, renamed) or new
            if (!query) this.#loadSizes(path);
        } catch (error) {
            if (isAbort(error)) return;
            this.#store.set({ status: 'error', error: error.message, view: null, sizes: null });
            toast(this.#dialog, error.message, 'error');
        }
    }

    /** Folder sizes come second: the listing shows at once and sizes fill in when the scan is done. */
    async #loadSizes(path) {
        const controller = new AbortController();
        this.#sizesController = controller;
        try {
            const sizes = await this.#api.sizes(path, controller.signal);
            this.#store.set({
                sizes: { path, pending: false, total: sizes.total, partial: sizes.partial, children: new Map(Object.entries(sizes.children)) },
            });
        } catch (error) {
            if (!isAbort(error)) this.#store.set({ sizes: { path, pending: false, children: new Map() } });
        }
    }

    #setSelection(selection) {
        this.#store.set(selection);
        // The focused item is in the URL (so a shared link highlights it), but arrow keys move it
        // many times a second: write it once things settle, as a replace rather than a history step.
        clearTimeout(this.#focusUrlTimer);
        this.#focusUrlTimer = setTimeout(() => this.#writeFocusToUrl(), FOCUS_URL_DELAY_MS);
    }

    #writeFocusToUrl() {
        const url = buildUrl(pickUrlState(this.#store.state));
        if (url !== location.pathname + location.search) history.replaceState(null, '', url);
    }

    #select(path, modifiers) {
        const state = this.#store.state;
        this.#setSelection(select(state, this.#order(), path, modifiers));
        this.list.focus();
    }

    #sortBy(key) {
        const { sort, desc } = this.#store.state;
        this.navigate({ sort: key, desc: key === sort ? !desc : false }, { replace: true });
    }

    #activate(entry) {
        if (isUnreachableLink(entry)) {
            toast(this.#dialog, linkNote(entry));
            return;
        }
        if (entry.isDirectory) this.navigate({ path: entry.path, query: '', focus: '' });
        else this.navigate({ focus: entry.path, preview: true }, { replace: true });
    }

    // ------------------------------------------------------------------ rendering

    /** Rows in display order. Memoized: re-sorting only happens when data, sort or sizes change. */
    #rows(state = this.#store.state) {
        const entries = state.view?.entries ?? [];
        const sizes = state.sizes?.children ?? null;
        const cache = this.#rowsCache;
        if (cache.entries !== entries || cache.sort !== state.sort || cache.desc !== state.desc || cache.sizes !== (state.sort === 'size' ? sizes : null)) {
            cache.entries = entries;
            cache.sort = state.sort;
            cache.desc = state.desc;
            cache.sizes = state.sort === 'size' ? sizes : null;
            cache.rows = sortEntries(entries, state.sort, state.desc, sizes);
            cache.order = cache.rows.map((e) => e.path);
        }
        return cache.rows;
    }

    #order() {
        this.#rows();
        return this.#rowsCache.order;
    }

    #render(state, previous) {
        const rows = this.#rows(state);
        const focused = rows.find((e) => e.path === state.focus) ?? null;
        const readOnly = !!state.info?.readOnly;

        this.toolbar.update(state);
        if (state.info !== previous.info) this.#renderTitleChips(state.info);
        this.list.update({
            rows,
            selected: state.selected,
            focus: state.focus,
            sort: state.sort,
            desc: state.desc,
            search: state.view?.mode === 'search',
            folderSizes: state.sizes?.children ?? null,
            sizesPending: !!state.sizes?.pending,
            sizesPartial: !!state.sizes?.partial,
            cut: state.clipboard?.mode === 'cut' ? new Set(state.clipboard.paths) : new Set(),
            loading: state.status === 'loading',
            readOnly,
            // Bars show each item's share of the view: of the recursive total once known, of the files in a search.
            sizeTotal: state.view?.mode === 'search' ? state.view.totals.fileBytes : state.sizes?.total?.bytes ?? null,
            dropLabel: state.path ? `/${state.path}` : state.info?.homeName ?? 'Home',
            empty: this.#emptyState(state),
        });
        this.list.el.classList.toggle('loading', state.status === 'loading');
        this.status.update(state, rows);
        this.preview.update(state, focused);

        if (state.focus && (state.focus !== previous.focus || state.view !== previous.view)) {
            this.list.reveal(state.focus);
        }
        if (state.path !== previous.path || state.query !== previous.query || state.info !== previous.info) {
            const where = state.path ? `/${state.path}` : state.info?.homeName ?? 'Home';
            document.title = state.open ? `${state.query ? `“${state.query}” in ` : ''}${where} · File Browser` : 'MapLarge File Browser';
        }
    }

    /** What an empty list says, and what it offers to do next. */
    #emptyState(state) {
        const actions = this.#actions();
        const writable = !state.info?.readOnly;
        if (state.status === 'error') {
            return {
                icon: 'alert', tone: 'red', title: 'Couldn’t open this folder', text: state.error,
                actions: [{ label: 'Try again', icon: 'refresh', onClick: actions.refresh }, state.path && { label: 'Go home', icon: 'home', onClick: () => actions.openFolder('') }].filter(Boolean),
            };
        }
        if (state.query) {
            return {
                icon: 'search', tone: 'violet', title: 'No matches',
                text: `Nothing named like “${state.query}” in ${state.path ? `/${state.path}` : 'the home folder'} or below. Try fewer words, or a wildcard such as *.pdf.`,
                actions: [{ label: 'Clear search', icon: 'close', onClick: () => actions.search('') }],
            };
        }
        return {
            icon: 'folder', tone: 'amber', title: 'This folder is empty',
            text: writable ? 'Drop files or folders here, or upload them from your computer.' : 'There is nothing here yet.',
            actions: writable ? [
                { label: 'Upload files', icon: 'upload', onClick: () => this.toolbar.pickFiles() },
                { label: 'New folder', icon: 'folderPlus', onClick: actions.newFolder },
            ] : [],
        };
    }

    #renderTitleChips(info) {
        replaceChildren(this.titleChips,
            info && h('span', { class: 'chip home', 'data-tip': 'The server’s home directory: nothing outside it can be reached' }, icon('home'), info.homeName),
            info?.readOnly && h('span', { class: 'chip warn', 'data-tip': 'The server is in read-only mode: browsing and downloads only' }, icon('lock'), 'Read-only'));
    }

    /** The right-click menu: for an item (with the selection), or for the folder itself (empty space). */
    #openContextMenu(entry, x, y) {
        const state = this.#store.state;
        const actions = this.#actions();
        const writable = !state.info?.readOnly;
        const count = state.selected.size;

        if (!entry) {
            if (state.query) return;
            this.menu.open([
                { label: 'New folder', icon: 'folderPlus', shortcut: '⇧N', disabled: !writable, onSelect: actions.newFolder },
                { label: 'Upload files…', icon: 'upload', disabled: !writable, onSelect: () => this.toolbar.pickFiles() },
                { label: 'Upload a folder…', icon: 'uploadFolder', disabled: !writable, onSelect: () => this.toolbar.pickFolder() },
                { label: state.clipboard ? `Paste ${plural(state.clipboard.paths.length, 'item')}` : 'Paste', icon: 'paste', shortcut: `${MOD}V`, disabled: !writable || !state.clipboard, onSelect: actions.paste },
                'separator',
                { label: 'Copy link to this folder', icon: 'link', onSelect: () => actions.copyLink('') },
                { label: 'Refresh', icon: 'refresh', shortcut: 'R', onSelect: actions.refresh },
            ], x, y);
            return;
        }

        const many = count > 1;
        this.menu.open([
            entry.isDirectory
                ? { label: 'Open', icon: 'open', shortcut: '↵', onSelect: () => this.#activate(entry) }
                : { label: 'Preview', icon: 'preview', shortcut: 'Space', onSelect: () => this.#activate(entry) },
            { label: many ? `Download ${count} items (.zip)` : entry.isDirectory ? 'Download as .zip' : 'Download', icon: 'download', onSelect: actions.download },
            !many && { label: 'Copy link', icon: 'link', onSelect: () => actions.copyLink(entry.path) },
            'separator',
            { label: 'Cut', icon: 'cut', shortcut: `${MOD}X`, disabled: !writable, onSelect: actions.cut },
            { label: 'Copy', icon: 'copy', shortcut: `${MOD}C`, disabled: !writable, onSelect: actions.copy },
            entry.isDirectory && !many && state.clipboard && { label: `Paste into “${entry.name}”`, icon: 'paste', disabled: !writable, onSelect: () => actions.paste(entry.path) },
            { label: 'Rename…', icon: 'rename', shortcut: 'F2', disabled: !writable || many, onSelect: actions.rename },
            'separator',
            { label: many ? `Delete ${count} items…` : 'Delete…', icon: 'trash', shortcut: 'Del', danger: true, disabled: !writable, onSelect: actions.remove },
        ], x, y);
    }

    // ------------------------------------------------------------------ keyboard

    #onListKey(e) {
        const state = this.#store.state;
        const order = this.#order();
        const ctrl = e.ctrlKey || e.metaKey;
        const modifiers = { range: e.shiftKey, toggle: ctrl };
        const actions = this.#actions();
        const move = (delta) => this.#setSelection(moveFocus(state, order, delta, modifiers));
        const focused = () => this.#rows().find((r) => r.path === state.focus);

        const handled = {
            ArrowDown: () => move(1),
            ArrowUp: () => (e.altKey ? actions.up() : move(-1)),
            PageDown: () => move(this.list.pageSize),
            PageUp: () => move(-this.list.pageSize),
            Home: () => move(-order.length),
            End: () => move(order.length),
            Enter: () => focused() && this.#activate(focused()),
            Backspace: () => (ctrl ? actions.remove() : actions.up()),
            Delete: () => actions.remove(),
            F2: () => actions.rename(),
            ' ': () => actions.togglePreview(),
            ContextMenu: () => this.#menuAtFocus(),
            F10: () => e.shiftKey && this.#menuAtFocus(),
        }[e.key];

        const shortcut = ctrl && {
            a: () => this.#setSelection(selectAll(order)),
            c: () => actions.copy(),
            x: () => actions.cut(),
            v: () => actions.paste(),
        }[e.key.toLowerCase()];

        const action = shortcut || handled;
        if (action) {
            e.preventDefault();
            action();
        }
    }

    #menuAtFocus() {
        const entry = this.#rows().find((r) => r.path === this.#store.state.focus) ?? null;
        const rect = entry ? this.list.rowRect(entry.path) : this.list.viewport.getBoundingClientRect();
        this.#openContextMenu(entry, rect.left + 48, rect.top + (entry ? rect.height : 24));
    }

    #onDialogKey(e) {
        // Keys pressed in a confirm or rename prompt belong to that prompt, not to the browser behind it.
        if (isTyping(e) || e.defaultPrevented || e.target.closest?.('.fb-modal')) return;
        const ctrl = e.ctrlKey || e.metaKey;
        if (e.key === '/' || (ctrl && e.key.toLowerCase() === 'f')) {
            e.preventDefault();
            this.toolbar.focusSearch();
        } else if (e.key.toLowerCase() === 'n' && e.shiftKey && !ctrl) {
            e.preventDefault();
            this.#actions().newFolder();
        } else if (e.key.toLowerCase() === 'r' && !ctrl && !e.shiftKey) {
            e.preventDefault();
            this.#actions().refresh();
        }
    }

    // ------------------------------------------------------------------ actions

    /** Everything the toolbar, preview and keyboard can ask for. */
    #actions() {
        const api = this.#api;
        const state = () => this.#store.state;
        const selectedPaths = () => this.#order().filter((p) => state().selected.has(p));
        const host = this.#dialog;

        return {
            up: () => {
                const { path, query } = state();
                if (query) this.navigate({ query: '', focus: '' });
                else if (path) this.navigate({ path: parentOf(path), focus: path });
            },
            openFolder: (path) => this.navigate({ path, query: '', focus: '' }),
            search: (text) => {
                const query = text.trim();
                if (query === state().query) return;
                // Starting a search adds a history step; refining it replaces that step.
                this.navigate({ query, focus: '' }, { replace: !!state().query && !!query });
            },
            focusList: () => this.list.focus(),
            refresh: () => this.#load(),
            togglePreview: () => this.navigate({ preview: !state().preview }, { replace: true }),

            newFolder: async () => {
                if (state().info?.readOnly || state().query) return;
                const created = await askText(host, {
                    title: 'New folder', text: `Inside ${state().path ? `/${state().path}` : state().info?.homeName ?? 'Home'}`,
                    label: 'Folder name', value: 'New folder', confirmText: 'Create folder', iconName: 'folderPlus', tone: 'amber',
                    onSubmit: (name) => api.createFolder(state().path, name), // a taken or invalid name is shown in the dialog
                });
                if (created) await this.#run(() => this.#load({ focus: created.path }));
            },

            rename: async () => {
                const [path] = selectedPaths();
                const entry = this.#rows().find((e) => e.path === path);
                if (!entry || selectedPaths().length !== 1 || state().info?.readOnly) return;
                const renamed = await askText(host, {
                    title: `Rename ${entry.isDirectory ? 'folder' : 'file'}`, label: 'New name', value: entry.name, confirmText: 'Rename', selectStem: !entry.isDirectory,
                    onSubmit: (name) => (name === entry.name ? entry : api.rename(entry.path, name)),
                });
                if (renamed && renamed !== entry) await this.#run(() => this.#load({ focus: renamed.path }));
            },

            remove: async () => {
                const paths = selectedPaths();
                if (paths.length === 0 || state().info?.readOnly) return;
                const what = paths.length === 1 ? `“${paths[0].split('/').pop()}”` : plural(paths.length, 'item');
                const ok = await confirmAction(host, {
                    title: `Delete ${what}?`,
                    message: this.#rows().some((e) => e.isDirectory && paths.includes(e.path))
                        ? 'Folders are deleted with everything inside them. This cannot be undone.'
                        : 'This removes it from the server for good. This cannot be undone.',
                    confirmText: 'Delete', danger: true,
                });
                if (!ok) return;
                await this.#run(async () => {
                    // Keep the place: focus the row after the deleted ones (or before, at the end of the list).
                    const rows = this.#rows();
                    const gone = new Set(paths);
                    const first = rows.findIndex((e) => gone.has(e.path));
                    const next = rows.slice(first + 1).find((e) => !gone.has(e.path)) ?? rows.slice(0, Math.max(first, 0)).reverse().find((e) => !gone.has(e.path));
                    this.#report(await api.delete(paths), 'Deleted');
                    await this.#load({ focus: next?.path });
                    this.list.focus(); // the arrow keys carry on from there
                });
            },

            cut: () => this.#toClipboard('cut', selectedPaths()),
            copy: () => this.#toClipboard('copy', selectedPaths()),
            paste: async (into) => {
                const { clipboard } = state();
                const path = typeof into === 'string' ? into : state().path;
                if (!clipboard || (state().query && typeof into !== 'string')) return;
                // Cutting and pasting into the same folder changes nothing: say so, and keep the clipboard.
                const sources = clipboard.mode === 'cut' ? clipboard.paths.filter((p) => parentOf(p) !== path) : clipboard.paths;
                if (sources.length === 0) {
                    toast(this.#dialog, clipboard.paths.length === 1 ? 'That item is already in this folder.' : 'Those items are already in this folder.');
                    return;
                }
                await this.#run(async () => {
                    const result = clipboard.mode === 'cut' ? await api.move(sources, path) : await api.copy(sources, path);
                    this.#report(result, clipboard.mode === 'cut' ? 'Moved' : 'Copied');
                    if (clipboard.mode === 'cut') this.#setClipboard(null);
                    await this.#load({ focus: result.succeeded[0]?.path });
                });
            },
            moveInto: async (paths, destination, copy) => {
                await this.#run(async () => {
                    this.#report(copy ? await api.copy(paths, destination) : await api.move(paths, destination), copy ? 'Copied' : 'Moved');
                    await this.#load();
                });
            },

            download: () => {
                const paths = selectedPaths();
                if (paths.length === 0) return;
                // The browser's own download keeps the page and shows its own progress.
                api.startDownload(paths, { onError: (message) => toast(this.#dialog, message, 'error') });
            },
            downloadPath: (path) => api.startDownload([path], { onError: (message) => toast(this.#dialog, message, 'error') }),

            upload: (files, destination) => this.#upload(files, destination ?? state().path),

            /** Copies a link that reopens exactly this view, with `path` focused (and previewed if it is a file). */
            copyLink: async (path) => {
                const entry = this.#rows().find((e) => e.path === path);
                const target = path === '' || entry?.isDirectory
                    ? { ...pickUrlState(state()), path: path || state().path, query: '', focus: '', preview: false }
                    : { ...pickUrlState(state()), focus: path, preview: true };
                const url = new URL(buildUrl({ ...target, open: true }), location.origin).href;
                try {
                    await navigator.clipboard.writeText(url);
                    toast(host, 'Link copied: it opens exactly this view.', 'success');
                } catch {
                    await askText(host, { title: 'Copy this link', label: 'Link', value: url, confirmText: 'Done', iconName: 'link', emptyMessage: null });
                }
            },
        };
    }

    #toClipboard(mode, paths) {
        if (paths.length === 0 || this.#store.state.info?.readOnly) return;
        this.#setClipboard({ mode, paths });
        toast(this.#dialog, `${plural(paths.length, 'item')} ${mode === 'cut' ? 'cut' : 'copied'}: open a folder and paste (${MOD}V).`);
    }

    /** The clipboard survives a reload (sessionStorage), so you can cut, follow a bookmark and paste. */
    #setClipboard(clipboard) {
        this.#store.set({ clipboard });
        if (clipboard) sessionStorage.setItem(CLIPBOARD_KEY, JSON.stringify(clipboard));
        else sessionStorage.removeItem(CLIPBOARD_KEY);
    }

    async #dropFiles(dataTransfer, folder) {
        const destination = folder ?? this.#store.state.path;
        try {
            const files = await collectDroppedFiles(dataTransfer);
            const outcome = files.length ? await this.#upload(files, destination) : 'done';
            // After a cancel, don't go on creating folders the user just stopped.
            if (outcome !== 'cancelled' && files.emptyFolders?.length) await this.#createEmptyFolders(files.emptyFolders, destination);
        } catch (error) {
            toast(this.#dialog, `Could not read the dropped items: ${error.message}`, 'error');
        }
    }

    /** Recreates dropped folders that had nothing in them (and so no file to carry their path). */
    async #createEmptyFolders(relativePaths, destination) {
        if (this.#store.state.info?.readOnly) return;
        await this.#run(async () => {
            for (const relative of relativePaths) {
                let parent = destination;
                for (const name of relative.split('/')) {
                    try {
                        await this.#api.createFolder(parent, name);
                    } catch (error) {
                        if (!(error instanceof ApiError && error.status === 409)) throw error; // already there: fine
                    }
                    parent = parent ? `${parent}/${name}` : name;
                }
            }
            const { path, query } = this.#store.state;
            if (!query && (destination === path || parentOf(destination) === path)) await this.#load();
        });
    }

    async #upload(files, destination) {
        const info = this.#store.state.info;
        if (info?.readOnly) return 'failed';
        const total = files.reduce((sum, f) => sum + f.file.size, 0);
        if (info && total > info.maxUploadBytes) {
            // Rounded figures can look equal ("2.9 MB" and "2.9 MB"): then give exact byte counts.
            const [have, limit] = formatBytes(total) === formatBytes(info.maxUploadBytes)
                ? [`${formatCount(total)} bytes`, `${formatCount(info.maxUploadBytes)} bytes`]
                : [formatBytes(total), formatBytes(info.maxUploadBytes)];
            toast(this.#dialog, `That is ${have}; the server accepts up to ${limit} per upload.`, 'error');
            return 'failed';
        }

        const { promise, abort } = this.#api.upload(destination, files, { onProgress: (loaded, size) => line.progress(loaded, size) });
        const line = this.uploads.add(files, destination ? `/${destination}` : info?.homeName ?? 'Home', abort);
        try {
            const result = await promise;
            if (result.succeeded.length === 0 && result.failed.length > 0) {
                line.failed(result.failed.length === 1 ? result.failed[0].error : `None of the ${result.failed.length} files could be saved.`);
            } else {
                line.done(`${plural(result.succeeded.length, 'file')} uploaded${result.failed.length ? `, ${result.failed.length} failed` : ''}`, { partial: result.failed.length > 0 });
            }
            this.#report(result, 'Uploaded', { quietSuccess: true });
            const { path, query } = this.#store.state;
            if (!query && (destination === path || parentOf(destination) === path)) {
                await this.#load({ focus: destination === path ? result.succeeded[0]?.path : destination });
            }
            return result.succeeded.length ? 'done' : 'failed';
        } catch (error) {
            if (!isAbort(error)) {
                line.failed(error.message);
                return 'failed';
            }
            line.cancelled(); // the server saves an upload whole or not at all, so nothing arrived
            return 'cancelled';
        }
    }

    /** Runs an action, turning failures into an error toast. */
    async #run(action) {
        try {
            await action();
        } catch (error) {
            if (isAbort(error)) return;
            toast(this.#dialog, error instanceof ApiError ? error.message : `Something went wrong: ${error.message}`, 'error');
            if (error instanceof ApiError && error.status === 404) await this.#load(); // stale view: refresh it
        }
    }

    /** Summarizes a BatchResult: one success toast, and the reason for each failure. */
    #report(result, verb, { quietSuccess = false } = {}) {
        if (result.succeeded.length && !quietSuccess) toast(this.#dialog, `${verb} ${plural(result.succeeded.length, 'item')}.`, 'success');
        for (const failure of result.failed.slice(0, 3)) {
            // Most server messages already name the item; only add the path when this one does not.
            toast(this.#dialog, failure.error.includes(failure.path) ? failure.error : `${failure.path}: ${failure.error}`, 'error');
        }
        if (result.failed.length > 3) toast(this.#dialog, `…and ${result.failed.length - 3} more failed.`, 'error');
    }
}

function readClipboard() {
    try {
        return JSON.parse(sessionStorage.getItem(CLIPBOARD_KEY)) ?? null;
    } catch {
        return null;
    }
}
