// What a press on a filter chip does, for every chip row that keeps its own { key: false } map of what is switched off.

import { isFiltered } from './chart-filter.js?v=7';

/**
 * Isolates the pressed chip, brings every chip back when it was the only one on, and switches just that one with `single`
 * (Ctrl or Cmd held). Returns the new map and leaves `map` alone.
 * @param {string[]} keys the chips in the pressed chip's row
 * @param {string[]} all what isolating switches off, where one filter serves several rows; the row's own by default
 */
export function pressChip(map, key, single, keys, all = keys) {
    const shown = k => map[k] !== false;
    if (single) return { ...map, [key]: !shown(key) };
    if (isFiltered(map) && shown(key) && keys.every(k => k === key || !shown(k))) return {};
    if (keys.every(shown)) return { ...map, ...Object.fromEntries(all.map(k => [k, k === key])) };
    return { ...map, [key]: !shown(key) };
}
