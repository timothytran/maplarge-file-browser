// The URL is the source of truth for what the browser shows, so any view can be bookmarked,
// shared, reloaded or reached with Back/Forward:
//
//   /                                         dialog closed
//   /browse/                                  home folder
//   /browse/docs/2024?q=report&sort=size&desc=1&focus=docs/2024/a.pdf&preview=1
//
// Folder segments are in the path (readable), the rest are query parameters, and parameters
// that hold their default value are left out so URLs stay short. Pure functions, unit tested.

export const BASE = '/browse';
export const SORT_KEYS = ['name', 'size', 'modified', 'type', 'location'];

export const DEFAULT_STATE = Object.freeze({
    open: false,
    path: '',
    query: '',
    sort: 'name',
    desc: false,
    focus: '',
    preview: false,
});

/** Reads the view state from a URL (a string, URL or Location). Unknown or bad values fall back to defaults. */
export function parseUrl(url) {
    const u = new URL(url, 'http://local');
    const pathname = u.pathname;
    if (pathname !== BASE && !pathname.startsWith(`${BASE}/`)) {
        return { ...DEFAULT_STATE };
    }

    const path = pathname
        .slice(BASE.length)
        .split('/')
        .map(safeDecode)
        .flatMap((s) => s.split('/')) // an encoded slash (%2F) must not smuggle in a ".." segment
        .filter((s) => s && s !== '.' && s !== '..')
        .join('/');

    const p = u.searchParams;
    const sort = SORT_KEYS.includes(p.get('sort')) ? p.get('sort') : DEFAULT_STATE.sort;
    return {
        open: true,
        path,
        query: (p.get('q') ?? '').trim(),
        sort,
        desc: p.get('desc') === '1',
        focus: p.get('focus') ?? '',
        preview: p.get('preview') === '1',
    };
}

/** Writes the view state as a URL path + query (no origin). Inverse of parseUrl. */
export function buildUrl(state) {
    if (!state.open) return '/';

    const segments = (state.path ?? '').split('/').filter(Boolean).map(encodeURIComponent);
    const params = new URLSearchParams();
    if (state.query) params.set('q', state.query);
    if (state.sort && state.sort !== DEFAULT_STATE.sort) params.set('sort', state.sort);
    if (state.desc) params.set('desc', '1');
    if (state.focus) params.set('focus', state.focus);
    if (state.preview) params.set('preview', '1');

    const search = params.toString();
    return `${BASE}/${segments.join('/')}${search ? `?${search}` : ''}`;
}

/** Just the URL-backed fields of a larger state object. */
export function pickUrlState(state) {
    const picked = {};
    for (const key of Object.keys(DEFAULT_STATE)) picked[key] = state[key];
    return picked;
}

function safeDecode(segment) {
    try {
        return decodeURIComponent(segment);
    } catch {
        return segment; // a malformed escape: show it literally rather than fail
    }
}
