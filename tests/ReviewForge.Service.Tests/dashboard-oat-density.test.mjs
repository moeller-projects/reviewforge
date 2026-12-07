import { readFile } from 'node:fs/promises';
import assert from 'node:assert/strict';
import test from 'node:test';
const root = new URL('../../src/ReviewForge.Service/', import.meta.url);
const css = await readFile(new URL('wwwroot/dashboard.css', root), 'utf8');
const read = file => readFile(new URL(`Components/${file}.razor`, root), 'utf8');

test('board-only workbench retains Oat primitives without duplicate base tables or states', async () => {
    assert.match(await read('Pages/Dashboard'), /class="dashboard-header hstack"/);
    assert.match(await read('Dashboard/RunExecutionView'), /class="execution-toolbar hstack"/);
    assert.match(await read('Dashboard/FindingWorkspace'), /<FindingBoard/);
    assert.doesNotMatch(await read('Dashboard/FindingWorkspace'), /data-view=|data-pane-size|class="finding-queue/);
    assert.doesNotMatch(css, /\.state\s*\{[^}]*display:/);
    assert.doesNotMatch(css, /\.execution-table\s*\{[^}]*border-collapse:/);
});
test('content buttons explicitly use left aligned full tracks instead of centered action geometry', () => {
    assert.match(css, /\.board-card > button\s*\{[^}]*justify-content:\s*stretch/);
    assert.match(css, /\.execution-timeline button\s*\{[^}]*justify-content:\s*stretch/);
    assert.match(css, /\.worklist-pr-toggle, \.worklist-revision-toggle, \.draft-pr-choice\s*\{[^}]*justify-content:\s*flex-start/);
});
test('modal and responsive board keep readable evidence, stable actions and viewport containment', () => {
    assert.match(css, /\.finding-details-dialog\s*\{[^}]*1120px/);
    assert.match(css, /\.finding-prose\s*\{[^}]*max-width:\s*72ch/);
    assert.match(css, /\.finding-decision-editor\s*\{[^}]*position:\s*sticky/);
    assert.match(css, /\.board-column:not\(\.phone-active\)\s*\{[^}]*display:\s*none/);
    assert.match(css, /\.finding-tab-content\s*\{[^}]*overflow:\s*auto/);
    assert.match(css, /\.finding-details-dialog > \.finding-modal-header\s*\{[^}]*flex-direction:\s*row/);
    assert.match(css, /\.snippet-body\s*\{[^}]*overflow:\s*auto/);
    assert.match(css, /prefers-reduced-motion:\s*reduce/);
});
test('local fonts are licensed and rates/identifiers use tabular data figures', async () => {
    const theme = await readFile(new URL('wwwroot/dashboard-oat-theme.css', root), 'utf8');
    assert.match(theme, /font-display:\s*swap/);
    assert.match(theme, /IBM Plex Sans/);
    assert.doesNotMatch(theme, /url\(['"]?https?:/);
    assert.match(await readFile(new URL('wwwroot/fonts/OFL-Sans.txt', root), 'utf8'), /SIL OPEN FONT LICENSE/);
    assert.match(css, /font-variant-numeric:\s*tabular-nums/);
});

test('text, status, focus and control tokens meet contrast on both shipped theme surfaces', async () => {
    const theme=await readFile(new URL('wwwroot/dashboard-oat-theme.css',root),'utf8');
    const light=theme.split(':root[data-theme="dark"]')[0], dark=theme.split(':root[data-theme="dark"]')[1];
    const tokens=s=>Object.fromEntries([...s.matchAll(/--rf-([a-z-]+):\s*(#[0-9a-f]{6})/gi)].map(m=>[m[1],m[2]]));
    const luminance=hex=>{const rgb=[1,3,5].map(i=>parseInt(hex.slice(i,i+2),16)/255).map(v=>v<=.04045?v/12.92:((v+.055)/1.055)**2.4);return rgb[0]*.2126+rgb[1]*.7152+rgb[2]*.0722};
    const ratio=(a,b)=>{const x=luminance(a),y=luminance(b);return (Math.max(x,y)+.05)/(Math.min(x,y)+.05)};
    for(const palette of [tokens(light),tokens(dark)]) {
        for(const surface of ['ground','surface','raised']) for(const text of ['ink','muted','accent'])
            assert.ok(ratio(palette[text],palette[surface])>=4.5,`${text} on ${surface}`);
        assert.ok(ratio(palette['control-line'],palette.surface)>=3,'control boundary');
        assert.ok(ratio(palette.focus,palette.surface)>=3,'focus ring');
        for(const status of ['error','warning','success']) assert.ok(ratio(palette[status],palette[status+'-bg'])>=4.5,status);
    }
});
