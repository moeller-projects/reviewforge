import { readFile } from 'node:fs/promises';
import assert from 'node:assert/strict';
import test from 'node:test';

const source = await readFile(new URL('../../src/ReviewForge.Service/wwwroot/dashboard-http.js', import.meta.url), 'utf8');
const { send } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const run = '/reviews/12345678-1234-1234-1234-123456789abc';

test('removed transcript routes are rejected by the browser bridge before any fetch', async () => {
    let fetches = 0;
    globalThis.fetch = async () => { fetches += 1; return { ok: true, status: 200, json: async () => ({}) }; };
    for (const path of [`${run}/transcript?after=0&count=50`, `${run}/transcript/download`])
        assert.deepEqual(await send('id', 'GET', path), { status: 400 }, path);
    assert.equal(fetches, 0);
});
