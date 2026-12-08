import { h, setText, toggleClass } from '../core/dom.js';
import { formatBytes, formatCount, formatDate, iconOf, kindOf, parentOf } from '../core/format.js';

const ROW_HEIGHT = 32; // px, must match .fl-row in app.css
const OVERSCAN = 8;    // rows rendered above and below the visible area, so fast scrolling shows no gaps

const COLUMNS = [
    { key: 'name', label: 'Name' },
    { key: 'location', label: 'Location', searchOnly: true },
    { key: 'size', label: 'Size' },
    { key: 'modified', label: 'Modified' },
    { key: 'type', label: 'Type' },
];

export const DRAG_TYPE = 'application/x-filebrowser-paths';

/**
 * The file table, virtualized: whatever the folder holds (10 or 100,000 entries) only the rows in
 * view, plus a small margin, exist in the DOM. A fixed pool of row elements is moved with a CSS
 * transform and refilled as you scroll, and a row whose content did not change is not touched.
 *
 * The list does not own any state. It renders the `view` it is given and reports what the user
 * did through the handler callbacks; FileBrowser decides what that means.
 */
export class FileList {
    #handlers;
    #view = { rows: [], selected: new Set(), focus: '', sort: 'name', desc: false, search: false, folderSizes: null, sizesPending: false, cut: new Set() };
    #indexByPath = new Map();
    #pool = [];
    #frame = 0;
    #dragPaths = null;   // paths being dragged from this list (null for an external drag)
    #dropTarget = '';    // folder path highlighted as a drop target

    constructor(handlers) {
        this.#handlers = handlers;

        this.header = h('div', { class: 'fl-header', role: 'row' },
            COLUMNS.map((c) => h('button', {
                class: `fl-col fl-col-${c.key}`, type: 'button', role: 'columnheader', dataset: { key: c.key },
                onclick: () => handlers.onSort(c.key),
            }, c.label, h('span', { class: 'fl-sort-arrow', 'aria-hidden': 'true' }))));

        this.canvas = h('div', { class: 'fl-canvas', role: 'rowgroup' });
        this.empty = h('div', { class: 'fl-empty', hidden: true });
        this.viewport = h('div', { class: 'fl-viewport', tabindex: '0', role: 'grid', 'aria-label': 'Files and folders', 'aria-multiselectable': 'true' },
            this.canvas, this.empty);
        this.el = h('div', { class: 'file-list' }, this.header, this.viewport);

        this.viewport.addEventListener('scroll', () => this.#scheduleRender(), { passive: true });
        new ResizeObserver(() => this.#scheduleRender()).observe(this.viewport);
        this.#wirePointer();
        this.#wireDragAndDrop();
        this.viewport.addEventListener('keydown', (e) => handlers.onKeyDown(e));
    }

    /** Re-renders with new data. Cheap to call often: only changed rows are updated. */
    update(view) {
        const rowsChanged = view.rows !== this.#view.rows;
        this.#view = view;
        if (rowsChanged) {
            this.#indexByPath = new Map(view.rows.map((entry, i) => [entry.path, i]));
            this.canvas.style.height = `${view.rows.length * ROW_HEIGHT}px`;
            this.viewport.setAttribute('aria-rowcount', String(view.rows.length));
        }

        toggleClass(this.el, 'search-mode', view.search);
        for (const button of this.header.children) {
            const key = button.dataset.key;
            const active = key === view.sort;
            button.hidden = COLUMNS.find((c) => c.key === key).searchOnly && !view.search;
            button.setAttribute('aria-sort', active ? (view.desc ? 'descending' : 'ascending') : 'none');
            setText(button.lastChild, active ? (view.desc ? '▼' : '▲') : '');
        }

        this.empty.hidden = view.rows.length > 0 || view.loading;
        setText(this.empty, view.emptyText ?? '');
        this.#render();
    }

    /** Scrolls just enough to bring `path` into view. */
    reveal(path) {
        const index = this.#indexByPath.get(path);
        if (index === undefined) return;
        const top = index * ROW_HEIGHT;
        const bottom = top + ROW_HEIGHT;
        const { scrollTop, clientHeight } = this.viewport;
        if (top < scrollTop) this.viewport.scrollTop = top;
        else if (bottom > scrollTop + clientHeight) this.viewport.scrollTop = bottom - clientHeight;
    }

    /** How many rows fit in the viewport: the step for Page Up / Page Down. */
    get pageSize() {
        return Math.max(1, Math.floor(this.viewport.clientHeight / ROW_HEIGHT) - 1);
    }

    focus() {
        this.viewport.focus({ preventScroll: true });
    }

    // --------------------------------------------------------------- rendering

    #scheduleRender() {
        if (this.#frame) return;
        this.#frame = requestAnimationFrame(() => {
            this.#frame = 0;
            this.#render();
        });
    }

    #render() {
        const { rows } = this.#view;
        const { scrollTop } = this.viewport;
        const height = this.viewport.clientHeight || 600;
        const first = Math.max(0, Math.floor(scrollTop / ROW_HEIGHT) - OVERSCAN);
        const last = Math.min(rows.length, Math.ceil((scrollTop + height) / ROW_HEIGHT) + OVERSCAN);

        while (this.#pool.length < last - first) {
            const row = this.#createRow();
            this.#pool.push(row);
            this.canvas.append(row);
        }
        for (let slot = 0; slot < this.#pool.length; slot++) {
            const row = this.#pool[slot];
            const index = first + slot;
            if (index < last) this.#fillRow(row, rows[index], index);
            else if (!row.hidden) {
                row.hidden = true;
                row._signature = '';
            }
        }
    }

    #createRow() {
        return h('div', { class: 'fl-row', role: 'row', draggable: 'true' },
            h('span', { class: 'fl-cell fl-col-name', role: 'gridcell' },
                h('span', { class: 'fl-icon', 'aria-hidden': 'true' }),
                h('span', { class: 'fl-name' })),
            h('span', { class: 'fl-cell fl-col-location', role: 'gridcell' }),
            h('span', { class: 'fl-cell fl-col-size', role: 'gridcell' }),
            h('span', { class: 'fl-cell fl-col-modified', role: 'gridcell' }),
            h('span', { class: 'fl-cell fl-col-type', role: 'gridcell' }));
    }

    #fillRow(row, entry, index) {
        const view = this.#view;
        const selected = view.selected.has(entry.path);
        const focused = view.focus === entry.path;
        const cut = view.cut.has(entry.path);
        const dropTarget = this.#dropTarget === entry.path;
        const size = this.#sizeText(entry);

        // Skip the DOM work entirely when this slot already shows exactly this.
        const signature = `${index}|${entry.path}|${entry.modified}|${size.text}|${selected}|${focused}|${cut}|${dropTarget}|${view.search}`;
        if (row._signature === signature) return;
        row._signature = signature;

        row.hidden = false;
        row.dataset.index = String(index);
        row.style.transform = `translateY(${index * ROW_HEIGHT}px)`;
        row.setAttribute('aria-rowindex', String(index + 1));
        row.setAttribute('aria-selected', String(selected));
        toggleClass(row, 'selected', selected);
        toggleClass(row, 'focused', focused);
        toggleClass(row, 'cut', cut);
        toggleClass(row, 'folder', entry.isDirectory);
        toggleClass(row, 'drop-target', dropTarget);

        const [nameCell, locationCell, sizeCell, modifiedCell, typeCell] = row.children;
        setText(nameCell.firstChild, iconOf(entry));
        setText(nameCell.lastChild, entry.name);
        nameCell.title = entry.name;
        locationCell.hidden = !view.search;
        if (view.search) {
            const location = parentOf(entry.path);
            setText(locationCell, location ? `/${location}` : '/');
            locationCell.title = location;
        }
        setText(sizeCell, size.text);
        sizeCell.title = size.title;
        setText(modifiedCell, formatDate(entry.modified));
        setText(typeCell, kindOf(entry));
    }

    #sizeText(entry) {
        if (!entry.isDirectory) return { text: formatBytes(entry.size), title: `${formatCount(entry.size)} bytes` };
        const size = this.#view.folderSizes?.get(entry.name);
        if (size) {
            const text = `${this.#view.sizesPartial ? '≥ ' : ''}${formatBytes(size.bytes)}`;
            return { text, title: `${formatCount(size.files)} files, ${formatCount(size.folders)} folders inside` };
        }
        return this.#view.sizesPending ? { text: '…', title: 'Calculating' } : { text: '', title: '' };
    }

    // --------------------------------------------------------------- input

    #entryAt(event) {
        const row = event.target.closest?.('.fl-row');
        return row ? this.#view.rows[Number(row.dataset.index)] : null;
    }

    #wirePointer() {
        this.viewport.addEventListener('click', (e) => {
            const entry = this.#entryAt(e);
            if (!entry) {
                if (!e.shiftKey && !e.ctrlKey && !e.metaKey) this.#handlers.onClearSelection();
                return;
            }
            this.#handlers.onSelect(entry.path, { toggle: e.ctrlKey || e.metaKey, range: e.shiftKey });
        });
        this.viewport.addEventListener('dblclick', (e) => {
            const entry = this.#entryAt(e);
            if (entry) this.#handlers.onActivate(entry);
        });
        this.viewport.addEventListener('contextmenu', (e) => {
            const entry = this.#entryAt(e);
            if (entry && !this.#view.selected.has(entry.path)) this.#handlers.onSelect(entry.path, {});
        });
    }

    #wireDragAndDrop() {
        const vp = this.viewport;

        vp.addEventListener('dragstart', (e) => {
            const entry = this.#entryAt(e);
            if (!entry || this.#view.readOnly) {
                e.preventDefault();
                return;
            }
            // Dragging an unselected row drags just that row, like a desktop file manager.
            const paths = this.#view.selected.has(entry.path) ? [...this.#view.selected] : [entry.path];
            if (!this.#view.selected.has(entry.path)) this.#handlers.onSelect(entry.path, {});
            this.#dragPaths = paths;
            e.dataTransfer.setData(DRAG_TYPE, JSON.stringify(paths));
            e.dataTransfer.setData('text/plain', paths.join('\n'));
            e.dataTransfer.effectAllowed = 'copyMove';
        });
        vp.addEventListener('dragend', () => {
            this.#dragPaths = null;
            this.#setDropTarget('');
        });

        vp.addEventListener('dragover', (e) => {
            const types = e.dataTransfer.types;
            const internal = types.includes(DRAG_TYPE);
            const external = types.includes('Files');
            if ((!internal && !external) || this.#view.readOnly) return;

            const folder = this.#folderTarget(e);
            if (internal && !folder) {
                this.#setDropTarget('');
                return; // dropping into the folder it already is in: nothing to do
            }
            e.preventDefault();
            e.dataTransfer.dropEffect = internal && !(e.altKey || e.ctrlKey || e.metaKey) ? 'move' : 'copy';
            this.#setDropTarget(folder?.path ?? '');
            toggleClass(this.el, 'drop-active', external && !folder);
        });
        vp.addEventListener('dragleave', (e) => {
            if (!vp.contains(e.relatedTarget)) {
                this.#setDropTarget('');
                toggleClass(this.el, 'drop-active', false);
            }
        });
        vp.addEventListener('drop', (e) => {
            e.preventDefault();
            const folder = this.#folderTarget(e);
            this.#setDropTarget('');
            toggleClass(this.el, 'drop-active', false);

            const internal = e.dataTransfer.getData(DRAG_TYPE);
            if (internal) {
                if (folder) this.#handlers.onMoveInto(JSON.parse(internal), folder.path, e.altKey || e.ctrlKey || e.metaKey);
            } else if (e.dataTransfer.types.includes('Files')) {
                this.#handlers.onDropFiles(e.dataTransfer, folder?.path ?? null);
            }
        });
    }

    /** The folder row under the pointer, unless it is one of the items being dragged (or inside one). */
    #folderTarget(event) {
        const entry = this.#entryAt(event);
        if (!entry?.isDirectory) return null;
        if (this.#dragPaths?.some((p) => entry.path === p || entry.path.startsWith(`${p}/`))) return null;
        return entry;
    }

    #setDropTarget(path) {
        if (this.#dropTarget === path) return;
        this.#dropTarget = path;
        this.#render();
    }
}
