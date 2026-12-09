# File & Directory Browser

A web API in C# (ASP.NET Core, .NET 8) and a single-page app in vanilla JavaScript (ES modules,
no framework, no build step) for browsing, searching, uploading, downloading and managing the
files in a configurable home folder on the server.

Built on the provided `TestProject` starter: the sample `TestController` is gone, everything
else is original code.

## Screenshots

**Landing page.** The live card shows the home folder's real sizes; **Open File Browser** opens the dialog.

![Landing page](docs/screenshots/landing.png)

**Browsing, sorted by size.** Each folder's size is a recursive total with a bar relative to the largest, and the
status bar counts folders, files and bytes for the current view.

![Home folder sorted by size](docs/screenshots/browse.png)

**Preview pane** (Space). Text files show their contents, images show the picture. The URL holds the folder,
the focused file and whether the preview is open, so this exact view is a bookmarkable link.

![Preview of a text file](docs/screenshots/preview.png)

**Search** below the current folder, with each hit's location, how many entries were scanned and how long it took.

![Search results](docs/screenshots/search.png)

**Right-click menu** with keyboard shortcuts for open, download as zip, copy link, cut, copy, rename and delete.

![Context menu on a folder](docs/screenshots/context-menu.png)

**Dark mode** follows the system setting. **Phone** layout, checked at 393 px wide:

<p>
  <img src="docs/screenshots/dark.png" alt="Dark mode" width="72%">
  &nbsp;
  <img src="docs/screenshots/phone.png" alt="Phone layout" width="22%">
</p>

## Run it

Requires the .NET 8 SDK. Visual Studio 2022+, Rider and VS Code open `TestProject.sln` as is.

```bash
dotnet run
```

Then open <http://localhost:5120> and click **Open File Browser**. (`dotnet run` uses the `http` profile;
the original `TestProject` profile also listens on https://localhost:7146 and needs a trusted dev certificate.)

### Choosing the home directory

The home directory is the `FileBrowser:HomeDirectory` setting (default `App_Data/home`, created on
first run, relative paths are resolved against the project folder). Any standard .NET configuration
source overrides it:

```bash
FileBrowser__HomeDirectory=/path/to/files dotnet run              # environment variable
dotnet run -- --FileBrowser:HomeDirectory="C:\Data\Shared"       # command line
```

| Setting (`FileBrowser:` section) | Default | Meaning |
|---|---|---|
| `HomeDirectory` | `App_Data/home` | The folder that is browsed. Nothing outside it can be read or written. |
| `ReadOnly` | `false` | Refuse every write (upload, create, rename, move, copy, delete) with 403. |
| `ShowHiddenFiles` | `false` | Include dot-files and Hidden/System files. When off they are not just left out of listings: they cannot be opened, downloaded, zipped, counted, copied along with their folder, or replaced by a move or copy. |
| `MaxUploadBytes` | 1 GiB | Most file content one upload may carry, all files together (the figure the browser checks before sending). |
| `SearchResultLimit` / `MaxSearchResultLimit` | 500 / 5000 | Default and upper limit of search hits. |
| `FolderSizeCacheDuration` | 30 s | How long a folder-size scan is reused. |
| `FolderSizeTimeout` | 20 s | Scans of huge trees stop here and report partial ("at least") totals. |

`AllowedHosts` (top level) is `localhost;127.0.0.1;[::1]`, which blocks DNS-rebinding attacks on a
local server. Add your host name to it when you serve the app under another name.
Writes also check that the browser's `Origin` matches the request's `Host`, so a reverse proxy in front of the
app must pass the original `Host` header through (or forwarded headers must be enabled).

## Tests

```bash
dotnet test                              # 67 xUnit tests: sandboxing, search, file operations, sizes
node --test "Tests/js/*.test.mjs"        # URL state, selection, sorting, formatting (Node 20+)
```

## Features

**Required**
- Browse folders; search by name recursively under the current folder.
- Deep links: everything on screen is in the URL. `/browse/docs/2024?q=report&sort=size&desc=1&focus=docs/2024/a.pdf&preview=1`
  reopens that exact view, and Back/Forward step through it.
- Upload (button, folder picker, or drag files *and folders* from the desktop) with progress and cancel;
  download single files (resumable, range requests) or folders / several items as a streamed zip.
- File and folder counts and sizes for the current view: the status bar shows counts and the size of the
  files, plus the recursive total once it is computed; each folder row shows its recursive size; the
  selection's size is shown on the right.

**Bonus**
- The whole component lives in a `<dialog>` opened by a trigger button (and opened directly by a deep link).
- Delete, move, copy, rename and create folders. Cut/Copy/Paste (also across reloads), or drag items onto a
  folder or a breadcrumb (hold Alt/Ctrl to copy). Name clashes keep both ("report (2).pdf").
- Performance: see below.
- Extras: search syntax (`*.pdf`, `"exact phrase"`, `ext:cs,js`, `type:folder`), preview pane for images and
  text, right-click menu (also Menu key / Shift+F10), "Copy link" to any view, full keyboard navigation (shortcuts
  listed on the landing page), read-only mode, light/dark theme, phone layout down to 393 px.

**Design.** The look follows MapLarge's own site (maplarge.com): Roboto, deep navy and the three logo blues, grey
cards with a thick blue left rule, square-cornered buttons, and a navy hero over a drawn map texture
(`wwwroot/img/map-texture.svg`, original artwork). One shape per kind of thing: square buttons, icon buttons with a dark bubble explaining each one
(and its shortcut) on hover and keyboard focus, chips for every number, cards for status (uploads), and a round
tinted icon per file kind. Each row's thin bar shows its share of the folder's total size, so you can see where the
space goes. Every state is designed: skeleton while loading, empty folder, no matches and errors each say what to
do next, a drop overlay, and a calculating total. A hand-drawn SVG icon set (`js/core/icons.js`) replaces emoji, and
motion is short and switched off under `prefers-reduced-motion`.

## Architecture

```
Controllers/FilesController.cs     thin JSON API, one method per endpoint
FileBrowser/
  PathResolver.cs                  the sandbox: client path -> physical path, or 400/403
  FileSystemService.cs             list, search, create, rename, move, copy, delete
  SearchQuery.cs                   parses and matches the search syntax on spans
  FolderSizeScanner.cs             one-pass recursive size of a folder and each child
  FolderSizeCache.cs               shares concurrent scans, caches, invalidates on writes
  UploadService.cs                 streams multipart uploads to disk
  ZipStreamer.cs                   streams a zip into the response
  Models.cs, FileBrowserOptions.cs, FileBrowserException.cs
Infrastructure/                    ProblemDetails error mapping, [Writable], [StreamedUpload] filters

wwwroot/js/
  main.js                          wires FileBrowser to the page
  core/                            pure, framework-free modules (unit tested)
    urlState.js                    URL <-> view state
    store.js                       tiny observable store, batched notifications
    selection.js                   click / ctrl / shift / keyboard selection rules
    sorting.js, format.js, dom.js, api.js, icons.js
  components/
    FileBrowser.js                 the controller: state, data loading, actions, keyboard
    FileList.js                    virtualized table, drag and drop
    Toolbar.js, StatusBar.js, PreviewPane.js, Uploads.js, Dialogs.js, ContextMenu.js
wwwroot/css/app.css                design tokens and components (light/dark, phone layout)
```

### API

All paths are *virtual*: relative to the home directory, `/`-separated, `""` = home.
Errors are RFC 7807 ProblemDetails (`{ status, detail }`). Every POST that changes files must carry the
header `X-File-Browser: 1` (the app sends it; see "Security" below).

| Method | Endpoint | Returns |
|---|---|---|
| GET | `/api/info` | home name, read-only flag, limits |
| GET | `/api/files?path=` | entries + counts and bytes |
| GET | `/api/search?path=&q=&limit=` | matches below `path`, `truncated`, entries scanned, time taken |
| GET | `/api/sizes?path=` | recursive size of the folder and of each subfolder |
| GET | `/api/download?path=[&path=…][&inline=true]` | a file, or a zip of folders / several items |
| POST | `/api/download` (form fields `path`, repeated) | the same zip, for selections too long for a URL |
| POST | `/api/upload?path=&conflict=rename\|overwrite\|fail&files=N` | multipart; part file names may contain sub-folders; `files` (how many are sent) sizes the allowance for form headers |
| POST | `/api/folders` `{parent, name}` | the new folder |
| POST | `/api/rename` `{path, newName}` | the renamed entry |
| POST | `/api/move`, `/api/copy` `{sources[], destination, conflict}` | per-item results |
| POST | `/api/delete` `{paths[]}` | per-item results |

### Client data flow

```
user action -> navigate(patch) -> history.pushState(URL) -> applyUrl() -> store -> render()
Back/Forward/deep link ------------------------------------^
```

Because every route into the app goes through `applyUrl`, a URL always produces the same view. Loaded
data, the selection and the clipboard live only in the store. Components hold no state of their own:
they render what they are given and report events back.

## Design decisions

**Security: one gate for paths.** Every client path goes through `PathResolver.ToPhysical`, which
rejects `..`, drive letters and absolute paths, then resolves symbolic links segment by segment and
refuses anything whose real location is outside the home directory. Enumerations never follow links
(no escapes, no cycles). A link is listed for what it is: one to an item in home stands for that item (it
opens it, and shows its size); one leading outside home, to nothing, or round in a loop is listed but never
opened, and can still be renamed or deleted (only the link goes, never what it points to). A link to a hidden
item is as hidden as the item. Previews are served as `text/plain` (or a safe image type) with `nosniff` and a
`sandbox` CSP, so an uploaded `.html`/`.svg` can never run script in this origin. The UI renders file names
with `textContent` only. Try uploading a file named `<img src=x onerror=alert(1)>.html` and previewing it.

**Security: writes must come from the app.** A web page on another site can make your browser POST a
multipart upload to `localhost` without asking (a "simple" request needs no CORS preflight). So every
write needs the `X-File-Browser` header, which a cross-site page cannot add without a preflight this
server never approves, and a write whose `Origin` or `Sec-Fetch-Site` names another site is refused too.
`AllowedHosts` closes the DNS-rebinding route to the same API. Error messages never contain physical
paths.

**Never lose data on a conflict.** A name is claimed atomically (a placeholder created with
`FileMode.CreateNew`), so 20 simultaneous uploads of `same.bin` keep 20 files. *Overwrite* sets the
replaced folder aside and only deletes it once the new one is in place, refuses to replace a folder that
contains the item being moved, and "into itself" checks compare real paths, so a symlink back into the
source cannot start an endless copy. Folder copies are built under a hidden staging name and renamed
into place, so a failed copy leaves nothing behind. An upload is saved whole or not at all: its files wait
under hidden names until the request has fully arrived, so a cancelled, cut-off or oversized upload leaves
nothing half done. On macOS, where the disk itself treats `STRASSE` and `straße` as one folder, the
"into itself" check also compares names as the disk spells them.

**Errors are data.** Expected failures throw `FileBrowserException` with a status. An MVC exception
filter (and an `IExceptionHandler` for anything outside MVC) turns those, raw I/O exceptions and
Kestrel's own rejections (413 for an upload over the limit) into ProblemDetails, without logging every
expected 404 as an unhandled exception. Batch operations
(delete, move, copy, upload) report success and failure per item instead of failing all of them.

**Performance**
- *Listing / search*: `FileSystemEnumerable` with span-based predicates, so names are matched on the
  OS's buffer and objects are only created for hits. 5,000-entry folders list and search in milliseconds.
- *Folder sizes*: the expensive part. One recursive pass attributes every file to the top-level child it
  sits under, so one request sizes every folder on screen. Concurrent requests for the same folder share
  one scan, results are cached, and writes through the API invalidate the affected folder, its ancestors
  and its descendants. The listing renders first and sizes fill in when ready.
- *Uploads* stream section by section to a hidden temp file and are moved into place when complete:
  flat memory, no half-written files. *Zip downloads* stream as they are built and skip re-compressing
  formats that are already compressed.
- *Client*: the list is virtualized (≈30 DOM rows for any folder size; unchanged rows are not touched),
  sorting is client-side and memoized, stale requests are aborted when you type or navigate, store
  notifications are batched per microtask, and focus changes reach the URL debounced (browsers throttle
  `replaceState`).

**Deliberately left out / next steps**
- Authentication and authorization: anyone who can reach the server can use it. Read-only mode is the
  only switch.
- `UseHttpsRedirection` from the template is removed so the app runs on plain HTTP locally without a
  trusted dev certificate. Put it back (or terminate TLS at a proxy) for any real deployment.
- Moving across volumes inside the home folder (e.g. a mounted drive) is not handled. `Directory.Move`
  cannot do that; it would need a copy-then-delete fallback.
- Search is a live walk of the disk. For very large trees, an index kept current by a
  `FileSystemWatcher` would make it instant.
- Very large uploads could be chunked and resumable instead of one request.
