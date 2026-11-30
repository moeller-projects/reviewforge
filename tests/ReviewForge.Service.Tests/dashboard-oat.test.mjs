import { readFile, readdir } from 'node:fs/promises';
import { createHash } from 'node:crypto';
import assert from 'node:assert/strict';
import test from 'node:test';
const service = new URL('../../src/ReviewForge.Service/', import.meta.url);
const read = path => readFile(new URL(path, service), 'utf8');

test('shell and login load one local matched release outside interactive roots, after prepaint theme', async () => {
    for (const path of ['Components/App.razor', 'Hosting/DashboardHosting.cs']) {
        const source = await read(path);
        const assets = ['dashboard-theme.js', 'vendor/oat/1.1.0/oat.min.css', 'dashboard-oat-theme.css', 'dashboard.css', 'vendor/oat/1.1.0/oat.min.js'];
        let previous = -1;
        for (const asset of assets) {
            assert.equal(source.split(asset).length - 1, 1, `${path}: ${asset} once`);
            const index = source.indexOf(asset); assert.ok(index > previous); previous = index;
        }
        assert.match(source, /<script src="\/?vendor\/oat\/1\.1\.0\/oat\.min\.js" defer(?:="defer")? data-enhance-nav="false"><\/script>/);
        assert.doesNotMatch(source, /(?:src|href)="https?:\/\//);
    }
});

test('vendor files are unmodified npm originals with license and provenance', async () => {
    for (const [file, hash] of Object.entries({
        'oat.min.css': '129d3c21c5af7eb7dcf1c4e6681fab467d5843a31ba602ab3635f0ce5630499b',
        'oat.min.js': '63b6924f0bddef4dff107b1326c744368285f1278e784cd2ddbd6d4c98f55bc2',
        LICENSE: '8e689e72c5de68083003ef22e99ffc875322968251eaf47dd88cbf33969e6326'
    })) assert.equal(createHash('sha256').update(await readFile(new URL(`wwwroot/vendor/oat/1.1.0/${file}`, service))).digest('hex'), hash);
    assert.match(await read('wwwroot/vendor/oat/1.1.0/PROVENANCE.md'), /sha512-6nYrV/);
});

test('Blazor component trees never opt into Oat sibling-mutating tooltip enhancement', async () => {
    const entries = await readdir(new URL('Components/', service), { recursive: true });
    for (const entry of entries.filter(x => x.endsWith('.razor'))) {
        assert.doesNotMatch(await read(`Components/${entry}`), /\s(?:title|data-tooltip)\s*=\s*["']/, entry);
    }
});

test('bridge maps RF semantics and protects visibility without duplicate base primitives', async () => {
    const css = await read('wwwroot/dashboard-oat-theme.css');
    for (const token of ['background', 'foreground', 'card', 'primary', 'muted', 'border', 'input', 'ring', 'danger', 'success', 'warning'])
        assert.match(css, new RegExp(`--${token}: var\\(--rf-`));
    assert.match(css, /\[hidden\]\s*\{\s*display:\s*none/);
    assert.match(css, /dialog:not\(\[open\]\)\s*\{\s*display:\s*none/);
    assert.doesNotMatch(await read('wwwroot/dashboard.css'), /^(?:\*|body|button, input, select, textarea|button:disabled)[ \{]/m);
});
