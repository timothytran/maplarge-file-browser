import { h } from '../core/dom.js';
import { icon } from '../core/icons.js';

/**
 * A right-click menu: the same actions as the toolbar, next to what you clicked. Opens at the
 * pointer, or at the focused row from the keyboard (the Menu key or Shift+F10), stays inside the
 * window, moves with the arrow keys and closes on Escape, a click outside, scroll or resize.
 *
 * items: [{ label, icon, onSelect, shortcut?, disabled?, danger? } | 'separator']
 */
export class ContextMenu {
    #host;
    #el = null;
    #restoreFocus = null;
    #closeOnOutside = (e) => { if (this.#el && !this.#el.contains(e.target)) this.close(); };
    #closeOnScroll = () => this.close();

    constructor(host) {
        this.#host = host;
    }

    open(items, x, y) {
        this.close();
        this.#restoreFocus = document.activeElement;
        const buttons = [];
        this.#el = h('div', { class: 'ctx-menu', role: 'menu' },
            items.filter(Boolean).map((item) => {
                if (item === 'separator') return h('hr', { role: 'separator' });
                const b = h('button', {
                    type: 'button', role: 'menuitem', class: item.danger ? 'danger' : '', disabled: !!item.disabled,
                    onclick: () => {
                        this.close();
                        item.onSelect();
                    },
                }, icon(item.icon), h('span', {}, item.label), item.shortcut && h('kbd', {}, item.shortcut));
                if (!item.disabled) buttons.push(b);
                return b;
            }));
        this.#el.addEventListener('keydown', (e) => this.#onKey(e, buttons));
        this.#host.append(this.#el);

        // Keep the menu on screen: flip left/up when it would cross the window's edge.
        const { width, height } = this.#el.getBoundingClientRect();
        const left = x + width > innerWidth - 8 ? Math.max(8, x - width) : x;
        const top = y + height > innerHeight - 8 ? Math.max(8, y - height) : y;
        Object.assign(this.#el.style, { left: `${left}px`, top: `${top}px` });
        buttons[0]?.focus();

        // Listen from the next tick, so the click that opened the menu does not close it.
        setTimeout(() => {
            document.addEventListener('pointerdown', this.#closeOnOutside, true);
            addEventListener('resize', this.#closeOnScroll);
            this.#host.addEventListener('scroll', this.#closeOnScroll, true);
        });
    }

    close() {
        if (!this.#el) return;
        this.#el.remove();
        this.#el = null;
        document.removeEventListener('pointerdown', this.#closeOnOutside, true);
        removeEventListener('resize', this.#closeOnScroll);
        this.#host.removeEventListener('scroll', this.#closeOnScroll, true);
        this.#restoreFocus?.focus?.({ preventScroll: true });
    }

    #onKey(e, buttons) {
        const index = buttons.indexOf(document.activeElement);
        const go = (i) => buttons[(i + buttons.length) % buttons.length]?.focus();
        const handled = {
            ArrowDown: () => go(index + 1),
            ArrowUp: () => go(index - 1),
            Home: () => go(0),
            End: () => go(buttons.length - 1),
            Escape: () => this.close(),
            Tab: () => this.close(),
        }[e.key];
        if (handled) {
            e.preventDefault();
            e.stopPropagation(); // Escape closes the menu, not the whole browser
            handled();
        }
    }
}
