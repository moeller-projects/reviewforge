import { readFile } from 'node:fs/promises';
import assert from 'node:assert/strict';
import test from 'node:test';

const source = await readFile(new URL('../../src/ReviewForge.Service/wwwroot/dashboard-http.js', import.meta.url), 'utf8');
const { send } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const run = '/reviews/12345678-1234-1234-1234-123456789abc';

test('transcript pages pass the real browser allowlist with exact bounded same-origin queries', async () => {
    const calls = [];
    globalThis.fetch = async (path, options) => {
        calls.push({ path, options });
        return { ok: true, status: 200, json: async () => ({ state: 'available', messages: [] }) };
    };
    for (const query of ['after=0&count=50', 'after=9223372036854775807&count=100'])
        assert.equal((await send(query, 'GET', `${run}/transcript?${query}`)).status, 200);
    const before = calls.length;
    for (const path of [
        `${run}/transcript?after=-1&count=50`, `${run}/transcript?after=9223372036854775808&count=1`,
        `${run}/transcript?after=0&count=0`, `${run}/transcript?after=0&count=101`,
        `${run}/transcript?after=0&count=50&count=1`, `${run}/transcript?%61fter=0&count=1`,
        `${run}/transcript?after=00&count=1`, `${run}/transcript?after=0&count=1#fragment`,
        `https://other.invalid${run}/transcript?after=0&count=1`, `${run}/transcript/download`,
        `${run}/model-calls?after=0&count=50`,
    ]) assert.deepEqual(await send(path, 'GET', path), { status: 400 }, path);
    assert.deepEqual(await send('post', 'POST', `${run}/transcript?after=0&count=50`, {}), { status: 400 });
    assert.equal(calls.length, before);
    assert.ok(calls.every(c => c.options.credentials === 'same-origin' && c.options.mode === 'same-origin'
        && c.options.cache === 'no-store' && c.options.redirect === 'error'));
});
