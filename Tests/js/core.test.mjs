// Unit tests for the browser's pure modules. Run with: node --test "Tests/js/*.test.mjs"
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { buildUrl, parseUrl, DEFAULT_STATE } from '../../wwwroot/js/core/urlState.js';
import { select, selectAll, moveFocus, retain } from '../../wwwroot/js/core/selection.js';
import { sortEntries } from '../../wwwroot/js/core/sorting.js';
import { formatBytes, extensionOf, kindOf, parentOf } from '../../wwwroot/js/core/format.js';

test('url: root is closed, /browse is home', () => {
    assert.deepEqual(parseUrl('/'), { ...DEFAULT_STATE });
    assert.deepEqual(parseUrl('/browse'), { ...DEFAULT_STATE, open: true });
    assert.equal(buildUrl({ ...DEFAULT_STATE }), '/');
    assert.equal(buildUrl({ ...DEFAULT_STATE, open: true }), '/browse/');
});

test('url: every field survives a round trip, defaults are omitted', () => {
    const state = { open: true, path: 'docs/2024 Q1', query: 'ext:pdf report', sort: 'size', desc: true, focus: 'docs/2024 Q1/a&b.pdf', preview: true };
    const url = buildUrl(state);
    assert.equal(url.startsWith('/browse/docs/2024%20Q1?'), true);
    assert.deepEqual(parseUrl(url), state);
    assert.equal(buildUrl({ ...DEFAULT_STATE, open: true, path: 'a' }), '/browse/a');
});

test('url: special characters in names are encoded and decoded', () => {
    const state = { ...DEFAULT_STATE, open: true, path: 'a/#hash?/100%' };
    assert.equal(parseUrl(buildUrl(state)).path, 'a/#hash?/100%');
});

test('url: hostile or malformed input falls back safely', () => {
    assert.equal(parseUrl('/browse/../../etc').open, false);      // the URL parser itself resolves dot segments
    assert.equal(parseUrl('/browse/a%2F..%2Fetc').path, 'a/etc');  // encoded slashes cannot hide a ".." 
    assert.equal(parseUrl('/browse/%E0%A4%A').path, '%E0%A4%A');
    assert.equal(parseUrl('/browse/?sort=evil').sort, 'name');
});

const order = ['a', 'b', 'c', 'd', 'e'];
const empty = { selected: new Set(), anchor: '', focus: '' };

test('selection: click, ctrl-click and shift-click', () => {
    let s = select(empty, order, 'b');
    assert.deepEqual([...s.selected], ['b']);
    s = select(s, order, 'd', { range: true });
    assert.deepEqual([...s.selected], ['b', 'c', 'd']);
    s = select(s, order, 'c', { toggle: true });
    assert.deepEqual([...s.selected], ['b', 'd']);
    assert.equal(s.anchor, 'c');
    s = select(s, order, 'e', { range: true, toggle: true });
    assert.deepEqual([...s.selected].sort(), ['b', 'c', 'd', 'e']);
});

test('selection: keyboard movement clamps at the ends', () => {
    let s = moveFocus(empty, order, 1);
    assert.equal(s.focus, 'a');
    s = moveFocus(s, order, 100);
    assert.equal(s.focus, 'e');
    s = moveFocus(s, order, -2, { range: true });
    assert.deepEqual([...s.selected], ['c', 'd', 'e']);
    assert.deepEqual([...selectAll(order).selected], order);
});

test('selection: retain drops vanished items and keeps identity when nothing changed', () => {
    const s = select(empty, order, 'c');
    assert.equal(retain(s, order), s);
    const after = retain(s, ['a', 'b']);
    assert.equal(after.selected.size, 0);
    assert.equal(after.focus, '');
});

const entries = [
    { name: 'file10.txt', path: 'file10.txt', isDirectory: false, size: 5, modified: '2024-01-02T00:00:00Z' },
    { name: 'file2.txt', path: 'file2.txt', isDirectory: false, size: 50, modified: '2024-01-01T00:00:00Z' },
    { name: 'zeta', path: 'zeta', isDirectory: true, size: null, modified: '2024-01-03T00:00:00Z' },
    { name: 'alpha', path: 'alpha', isDirectory: true, size: null, modified: '2024-01-04T00:00:00Z' },
];

test('sort: folders first, natural number order', () => {
    assert.deepEqual(sortEntries(entries).map((e) => e.name), ['alpha', 'zeta', 'file2.txt', 'file10.txt']);
    assert.deepEqual(sortEntries(entries, 'name', true).map((e) => e.name), ['zeta', 'alpha', 'file10.txt', 'file2.txt']);
});

test('sort: by size uses folder sizes once known', () => {
    const sizes = new Map([['alpha', { bytes: 1 }], ['zeta', { bytes: 999 }]]);
    assert.deepEqual(sortEntries(entries, 'size', true, sizes).map((e) => e.name), ['zeta', 'alpha', 'file2.txt', 'file10.txt']);
});

test('format helpers', () => {
    assert.equal(formatBytes(0), '0 B');
    assert.equal(formatBytes(1536), '1.5 KB');
    assert.equal(formatBytes(25 * 1024 * 1024), '25 MB');
    assert.equal(extensionOf('.gitignore'), '');
    assert.equal(extensionOf('A.Tar.GZ'), 'gz');
    assert.equal(kindOf({ name: 'x.geojson', isDirectory: false }), 'Map data');
    assert.equal(kindOf({ name: 'x.weird', isDirectory: false }), 'WEIRD file');
    assert.equal(parentOf('a/b/c.txt'), 'a/b');
    assert.equal(parentOf('c.txt'), '');
});
