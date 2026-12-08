/**
 * A minimal observable state container.
 *
 * `set` merges a patch and schedules ONE notification per microtask, so a burst of updates
 * (load starts, selection clears, focus moves) renders once. Listeners get the new and the
 * previous state and compare slices by reference to skip work: state is replaced, never mutated.
 */
export class Store {
    #state;
    #previous;
    #listeners = new Set();
    #scheduled = false;

    constructor(initial) {
        this.#state = Object.freeze({ ...initial });
        this.#previous = this.#state;
    }

    get state() {
        return this.#state;
    }

    set(patch) {
        const next = typeof patch === 'function' ? patch(this.#state) : patch;
        let changed = false;
        for (const key of Object.keys(next)) {
            if (!Object.is(this.#state[key], next[key])) {
                changed = true;
                break;
            }
        }
        if (!changed) return;

        this.#state = Object.freeze({ ...this.#state, ...next });
        if (!this.#scheduled) {
            this.#scheduled = true;
            queueMicrotask(() => this.#notify());
        }
    }

    subscribe(listener) {
        this.#listeners.add(listener);
        return () => this.#listeners.delete(listener);
    }

    #notify() {
        this.#scheduled = false;
        const state = this.#state;
        const previous = this.#previous;
        this.#previous = state;
        for (const listener of this.#listeners) {
            try {
                listener(state, previous);
            } catch (error) {
                console.error('State listener failed', error);
            }
        }
    }
}
