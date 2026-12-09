// Client for the C# API (Controllers/FilesController.cs). Every call returns parsed JSON or throws
// an ApiError carrying the server's ProblemDetails message. Read calls take an AbortSignal so a
// newer request (typing in search, clicking another folder) cancels the stale one.

export class ApiError extends Error {
    constructor(status, message) {
        super(message);
        this.name = 'ApiError';
        this.status = status;
    }
}

export const isAbort = (error) => error?.name === 'AbortError';

/** Sent with every change. A cross-site page cannot add it without a CORS preflight the server never approves (CSRF guard). */
const WRITE_HEADER = { 'X-File-Browser': '1' };

/** Longer download URLs (hundreds of selected paths) are sent as a form POST instead (servers refuse long URLs). */
const MAX_DOWNLOAD_URL = 2000;

export class FileApi {
    constructor(base = '/api') {
        this.base = base;
    }

    info() {
        return this.#get('info');
    }

    list(path, signal) {
        return this.#get('files', { path }, signal);
    }

    search(path, q, signal) {
        return this.#get('search', { path, q }, signal);
    }

    sizes(path, signal) {
        return this.#get('sizes', { path }, signal);
    }

    createFolder(parent, name) {
        return this.#post('folders', { parent, name });
    }

    rename(path, newName) {
        return this.#post('rename', { path, newName });
    }

    move(sources, destination, conflict = 'rename') {
        return this.#post('move', { sources, destination, conflict });
    }

    copy(sources, destination, conflict = 'rename') {
        return this.#post('copy', { sources, destination, conflict });
    }

    delete(paths) {
        return this.#post('delete', { paths });
    }

    /** URL that downloads one file, or a zip of several items / a folder. */
    downloadUrl(paths, { inline = false } = {}) {
        const params = new URLSearchParams();
        for (const path of paths) params.append('path', path);
        if (inline) params.set('inline', 'true');
        return `${this.base}/download?${params}`;
    }

    /**
     * Starts the browser's own download of `paths` (a file, or a zip). A short selection is a plain link;
     * a long one is a form POST, because a few hundred paths no longer fit in a URL. The form posts into a
     * hidden frame: a zip arrives as an attachment and the frame stays blank, while an error page loads
     * into the frame (never over the app) and is passed to `onError` as a message.
     */
    startDownload(paths, { onError } = {}) {
        // Every download, short or long, is loaded in one shared hidden frame. A download leaves the frame blank
        // (browsers fire no load event for an attachment), but an error page loads into it, so a failure can be
        // shown in the app; a plain link would only leave a failed entry in the browser's download list.
        const name = 'fb-download';
        let frame = document.querySelector(`iframe[name="${name}"]`);
        if (!frame) {
            frame = Object.assign(document.createElement('iframe'), { name, hidden: true });
            document.body.append(frame);
        }
        frame.onload = () => {
            const text = frame.contentDocument?.body?.textContent ?? '';
            if (!text) return; // a blank page
            let message = 'The download failed.';
            try { message = JSON.parse(text).detail || message; } catch { /* not JSON */ }
            frame.contentDocument.body.textContent = ''; // so a later load does not report it again
            onError?.(message);
        };
        // A short selection fits in a GET; a long one (a few hundred paths overflow a URL) is posted as a form.
        const short = this.downloadUrl(paths).length <= MAX_DOWNLOAD_URL;
        const form = Object.assign(document.createElement('form'), { method: short ? 'GET' : 'POST', action: `${this.base}/download`, target: name });
        form.hidden = true;
        for (const path of paths) form.append(Object.assign(document.createElement('input'), { type: 'hidden', name: 'path', value: path }));
        document.body.append(form);
        form.submit();
        form.remove();
    }

    /**
     * Uploads files into `destination`. `files` is [{ file: File, relativePath: 'sub/dir/name.ext' }].
     * Uses XMLHttpRequest because fetch still cannot report upload progress.
     * Returns { promise, abort }: the promise resolves to the server's BatchResult.
     */
    upload(destination, files, { conflict = 'rename', onProgress } = {}) {
        const xhr = new XMLHttpRequest();
        const promise = new Promise((resolve, reject) => {
            const form = new FormData();
            for (const { file, relativePath } of files) {
                // The third argument becomes the part's filename: it carries the folder structure.
                form.append('files', file, relativePath || file.name);
            }
            // The file count lets the server allow for each file's form headers on top of the content limit.
            const query = new URLSearchParams({ path: destination, conflict, files: String(files.length) });
            xhr.open('POST', `${this.base}/upload?${query}`);
            for (const [name, value] of Object.entries(WRITE_HEADER)) xhr.setRequestHeader(name, value);
            xhr.responseType = 'json';
            xhr.upload.onprogress = (e) => e.lengthComputable && onProgress?.(e.loaded, e.total);
            xhr.onload = () => {
                if (xhr.status >= 200 && xhr.status < 300) resolve(xhr.response);
                else reject(new ApiError(xhr.status, problemMessage(xhr.response, xhr.status)));
            };
            xhr.onerror = () => reject(new ApiError(0, 'The upload failed: the server could not be reached or closed the connection (is the file over the size limit?).'));
            xhr.onabort = () => reject(new DOMException('Upload cancelled', 'AbortError'));
            xhr.send(form);
        });
        return { promise, abort: () => xhr.abort() };
    }

    async #get(endpoint, params = {}, signal) {
        const query = new URLSearchParams();
        for (const [key, value] of Object.entries(params)) {
            if (value !== undefined && value !== null) query.set(key, value);
        }
        const qs = query.toString();
        return this.#send(`${this.base}/${endpoint}${qs ? `?${qs}` : ''}`, { signal });
    }

    #post(endpoint, body) {
        return this.#send(`${this.base}/${endpoint}`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', ...WRITE_HEADER },
            body: JSON.stringify(body),
        });
    }

    async #send(url, init) {
        let response;
        try {
            response = await fetch(url, { ...init, headers: { Accept: 'application/json', ...init?.headers } });
        } catch (error) {
            if (isAbort(error)) throw error;
            throw new ApiError(0, 'The server could not be reached.');
        }
        const body = response.status === 204 ? null : await response.json().catch(() => null);
        if (!response.ok) {
            throw new ApiError(response.status, problemMessage(body, response.status));
        }
        return body;
    }
}

/** Picks the most useful text out of a ProblemDetails (or validation problem) body. */
function problemMessage(body, status) {
    if (body?.detail) return body.detail;
    if (body?.errors) return Object.values(body.errors).flat().join(' ');
    if (body?.title) return body.title;
    if (status === 413) return 'The upload is larger than the server allows.';
    return `The request failed (HTTP ${status}).`;
}
