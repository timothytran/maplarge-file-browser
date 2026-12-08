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
            const query = new URLSearchParams({ path: destination, conflict });
            xhr.open('POST', `${this.base}/upload?${query}`);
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
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(body),
        });
    }

    async #send(url, init) {
        let response;
        try {
            response = await fetch(url, { headers: { Accept: 'application/json' }, ...init });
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
