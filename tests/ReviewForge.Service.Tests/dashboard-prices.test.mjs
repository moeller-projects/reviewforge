import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
const source = await readFile(new URL('../../src/ReviewForge.Service/wwwroot/dashboard-prices.js', import.meta.url), 'utf8');
const { create } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const key = 'reviewforge.token-prices.v1';
const model = (input = 2, output = 8) => ({ cost: { input, output }, modalities: { output: ['text'] } });
function fixture(saved) {
    const values = new Map(saved === undefined ? [] : [[key, saved]]), calls = [];
    Object.defineProperty(globalThis, 'localStorage', { configurable: true, writable: true, value: {
        getItem: k => values.get(k) ?? null, setItem: (k, v) => values.set(k, v)
    } });
    globalThis.fetch = async (url, options) => {
        calls.push({ url, options });
        return new Response(JSON.stringify({ openai: { env: ['DO_NOT_PERSIST'], models: {
            'gpt-test': model(), 'free-model': model(0, 0), 'bad-rate': model(-1, 2),
            'bad-string': model('1', 2), 'image-only': { cost: { input: 1, output: 2 }, modalities: { output: ['image'] } },
            '<unsafe>': model(), 'no-price': { modalities: { output: ['text'] } }
        } }, unrelated: { models: { other: model() } } }));
    };
    return { values, calls };
}
test('loads bounded OpenAI text prices only on request, without credentials or referrer', async () => {
    const f = fixture(), picker = create();
    assert.deepEqual(picker.read().models, []); assert.equal(f.calls.length, 0);
    const state = await picker.refresh();
    assert.deepEqual(state.models.map(m => m.id), ['free-model', 'gpt-test']);
    assert.equal(state.models[0].input, 0); assert.ok(Date.parse(state.fetchedAt));
    assert.equal(f.calls[0].url, 'https://models.dev/api.json');
    assert.equal(f.calls[0].options.credentials, 'omit');
    assert.equal(f.calls[0].options.referrerPolicy, 'no-referrer');
    assert.equal(f.calls[0].options.redirect, 'error');
    assert.equal(f.calls[0].options.cache, 'no-store');
    assert.ok(f.calls[0].options.signal instanceof AbortSignal);
    assert.ok(!f.values.get(key).includes('DO_NOT_PERSIST'));
    picker.dispose();
});
test('selection and cached prices survive a new picker without a fetch, and explicit refresh reprices the same model', async () => {
    const f = fixture(), first = create(); await first.refresh(); first.select('gpt-test'); first.dispose();
    const second = create();
    assert.equal(second.read().selected, 'gpt-test'); assert.equal(f.calls.length, 1);
    globalThis.fetch = async () => new Response(JSON.stringify({ openai: { models: { 'gpt-test': model(3, 9) } } }));
    const updated = await second.refresh();
    assert.equal(updated.selected, 'gpt-test'); assert.equal(updated.models[0].input, 3);
    assert.equal(updated.models[0].output, 9);
    second.select(''); assert.equal(create().read().selected, '');
    second.dispose();
});
test('failed refresh keeps cached selection, rates and fetched timestamp with a visible warning', async () => {
    const f = fixture(), picker = create(); await picker.refresh(); const before = picker.select('gpt-test');
    for (const fail of [async () => { throw Error('private failure'); }, async () => new Response('{}', { status: 503 }),
        async () => new Response('not json'), async () => new Response('{}'),
        async () => ({ ok: true, headers: new Headers({ 'Content-Length': '20000000' }), text: () => { throw Error('must not read'); } })]) {
        globalThis.fetch = fail;
        const result = await picker.refresh();
        assert.equal(result.selected, before.selected); assert.equal(result.fetchedAt, before.fetchedAt);
        assert.deepEqual(result.models, before.models); assert.match(result.warning, /cached/i);
        assert.ok(!result.warning.includes('private'));
    }
    assert.equal(JSON.parse(f.values.get(key)).selected, 'gpt-test'); picker.dispose();
});
test('missing refreshed model clears the saved selection rather than silently substituting another', async () => {
    const f = fixture(), picker = create(); await picker.refresh(); picker.select('gpt-test');
    globalThis.fetch = async () => new Response(JSON.stringify({ openai: { models: { 'new-model': model() } } }));
    const updated = await picker.refresh(); assert.equal(updated.selected, ''); assert.match(updated.warning, /no longer/i);
    assert.equal(JSON.parse(f.values.get(key)).selected, ''); picker.dispose();
});
test('invalid, oversized, unversioned or malformed browser data is ignored', () => {
    const valid = { version: 1, selected: 'gpt-test', fetchedAt: '2026-01-01T00:00:00.000Z', models: [{ id: 'gpt-test', input: 2, output: 8 }] };
    for (const bad of ['{', 'x'.repeat(25000), JSON.stringify({ ...valid, version: 2 }),
        JSON.stringify({ ...valid, models: [{ id: '<script>', input: 1, output: 2 }] }),
        JSON.stringify({ ...valid, models: [{ id: 'gpt-test', input: -1, output: 2 }] }),
        JSON.stringify({ ...valid, fetchedAt: 'not a date' }), JSON.stringify({ ...valid, models: [valid.models[0], valid.models[0]] })]) {
        fixture(bad); const picker = create(); assert.equal(picker.read().selected, ''); assert.deepEqual(picker.read().models, []); picker.dispose();
    }
});
test('storage denial does not block in-memory model selection and pricing', async () => {
    fixture(); Object.defineProperty(globalThis, 'localStorage', { configurable: true, get() { throw Error('blocked'); } });
    const picker = create(); await picker.refresh(); const selected = picker.select('gpt-test');
    assert.equal(selected.selected, 'gpt-test'); assert.match(selected.warning, /storage/i); picker.dispose();
});
test('oversized chunked responses are canceled before parsing or caching', async () => {
    const f = fixture(); let canceled = false, released = false;
    globalThis.fetch = async () => ({ ok: true, headers: new Headers(), body: { getReader: () => ({
        read: async () => ({ done: false, value: { byteLength: 16 * 1024 * 1024 + 1 } }),
        cancel: async () => { canceled = true; }, releaseLock: () => { released = true; }
    }) } });
    const picker = create(), state = await picker.refresh();
    assert.equal(canceled, true); assert.equal(released, true);
    assert.deepEqual(state.models, []); assert.match(state.warning, /could not load/i);
    assert.equal(f.values.size, 0); picker.dispose();
});
test('disposed fetches cannot overwrite browser preferences or update a retired picker', async () => {
    const f = fixture(); let complete;
    globalThis.fetch = () => new Promise(resolve => { complete = resolve; });
    const picker = create(), pending = picker.refresh(); picker.dispose();
    complete(new Response(JSON.stringify({ openai: { models: { 'gpt-test': model() } } })));
    assert.equal(await pending, null); assert.equal(f.values.size, 0);
    assert.equal(picker.select('gpt-test'), null); assert.equal(picker.read(), null);
});
