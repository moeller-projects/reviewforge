import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
const source = await readFile(new URL('../../src/ReviewForge.Service/wwwroot/dashboard-findings.js', import.meta.url), 'utf8');
const { focus } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
function fixture() {
    const frames = [], calls = [];
    globalThis.requestAnimationFrame = f => frames.push(f);
    const node = name => ({ dataset: { findingId: name }, focus: () => calls.push(name), scrollIntoView: () => {} });
    const card = node('id[unsafe]'), fallback = node('column'), search = node('search'), heading = node('heading'), reason = node('reason'), palette = node('palette');
    let modal = false;
    const dialog = { querySelector: s => s === '[data-palette-search]' ? palette : s.includes('textarea') ? reason : heading };
    const root = { isConnected: true, querySelectorAll: () => [card], querySelector: s => s === 'dialog[open]' ? (modal ? dialog : null) : s.includes('h2') ? fallback : search };
    return { root, frames, calls, setModal: v => modal = v };
}
test('card handoff compares identity without CSS interpolation and falls back when removed', () => {
    const f = fixture(); focus(f.root, 'card', 'id[unsafe]'); f.frames.shift()(); assert.deepEqual(f.calls, ['id[unsafe]']);
    focus(f.root, 'card', 'gone'); f.frames.shift()(); assert.deepEqual(f.calls, ['id[unsafe]', 'column']);
});
test('only the modal owns evidence/reason focus; background search never steals focus', () => {
    const f = fixture(); f.setModal(true);
    for (const kind of ['inspector', 'reason', 'search', 'card']) { focus(f.root, kind, 'id[unsafe]'); f.frames.shift()(); }
    assert.deepEqual(f.calls, ['heading', 'reason']);
});
test('palette-to-details handoff targets the replacement content inside the still-open modal', () => {
    const f = fixture(); f.setModal(true);
    focus(f.root, 'palette'); f.frames.shift()();
    focus(f.root, 'inspector'); f.frames.shift()();
    assert.deepEqual(f.calls, ['palette', 'heading']);
});
test('superseded and detached focus requests retire without touching the old document', () => {
    const f = fixture(); focus(f.root, 'card', 'id[unsafe]'); focus(f.root, 'search'); f.frames.shift()(); assert.deepEqual(f.calls, []);
    f.frames.shift()(); assert.deepEqual(f.calls, ['search']);
    focus(f.root, 'search'); f.root.isConnected = false; f.frames.shift()(); assert.deepEqual(f.calls, ['search']);
});
