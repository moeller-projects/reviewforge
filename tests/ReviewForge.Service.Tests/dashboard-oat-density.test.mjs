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

test('run details inherit the application palette and content rows reset action-button centering', async () => {
    const theme = await readFile(new URL('wwwroot/dashboard-oat-theme.css', root), 'utf8');
    const overrides = [...theme.matchAll(/(?:^|\})\s*(?::root\[data-theme="dark"\]\s+)?\.run-detail\s*\{([^}]*)\}/g)];
    for (const [, declarations] of overrides) {
        assert.doesNotMatch(declarations, /--rf-(?:ground|surface|raised|ink|muted|line|accent|focus|on-accent|selected|success|warning|error)\s*:/);
        assert.doesNotMatch(declarations, /#[\da-f]{3,8}\b/i);
    }
    for (const token of ['success', 'warning', 'error']) assert.match(theme, new RegExp(`--rf-${token}:`));
    assert.match(css, /\.finding-row button,\s*\.board-card > button,\s*\.execution-timeline button\s*\{[^}]*justify-content:\s*stretch/);
});

test('product exceptions preserve compact action groups, modal/footer spacing and dense evidence', async () => {
    assert.match(css, /\.theme-picker select[^}]*width:\s*auto/);
    assert.match(css, /\.workbench-dialog > footer/);
    assert.match(css, /\.notice\.error, \[role="alert"\][^}]*border-left-width:\s*1px/);
    assert.match(css, /\.execution-table[^}]*table-layout:\s*fixed/);
    assert.match(css, /\.finding-inspector[^}]*min-width:\s*0/);
    assert.match(css, /\.run-detail \.run-publication:not\(\[hidden\]\)[^}]*display:\s*grid/);
    assert.match(css, /@media \(min-width: 561px\)\s*\{[^@]*\.run-detail \.finding-workspace\.inspecting \.finding-queue\s*\{\s*display:\s*block/);
    assert.match(css, /\.run-detail \.view-settings\s*\{[^}]*overflow:\s*visible/);
    assert.match(css, /\.run-detail \.decision-more\s*\{[^}]*overflow:\s*visible/);
});

test('narrow inspectors expand the decision menu inline while preserving desktop popups and pane scrolling', () => {
    const narrow = css.match(/@container finding-inspector \(max-width: 500px\)\s*\{([\s\S]*?)\n\}/)?.[1] ?? '';
    assert.match(narrow, /\.run-detail \.decision-more\[open\]\s*\{[^}]*flex-basis:\s*100%/);
    const menu = narrow.match(/\.run-detail \.decision-more\[open\] \.decision-menu\s*\{([^}]*)\}/)?.[1] ?? '';
    assert.match(menu, /position:\s*static\s*;/);
    assert.match(menu, /min-width:\s*0\s*;/);
    assert.match(menu, /margin:\s*0\s*;/);
    assert.match(css, /\.run-detail \.decision-more\[open\] \.decision-menu\s*\{[^}]*position:\s*absolute/);
    assert.match(css, /\.finding-queue, \.finding-inspector\s*\{[^}]*overflow:\s*auto/);
});
