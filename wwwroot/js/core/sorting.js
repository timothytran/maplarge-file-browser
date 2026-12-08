import { kindOf, parentOf } from './format.js';

// Sorting happens in the browser: changing the order is instant and needs no request.
// Folders always stay above files, as in every desktop file manager.

const collator = new Intl.Collator(undefined, { numeric: true, sensitivity: 'base' });

/**
 * Returns a sorted copy of `entries`.
 * `folderSizes` (Map name -> {bytes}) lets folders sort by their recursive size once it is known.
 */
export function sortEntries(entries, key = 'name', desc = false, folderSizes = null) {
    const direction = desc ? -1 : 1;
    const sizeOf = (e) => (e.isDirectory ? folderSizes?.get(e.name)?.bytes ?? -1 : e.size ?? 0);
    const byName = (a, b) => collator.compare(a.name, b.name) || collator.compare(a.path, b.path);

    const compare = {
        name: byName,
        size: (a, b) => sizeOf(a) - sizeOf(b) || byName(a, b),
        modified: (a, b) => Date.parse(a.modified) - Date.parse(b.modified) || byName(a, b),
        type: (a, b) => collator.compare(kindOf(a), kindOf(b)) || byName(a, b),
        location: (a, b) => collator.compare(parentOf(a.path), parentOf(b.path)) || byName(a, b),
    }[key] ?? byName;

    return [...entries].sort((a, b) => {
        if (a.isDirectory !== b.isDirectory) return a.isDirectory ? -1 : 1;
        return direction * compare(a, b);
    });
}
