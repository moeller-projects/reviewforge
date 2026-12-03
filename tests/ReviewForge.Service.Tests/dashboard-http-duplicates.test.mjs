import { readFile } from 'node:fs/promises';
import assert from 'node:assert/strict';
import test from 'node:test';
const source = await readFile(new URL('../../src/ReviewForge.Service/wwwroot/dashboard-http.js', import.meta.url), 'utf8');
const { send } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const run = '/reviews/01234567-89ab-cdef-0123-456789abcdef';

test('duplicate actions allow only exact POST routes and obtain fresh CSRF tokens', async () => {
    const calls = [];
    let tokens = 0;
    globalThis.fetch = async (path, options) => {
        calls.push({ path, options });
        return { ok: true, status: 200, json: async () => path === '/dashboard/session'
            ? { token: `csrf-${++tokens}` } : { accepted: true, errorCode: null } };
    };
    for (const action of ['check', 'override']) {
        const path = `${run}/duplicates/${action}`;
        assert.equal((await send(path, 'POST', path, { headSha: 'head', findingId: 'finding' })).status, 200);
    }
    const posts = calls.filter(c => c.options.method === 'POST');
    assert.equal(posts.length, 2);
    assert.equal(tokens, 2);
    assert.notEqual(posts[0].options.headers['X-CSRF-TOKEN'], posts[1].options.headers['X-CSRF-TOKEN']);
    const before = calls.length;
    for (const action of ['check', 'override']) {
        const path = `${run}/duplicates/${action}`;
        for (const method of ['GET', 'PUT', 'DELETE'])
            assert.deepEqual(await send(path, method, path, {}), { status: 400 });
        for (const invalid of [`${path}/`, `${path}?all=true`, `${path}\n`, path.replace('duplicates/', 'duplicates%2f')])
            assert.deepEqual(await send(invalid, 'POST', invalid, {}), { status: 400 });
    }
    assert.deepEqual(await send('bad', 'POST', '/reviews/not-guid/duplicates/check', {}), { status: 400 });
    assert.equal(calls.length, before);
});
