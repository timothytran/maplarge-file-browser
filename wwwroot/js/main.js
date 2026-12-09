import { FileApi } from './core/api.js';
import { h, replaceChildren } from './core/dom.js';
import { formatBytes, plural } from './core/format.js';
import { icon, kindStyle } from './core/icons.js';
import { FileBrowser } from './components/FileBrowser.js';

// Entry point: one FileBrowser in the page's <dialog>, opened by the trigger button, by the live
// card, or directly by a deep link (/browse/...).
const api = new FileApi('/api');
const browser = new FileBrowser({ dialog: document.getElementById('file-browser'), api });

document.getElementById('open-browser').addEventListener('click', () => browser.open());
document.getElementById('live-card').addEventListener('click', (e) => {
    e.preventDefault(); // a real link (works in a new tab), opened in place without a reload
    browser.navigate({ path: '' });
});
browser.start();

// Static markup asks for icons with data-icon; Ctrl becomes ⌘ on a Mac.
for (const el of document.querySelectorAll('[data-icon]')) el.prepend(icon(el.dataset.icon));
if (/Mac|iPhone|iPad/.test(navigator.platform)) {
    for (const kbd of document.querySelectorAll('kbd.mod')) kbd.textContent = '⌘';
}

renderLiveCard();

/** The hero card shows the real home folder: its biggest items and the totals. */
async function renderLiveCard() {
    const rows = document.getElementById('live-rows');
    const foot = document.getElementById('live-foot');
    const state = document.getElementById('live-state');
    try {
        const [info, listing, sizes] = await Promise.all([api.info(), api.list(''), api.sizes('')]);
        document.getElementById('live-name').textContent = info.homeName;

        const sizeOf = (e) => (e.isDirectory ? sizes.children[e.name]?.bytes ?? 0 : e.size);
        const total = Math.max(1, sizes.total.bytes);
        const top = [...listing.entries].sort((a, b) => sizeOf(b) - sizeOf(a)).slice(0, 4);

        replaceChildren(rows, top.map((entry) => {
            const { name, tone } = kindStyle(entry);
            const share = Math.round((sizeOf(entry) / total) * 1000) / 10;
            return h('div', { class: 'live-row' },
                h('span', { class: `badge-icon tone-${tone}` }, icon(name)),
                h('span', { class: 'name' }, entry.name),
                h('span', { class: 'size' }, formatBytes(sizeOf(entry))),
                h('span', { class: 'bar', 'aria-hidden': 'true' }, h('span', { style: { width: `${share}%` } })));
        }));
        if (top.length === 0) replaceChildren(rows, h('p', { class: 'lede' }, 'The home folder is empty. Open it and drop some files in.'));

        replaceChildren(foot,
            h('span', { class: 'chip' }, icon('folder'), plural(sizes.total.folders, 'folder')),
            h('span', { class: 'chip' }, icon('file'), plural(sizes.total.files, 'file')),
            h('span', { class: 'chip accent' }, icon('layers'), `${formatBytes(sizes.total.bytes)} in total`),
            info.readOnly && h('span', { class: 'chip warn' }, icon('lock'), 'Read-only'));
    } catch {
        state.className = 'chip warn';
        replaceChildren(state, icon('alert'), 'Offline');
        replaceChildren(rows, h('p', { class: 'lede' }, 'The server could not be reached. Is it running?'));
    }
}
