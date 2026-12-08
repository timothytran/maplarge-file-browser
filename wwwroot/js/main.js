import { FileApi } from './core/api.js';
import { FileBrowser } from './components/FileBrowser.js';

// Entry point: one FileBrowser in the page's <dialog>, opened by the trigger button
// or directly by a deep link (/browse/...).
const browser = new FileBrowser({
    dialog: document.getElementById('file-browser'),
    api: new FileApi('/api'),
});

document.getElementById('open-browser').addEventListener('click', () => browser.open());
browser.start();
