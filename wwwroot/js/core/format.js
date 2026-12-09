// Formatting for display. Pure functions, unit tested in Tests/js.

const UNITS = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];

/** 1536 -> "1.5 KB". Binary multiples (1 KB = 1024 B), like most file managers. */
export function formatBytes(bytes) {
    if (bytes === null || bytes === undefined || Number.isNaN(bytes)) return '';
    if (bytes < 1024) return `${bytes} B`;
    let value = bytes;
    let unit = 0;
    while (value >= 1024 && unit < UNITS.length - 1) {
        value /= 1024;
        unit++;
    }
    const digits = value < 10 ? 1 : 0;
    return `${value.toFixed(digits)} ${UNITS[unit]}`;
}

const integer = new Intl.NumberFormat();
export const formatCount = (n) => integer.format(n);

/** "3 files", "1 file". */
export function plural(n, one, many = `${one}s`) {
    return `${formatCount(n)} ${n === 1 ? one : many}`;
}

const dateTime = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });

export function formatDate(iso) {
    if (!iso) return '';
    const date = new Date(iso);
    return Number.isNaN(date.getTime()) ? '' : dateTime.format(date);
}

/** Lower-case extension without the dot ("" when there is none). Dot-files have no extension. */
export function extensionOf(name) {
    const dot = name.lastIndexOf('.');
    return dot > 0 ? name.slice(dot + 1).toLowerCase() : '';
}

const KINDS = [
    ['Image', ['png', 'jpg', 'jpeg', 'gif', 'webp', 'bmp', 'svg', 'ico', 'tif', 'tiff', 'heic']],
    ['Text', ['txt', 'md', 'log', 'csv', 'tsv', 'ini', 'cfg', 'conf']],
    ['Code', ['js', 'mjs', 'ts', 'cs', 'json', 'xml', 'html', 'css', 'py', 'java', 'go', 'rs', 'sql', 'sh', 'yml', 'yaml', 'csproj', 'sln']],
    ['Document', ['pdf', 'doc', 'docx', 'xls', 'xlsx', 'ppt', 'pptx', 'odt', 'rtf']],
    ['Archive', ['zip', 'gz', 'tar', '7z', 'rar', 'tgz']],
    ['Audio', ['mp3', 'wav', 'flac', 'ogg', 'm4a']],
    ['Video', ['mp4', 'mov', 'mkv', 'avi', 'webm']],
    ['Map data', ['geojson', 'shp', 'kml', 'kmz', 'gpx', 'geotiff']],
];
const KIND_BY_EXT = new Map(KINDS.flatMap(([kind, exts]) => exts.map((e) => [e, kind])));

/** A link the browser cannot open: it leads outside the home folder, to nothing, or round in a loop. */
export function isUnreachableLink(entry) {
    return entry.link === 'Outside' || entry.link === 'Broken';
}

/** Why a link cannot be opened. */
export function linkNote(entry) {
    return entry.link === 'Outside'
        ? 'This link leads outside the home folder, so it cannot be opened here. You can still rename or delete it.'
        : 'This link leads to something that no longer exists. You can still rename or delete it.';
}

/** A folder's size as shown: "No access" when the server could read none of it, "≥ …" when only part of it. */
export function folderSizeText(size, partial = false) {
    if (size.unreadable && size.bytes === 0 && size.files === 0) return 'No access';
    return `${partial || size.unreadable ? '≥ ' : ''}${formatBytes(size.bytes)}`;
}

/** A short, human type label used in the Type column and for sorting by type. */
export function kindOf(entry) {
    if (isUnreachableLink(entry)) return entry.link === 'Outside' ? 'Link (outside home)' : 'Broken link';
    if (entry.isDirectory) return 'Folder';
    const ext = extensionOf(entry.name);
    return KIND_BY_EXT.get(ext) ?? (ext ? `${ext.toUpperCase()} file` : 'File');
}

/** Files the preview pane can show as text. */
const TEXT_MAP_FORMATS = new Set(['geojson', 'kml', 'gpx']);
export function isTextLike(entry) {
    const kind = kindOf(entry);
    return kind === 'Text' || kind === 'Code' || TEXT_MAP_FORMATS.has(extensionOf(entry.name));
}

export function isImage(entry) {
    return ['png', 'jpg', 'jpeg', 'gif', 'webp', 'bmp', 'ico'].includes(extensionOf(entry.name));
}

/** "docs/2024/report.pdf" -> "docs/2024". */
export function parentOf(path) {
    const slash = path.lastIndexOf('/');
    return slash < 0 ? '' : path.slice(0, slash);
}
