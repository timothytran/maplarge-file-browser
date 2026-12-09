import { kindOf } from './format.js';

// A small hand-drawn stroke icon set (24×24 grid, drawn with currentColor) so the UI does not rely
// on emoji, which render differently on every OS. Built with createElementNS: no innerHTML.

const PATHS = {
    folder: 'M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z',
    file: 'M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8z M14 3v5h5',
    text: 'M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8z M14 3v5h5 M8.5 13h7 M8.5 16.5h5',
    document: 'M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8z M14 3v5h5 M8.5 12h7 M8.5 15h7 M8.5 18h4',
    image: 'M5 4h14a1 1 0 0 1 1 1v14a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1z M9 11a2 2 0 1 0 0-4 2 2 0 0 0 0 4z M20 15l-5-5-10 10',
    code: 'M9 8l-4 4 4 4 M15 8l4 4-4 4 M13 6l-2 12',
    archive: 'M4 8h16v11a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1z M3 4h18v4H3z M10 12h4',
    audio: 'M9 18V6l11-2v12 M9 18a3 3 0 1 1-6 0 3 3 0 0 1 6 0z M20 16a3 3 0 1 1-6 0 3 3 0 0 1 6 0z',
    video: 'M4 6h11a1 1 0 0 1 1 1v10a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1z M16 10l5-3v10l-5-3',
    map: 'M9 4L3 6v14l6-2 6 2 6-2V4l-6 2z M9 4v14 M15 6v14',
    up: 'M12 19V5 M5 12l7-7 7 7',
    search: 'M11 18a7 7 0 1 0 0-14 7 7 0 0 0 0 14z M20 20l-4-4',
    close: 'M6 6l12 12 M18 6L6 18',
    folderPlus: 'M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z M12 10.5v5 M9.5 13h5',
    upload: 'M12 15V4 M7.5 8.5L12 4l4.5 4.5 M4 15v4a1 1 0 0 0 1 1h14a1 1 0 0 0 1-1v-4',
    uploadFolder: 'M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z M12 16v-5.5 M9.5 13L12 10.5l2.5 2.5',
    download: 'M12 4v11 M7.5 10.5L12 15l4.5-4.5 M4 15v4a1 1 0 0 0 1 1h14a1 1 0 0 0 1-1v-4',
    cut: 'M6 9a3 3 0 1 0 0-6 3 3 0 0 0 0 6z M6 21a3 3 0 1 0 0-6 3 3 0 0 0 0 6z M8.2 7.8L20 19.5 M8.2 16.2L20 4.5',
    copy: 'M9 9h10a1 1 0 0 1 1 1v10a1 1 0 0 1-1 1H9a1 1 0 0 1-1-1V10a1 1 0 0 1 1-1z M5 15H4a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1h10a1 1 0 0 1 1 1v1',
    paste: 'M9 3h6v3H9z M8 4.5H6a1 1 0 0 0-1 1V20a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1V5.5a1 1 0 0 0-1-1h-2',
    rename: 'M4 20h4L19 9l-4-4L4 16z M13.5 6.5l4 4',
    trash: 'M4 7h16 M10 11v6 M14 11v6 M6 7l1 13h10l1-13 M9 7V4h6v3',
    preview: 'M2.5 12S6 5.5 12 5.5 21.5 12 21.5 12 18 18.5 12 18.5 2.5 12 2.5 12z M12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6z',
    refresh: 'M20 12a8 8 0 1 1-2.4-5.7 M20 4v5h-5',
    home: 'M3 11l9-7.5 9 7.5 M5.5 9.5V20h13V9.5',
    check: 'M5 12.5l4.5 4.5L19 7.5',
    alert: 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18z M12 7.5v5.5 M12 16.5v.01',
    info: 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18z M12 11v5.5 M12 7.5v.01',
    spinner: 'M12 3a9 9 0 1 0 9 9',
    link: 'M10 14a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1 1 M14 10a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1-1',
    bolt: 'M13 2.5L4.5 14H11l-1 7.5L19.5 10H13z',
    keyboard: 'M4 6h16a1 1 0 0 1 1 1v10a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1z M7 10h.01 M10.5 10h.01 M14 10h.01 M17.5 10h.01 M7.5 14h9',
    lock: 'M6 11h12v9H6z M8.5 11V8a3.5 3.5 0 0 1 7 0v3',
    open: 'M14 4h6v6 M20 4l-9 9 M18 14v5a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1h5',
    chevron: 'M9.5 6l6 6-6 6',
    layers: 'M12 3l9 5-9 5-9-5z M3 13l9 5 9-5',
    shield: 'M12 3l8 3v6c0 5-3.5 8-8 9-4.5-1-8-4-8-9V6z M8.5 12l2.5 2.5 4.5-4.5',
    sort: 'M8 5v14 M4.5 15.5L8 19l3.5-3.5 M16 19V5 M12.5 8.5L16 5l3.5 3.5',
};

const NS = 'http://www.w3.org/2000/svg';

/** An inline SVG icon. `name` is a key of PATHS; extra classes go on the <svg>. */
export function icon(name, className = '') {
    const svg = document.createElementNS(NS, 'svg');
    svg.setAttribute('viewBox', '0 0 24 24');
    svg.setAttribute('aria-hidden', 'true');
    svg.setAttribute('focusable', 'false');
    svg.setAttribute('class', `icon ${className}`.trim());
    const path = document.createElementNS(NS, 'path');
    path.setAttribute('d', PATHS[name] ?? PATHS.file);
    svg.append(path);
    return svg;
}

/** Changes which icon an existing <svg> shows (used by the recycled list rows). */
export function setIcon(svg, name) {
    const d = PATHS[name] ?? PATHS.file;
    const path = svg.firstChild;
    if (path.getAttribute('d') !== d) path.setAttribute('d', d);
}

const KIND_STYLE = {
    Folder: ['folder', 'amber'],
    Image: ['image', 'violet'],
    Text: ['text', 'slate'],
    Code: ['code', 'blue'],
    Document: ['document', 'red'],
    Archive: ['archive', 'orange'],
    Audio: ['audio', 'pink'],
    Video: ['video', 'indigo'],
    'Map data': ['map', 'green'],
    'Link (outside home)': ['link', 'slate'],
    'Broken link': ['link', 'slate'],
};

/** The icon and colour tone for a file or folder: every kind has one look everywhere. */
export function kindStyle(entry) {
    const [name, tone] = KIND_STYLE[kindOf(entry)] ?? ['file', 'slate'];
    return { name, tone };
}
