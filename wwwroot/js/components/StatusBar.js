import { h, setText } from '../core/dom.js';
import { formatBytes, formatCount, plural } from '../core/format.js';

/**
 * Counts and sizes for the current view (the "show file and folder counts and sizes" requirement):
 *   folder view  - "4 folders · 12 files · 3.1 MB in files · 1.2 GB in total"
 *   search view  - "57 matches (35 files, 22 folders) · 12 MB · scanned 18,204 entries in 41 ms"
 * and on the right, the size of the selection.
 */
export class StatusBar {
    constructor() {
        this.summary = h('span', { class: 'fb-status-summary' });
        this.selection = h('span', { class: 'fb-status-selection' });
        this.el = h('footer', { class: 'fb-status', role: 'status', 'aria-live': 'polite' }, this.summary, this.selection);
    }

    update(state, rows) {
        setText(this.summary, this.#summary(state));
        setText(this.selection, this.#selection(state, rows));
    }

    #summary(state) {
        if (state.status === 'error') return 'Could not load this folder.';
        const view = state.view;
        if (!view) return state.status === 'loading' ? 'Loading…' : '';
        const { folderCount, fileCount, fileBytes } = view.totals;

        if (view.mode === 'search') {
            const parts = [
                `${plural(folderCount + fileCount, 'match', 'matches')} (${plural(fileCount, 'file')}, ${plural(folderCount, 'folder')})`,
                `${formatBytes(fileBytes)} in files`,
                `scanned ${formatCount(view.scanned)} entries in ${formatCount(view.elapsedMs)} ms`,
            ];
            if (view.truncated) parts.push(`showing the first ${formatCount(folderCount + fileCount)}: refine the search to see more`);
            return parts.join(' · ');
        }

        const parts = [plural(folderCount, 'folder'), plural(fileCount, 'file'), `${formatBytes(fileBytes)} in files`];
        const sizes = state.sizes;
        if (sizes?.pending) parts.push('calculating total…');
        else if (sizes?.total) {
            const total = sizes.total;
            parts.push(`${sizes.partial ? 'at least ' : ''}${formatBytes(total.bytes)} in total (${plural(total.files, 'file')}, ${plural(total.folders, 'folder')} including subfolders)`);
        }
        return parts.join(' · ');
    }

    #selection(state, rows) {
        const count = state.selected.size;
        if (count === 0) return '';
        let bytes = 0;
        let unknown = false;
        for (const entry of rows) {
            if (!state.selected.has(entry.path)) continue;
            if (!entry.isDirectory) bytes += entry.size;
            else {
                const size = state.sizes?.children?.get(entry.name);
                if (size) bytes += size.bytes;
                else unknown = true;
            }
        }
        return `${plural(count, 'item')} selected · ${unknown ? '≥ ' : ''}${formatBytes(bytes)}`;
    }
}
