import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
const source = await readFile(new URL('../../src/ReviewForge.Service/wwwroot/dashboard-agent-trace.js', import.meta.url), 'utf8');
const { attach, parseTrace } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const run = 'a1111111-b111-c111-d111-e11111111111', pass = '22222222-2222-2222-2222-222222222222';
const stage = 'ExecuteReasoning', kind = 'ReviewDraft';
const trace = () => ({ schemaVersion: 1, historyCoverage: 'retained-session-history', runId: run, passId: pass,
    runKind: kind, stage, profile: 'Review', startedAtUtc: '2026-01-01T00:00:00Z', endedAtUtc: '2026-01-01T00:00:01Z',
    outcome: 'returned', truncated: false, omittedContentCount: 0, redactionsApplied: false,
    messages: [{ role: 'assistant', contents: [{ kind: 'tool-call', text: '{"path":"file.cs"}', callId: 'call-1', name: 'read_file' }] },
        { role: 'tool', contents: [{ kind: 'tool-result', text: '<script>private source</script>', callId: 'call-1' }] }] });

// A text-only DOM double: HTML injection instead of textContent fails immediately.
class Element {
    constructor(tag, ownerDocument) { this.tagName = tag; this.ownerDocument = ownerDocument; this.children = []; this.handlers = {}; }
    append(...children) { this.children.push(...children); }
    replaceChildren(...children) { this.children = children; this.text = ''; }
    set textContent(value) { this.text = String(value); this.children = []; }
    get textContent() { return (this.text ?? '') + this.children.map(c => c.textContent).join(''); }
    set innerHTML(_) { throw Error('HTML must never be evaluated'); }
    setAttribute(name, value) { (this.attributes ??= {})[name] = String(value); }
    addEventListener(name, fn) { this.handlers[name] = fn; }
    removeEventListener(name) { delete this.handlers[name]; }
    all(tag) { return this.children.flatMap(c => [...(c.tagName === tag ? [c] : []), ...c.all(tag)]); }
}
const settle = () => new Promise(resolve => setImmediate(resolve));
const response = (value, status = 200) => new Response(JSON.stringify(value), { status });
function fixture(fetcher = async () => response({ state: 'available', trace: trace() })) {
    const doc = { createElement: tag => new Element(tag, doc) }, root = new Element('section', doc);
    const status = new Element('p', doc), output = new Element('div', doc), find = new Element('button', doc), calls = [];
    root.querySelector = s => ({ '[data-trace-status]': status, '[data-trace-output]': output, '[data-trace-find]': find })[s];
    const controller = attach(root, run, stage, kind, (...args) => { calls.push(args); return fetcher(...args); });
    return { root, status, output, controller, find, calls };
}

test('accepts only bounded schema-v1 retained history matching the run, kind and agent stage', () => {
    const valid = trace();
    assert.deepEqual(parseTrace(JSON.stringify(valid), run.toUpperCase(), stage, kind), valid);
    for (const patch of [{ schemaVersion: 2 }, { historyCoverage: 'raw-session' }, { runId: pass }, { passId: 'bad' },
        { runKind: 'Resolve' }, { stage: 'VerifyFindings' }, { outcome: 'unknown' }, { startedAtUtc: 'bad' },
        { endedAtUtc: '2025-01-01T00:00:00Z' }, { truncated: null }, { redactionsApplied: 'false' },
        { omittedContentCount: -1 }, { profile: null }, { messages: null }])
        assert.equal(parseTrace(JSON.stringify({ ...valid, ...patch }), run, stage, kind), null);
    for (const messages of [Array(257).fill(valid.messages[0]), [{ role: 'assistant', contents: Array(1025).fill(valid.messages[0].contents[0]) }],
        [null], [{ role: 'custom', contents: [] }], [{ role: 'user', contents: null }],
        [{ role: 'user', contents: [null] }], [{ role: 'user', contents: [{ kind: 'raw-sdk', text: 'opaque' }] }],
        [{ role: 'user', contents: [{ kind: 'text', text: null }] }],
        [{ role: 'user', contents: [{ kind: 'text', text: 'x'.repeat(1024 * 1024 + 1) }] }],
        [{ role: 'user', contents: [{ kind: 'tool-call', text: '{}', name: 7 }] }]])
        assert.equal(parseTrace(JSON.stringify({ ...valid, messages }), run, stage, kind), null);
    for (const invalid of ['null', '[]', '{}', '{private-secret', ' '.repeat(8 * 1024 * 1024 + 1)])
        assert.equal(parseTrace(invalid, run, stage, kind), null);
});

test('opening automatically fetches a run-scoped endpoint using same-origin authentication and no cache', async () => {
    const f = fixture();
    await settle();
    assert.equal(f.calls.length, 1);
    assert.equal(f.calls[0][0], `/reviews/${run}/agent-trace/${stage}`);
    assert.equal(f.calls[0][1].credentials, 'same-origin');
    assert.equal(f.calls[0][1].cache, 'no-store');
    assert.equal(f.calls[0][1].redirect, 'error');
    assert.equal(f.calls[0][1].headers.Accept, 'application/json');
    assert.equal(f.root.attributes['aria-busy'], 'false');
    assert.match(f.status.textContent, /2 messages/);
    assert.match(f.output.textContent, new RegExp(pass));
    assert.match(f.output.textContent, /returned/);
    assert.equal(f.output.all('code')[1].textContent, '<script>private source</script>');
    assert.equal(f.output.all('script').length, 0);
    assert.doesNotMatch(f.output.textContent, /Result unavailable/);
    await f.find.handlers.click();
    assert.equal(f.calls.length, 2);
    f.controller.dispose();
    assert.equal(f.output.textContent, '');
    assert.deepEqual(f.find.handlers, {});
});

test('retains chronological readable messages and collapses technical payloads and pass identifiers', async () => {
    const value = trace();
    const prompt = '  Inspect this file.\n<img src=x onerror=alert(1)>\nKeep whitespace.  ';
    value.messages = [
        { role: 'system', contents: [{ kind: 'text', text: 'Retained system message' }] },
        { role: 'user', contents: [{ kind: 'text', text: prompt }] },
        { role: 'assistant', contents: [{ kind: 'text', text: 'I will inspect the file.' },
            value.messages[0].contents[0], { kind: 'reasoning-summary', text: 'Provider summary' }] },
        value.messages[1], { role: 'unsupported', contents: [] }
    ];
    const f = fixture(async () => response({ state: 'available', trace: value }));
    await settle();
    const messages = f.output.all('ol')[0];
    assert.equal(messages.attributes['aria-label'], 'Recorded agent conversation');
    assert.deepEqual(messages.children.map(b => b.attributes['data-role']), ['system', 'user', 'assistant', 'tool', 'unsupported']);
    assert.equal(messages.children[1].all('p')[0].textContent, prompt);
    assert.match(messages.children[2].all('summary')[0].textContent, /Tool call.*read_file/);
    assert.match(messages.children[2].all('summary')[1].textContent, /Reasoning summary.*provider-exposed/);
    assert.ok(f.output.all('details').every(d => !d.attributes?.open));
    assert.match(f.output.textContent, /Pass details/);
    assert.match(messages.children[4].textContent, /No retained content/);
    const scroll = f.output.all('div').find(e => e.className === 'snippet-body');
    assert.equal(scroll.tabIndex, 0);
    assert.equal(scroll.attributes.role, 'region');
    assert.equal(f.output.all('img').length, 0);
    assert.equal(f.output.all('textarea').length, 0);
    f.controller.dispose();
});

test('truncation, redaction and missing tool results remain explicit without inferring completion', async () => {
    const value = trace();
    value.truncated = true; value.omittedContentCount = 3; value.redactionsApplied = true; value.outcome = 'failed';
    value.messages.pop();
    const f = fixture(async () => response({ state: 'available', trace: value }));
    await settle();
    assert.match(f.output.textContent, /Truncated/);
    assert.match(f.output.textContent, /at least 3/);
    assert.match(f.output.textContent, /Redactions applied/);
    assert.match(f.output.textContent, /Result unavailable/);
    assert.match(f.output.textContent, /failed/);
    f.controller.dispose();
    const empty = fixture(async () => response({ state: 'available', trace: { ...trace(), messages: [] } }));
    await settle();
    assert.match(empty.output.textContent, /No retained messages/);
    empty.controller.dispose();
});

test('disabled, absent, expired authentication, throttling and failures give safe actionable states', async () => {
    for (const [result, expected] of [
        [() => response({ state: 'disabled' }), /disabled.*AgentTrace:Enabled/i],
        [() => response({ state: 'not-found' }), /No retained trace.*Refresh/i],
        [() => response({}, 401), /session.*sign in/i],
        [() => response({}, 404), /run.*no longer available/i],
        [() => response({}, 429), /Too many requests.*Refresh/i],
        [() => response({}, 503), /Could not load.*Refresh/i],
        [() => response({ state: 'available', trace: { ...trace(), runId: pass } }), /Could not load/i],
        [() => { throw Error('private-error'); }, /Could not load/i]
    ]) {
        const f = fixture(result);
        await settle();
        assert.match(f.status.textContent, expected);
        assert.equal(f.output.textContent, '');
        assert.doesNotMatch(f.status.textContent, /private-error/);
        assert.equal(f.root.attributes['aria-busy'], 'false');
        f.controller.dispose();
    }
});

test('bounds streamed responses even without a content-length header', async () => {
    for (const result of [
        () => new Response(JSON.stringify({ state: 'available', trace: trace() }),
            { headers: { 'Content-Length': String(8 * 1024 * 1024 + 1025) } }),
        () => new Response(JSON.stringify({ state: 'available', trace: trace() }) + ' '.repeat(8 * 1024 * 1024 + 1025)),
        () => new Response('{private-secret'),
        () => new Response(null)
    ]) {
        const f = fixture(result);
        await settle();
        assert.match(f.status.textContent, /Could not load/i);
        assert.equal(f.output.textContent, '');
        f.controller.dispose();
    }
});

test('refresh and disposal abort old reads and ignore even uncancellable late responses', async () => {
    for (const action of ['refresh', 'dispose']) {
        let complete, calls = 0;
        const f = fixture(() => ++calls === 1 ? new Promise(resolve => { complete = resolve; })
            : response({ state: 'available', trace: { ...trace(), messages: [] } }));
        assert.equal(f.root.attributes['aria-busy'], 'true');
        if (action === 'refresh') await f.find.handlers.click();
        else f.controller.dispose();
        assert.equal(f.calls[0][1].signal.aborted, true);
        const before = f.output.textContent;
        complete(response({ state: 'available', trace: trace() }));
        await settle();
        assert.equal(f.output.textContent, before);
        f.controller.dispose();
    }
});
