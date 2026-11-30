import { readFile } from 'node:fs/promises';
import assert from 'node:assert/strict';
import test from 'node:test';
const root = new URL('../../src/ReviewForge.Service/', import.meta.url);
const css = await readFile(new URL('wwwroot/dashboard.css', root), 'utf8');
const read = file => readFile(new URL(`Components/${file}.razor`, root), 'utf8');

test('workbench shares Oat stack/card/badge primitives rather than custom copies', async () => {
    assert.match(await read('Pages/Dashboard'), /class="dashboard-header hstack"/);
    assert.match(await read('Dashboard/RunExecutionView'), /class="execution-toolbar hstack"/);
    assert.match(await read('Dashboard/RunWorklist'), /class="run-worklist card"/);
    assert.match(await read('Dashboard/RunPresentation'), /badge state state-/);
    assert.doesNotMatch(css, /\.state\s*\{[^}]*display:/);
    assert.doesNotMatch(css, /\.execution-table\s*\{[^}]*border-collapse:/);
});

test('product exceptions preserve compact action groups, modal/footer spacing and dense evidence', async () => {
    assert.match(css, /\.theme-picker select[^}]*width:\s*auto/);
    assert.match(css, /\.workbench-dialog > footer/);
    assert.match(css, /\.notice\.error, \[role="alert"\][^}]*border-left-width:\s*1px/);
    assert.match(css, /\.execution-table[^}]*table-layout:\s*fixed/);
    assert.match(css, /\.finding-inspector[^}]*min-width:\s*0/);
});
