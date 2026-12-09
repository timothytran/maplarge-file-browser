import { h, replaceChildren } from '../core/dom.js';
import { formatBytes, formatCount, plural } from '../core/format.js';
import { icon } from '../core/icons.js';

/**
 * Counts and sizes for the current view (the "show file and folder counts and sizes" requirement),
 * each number its own chip, with the fuller explanation in a bubble:
 *   folder view  [4 folders] [12 files] [3.1 MB in files] [✓ 1.2 GB in total]
 *   search view  [57 matches] [⚡ 18,204 scanned · 41 ms] [! showing first 500]
 * and on the right, the selection: [3 selected · 4.1 MB ✕].
 */
export class StatusBar {
    #summaryKey = '';
    #selectionKey = '';

    constructor({ onClearSelection }) {
        this.onClearSelection = onClearSelection;
        this.summary = h('div', { class: 'fb-status-summary', role: 'status', 'aria-live': 'polite' });
        this.selection = h('div', { class: 'fb-status-selection' });
        this.el = h('footer', { class: 'fb-status' }, this.summary, this.selection);
    }

    update(state, rows) {
        const summary = this.#summary(state);
        const summaryKey = JSON.stringify(summary);
        if (summaryKey !== this.#summaryKey) {
            this.#summaryKey = summaryKey;
            replaceChildren(this.summary, summary.map(chip));
        }

        const selection = this.#selection(state, rows);
        const selectionKey = JSON.stringify(selection);
        if (selectionKey !== this.#selectionKey) {
            this.#selectionKey = selectionKey;
            replaceChildren(this.selection, selection && h('span', { class: 'chip accent' },
                icon('check'), selection.text,
                h('button', { type: 'button', 'aria-label': 'Clear selection', 'data-tip': 'Clear selection', 'data-tip-align': 'end', 'data-tip-pos': 'above', onclick: this.onClearSelection }, icon('close'))));
        }
    }

    /** A list of chip descriptions: { icon, text, tip?, tone?, spin? }. */
    #summary(state) {
        if (state.status === 'error') return [{ icon: 'alert', text: 'Could not load', tone: 'warn' }];
        const view = state.view;
        if (!view) return state.status === 'loading' ? [{ icon: 'spinner', text: 'Loading…', spin: true }] : [];
        const { folderCount, fileCount, fileBytes } = view.totals;

        if (view.mode === 'search') {
            const chips = [
                { icon: 'search', text: plural(folderCount + fileCount, 'match', 'matches'), tip: `${plural(fileCount, 'file')} and ${plural(folderCount, 'folder')}, ${formatBytes(fileBytes)} in files` },
                { icon: 'bolt', text: `${formatCount(view.scanned)} scanned · ${formatCount(view.elapsedMs)} ms`, tip: 'Entries the server looked at for this search, and how long it took' },
            ];
            if (view.truncated) chips.push({ icon: 'alert', text: `First ${formatCount(folderCount + fileCount)} shown`, tone: 'warn', tip: 'There are more matches: add words to narrow the search' });
            return chips;
        }

        const chips = [
            { icon: 'folder', text: plural(folderCount, 'folder') },
            { icon: 'file', text: plural(fileCount, 'file') },
            { icon: 'layers', text: `${formatBytes(fileBytes)} in files`, tip: 'Size of the files directly in this folder', phoneHide: !!state.sizes?.total },
        ];
        const sizes = state.sizes;
        if (sizes?.pending) chips.push({ icon: 'spinner', text: 'Calculating total…', spin: true, tip: 'Adding up everything in the subfolders' });
        else if (sizes?.total) {
            const total = sizes.total;
            chips.push({
                icon: sizes.partial ? 'alert' : 'check',
                text: `${sizes.partial ? 'At least ' : ''}${formatBytes(total.bytes)} in total`,
                tone: sizes.partial ? 'warn' : 'ok',
                tip: `${plural(total.files, 'file')} in ${plural(total.folders, 'folder')}, including every subfolder${sizes.partial ? ' (the scan took too long and stopped early)' : ''}`,
            });
        }
        return chips;
    }

    #selection(state, rows) {
        const count = state.selected.size;
        if (count === 0) return null;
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
        return { text: `${formatCount(count)} selected · ${unknown ? '≥ ' : ''}${formatBytes(bytes)}` };
    }
}

function chip({ icon: iconName, text, tip, tone, spin, phoneHide }) {
    return h('span', { class: `chip ${tone ?? ''} ${phoneHide ? 'hide-phone' : ''}`.trim(), 'data-tip': tip, 'data-tip-pos': 'above', 'data-tip-align': 'start', tabindex: tip ? '0' : false },
        icon(iconName, spin ? 'spin' : ''), text);
}
