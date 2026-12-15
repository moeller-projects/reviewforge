import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
const source = await readFile(new URL('../../src/ReviewForge.Service/wwwroot/dashboard-agent-trace.js', import.meta.url), 'utf8');
const { attach, parseTrace, createTraceBrowser } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const run = 'a1111111-b111-c111-d111-e11111111111', pass = '22222222-2222-2222-2222-222222222222';
const stage = 'ExecuteReasoning', kind = 'ReviewDraft';
const trace = () => ({ schemaVersion: 1, historyCoverage: 'retained-session-history', runId: run, passId: pass,
    runKind: kind, stage, profile: 'Review', startedAtUtc: '2026-01-01T00:00:00Z', endedAtUtc: '2026-01-01T00:00:01Z',
    outcome: 'returned', truncated: false, omittedContentCount: 0, redactionsApplied: false,
    messages: [{ role: 'assistant', contents: [{ kind: 'tool-call', text: '{"path":"file.cs"}', callId: 'call-1', name: 'read_file' }] },
        { role: 'tool', contents: [{ kind: 'tool-result', text: '<script>private source</script>', callId: 'call-1' }] }] });

// A text-only DOM double: using HTML injection instead of textContent fails immediately.
class Element {
    constructor(tag, ownerDocument) { this.tagName = tag; this.ownerDocument = ownerDocument; this.children = []; this.handlers = {}; this.value = ''; }
    append(...children) { this.children.push(...children); }
    replaceChildren(...children) { this.children = children; this.text = ''; }
    set textContent(value) { this.text = String(value); this.children = []; }
    get textContent() { return (this.text ?? '') + this.children.map(c => c.textContent).join(''); }
    set innerHTML(_) { throw Error('HTML must never be evaluated'); }
    setAttribute(name, value) { (this.attributes ??= {})[name] = value; }
    addEventListener(name, fn) { this.handlers[name] = fn; }
    removeEventListener(name) { delete this.handlers[name]; }
    all(tag) { return this.children.flatMap(c => [...(c.tagName === tag ? [c] : []), ...c.all(tag)]); }
}
function fixture(browser) {
    const doc = { createElement: tag => new Element(tag, doc) }, root = new Element('section', doc);
    const input = new Element('input', doc), clear = new Element('button', doc), status = new Element('p', doc), output = new Element('div', doc);
    const connect = new Element('button', doc), find = new Element('button', doc), forget = new Element('button', doc);
    root.querySelector = s => ({ '[data-trace-file]': input, '[data-trace-clear]': clear,
        '[data-trace-status]': status, '[data-trace-output]': output, '[data-trace-connect]': connect,
        '[data-trace-find]': find, '[data-trace-forget]': forget })[s];
    const controller = attach(root, run, stage, kind, browser);
    const select = async value => { input.files = [new File([typeof value === 'string' ? value : JSON.stringify(value)], 'pass.json')]; await input.handlers.change(); };
    return { root, input, clear, status, output, controller, select, connect, find, forget };
}

test('reads only schema-v1 exports matching the run, kind and selected agent stage', () => {
    const valid = trace();
    assert.deepEqual(parseTrace(JSON.stringify(valid), run.toUpperCase(), stage, kind), valid);
    for (const patch of [{ schemaVersion: 2 }, { historyCoverage: 'raw-session' }, { runId: pass }, { passId: 'bad' },
        { runKind: 'Resolve' }, { stage: 'VerifyFindings' }, { stage: 'CompareFindings' }, { outcome: 'unknown' },
        { startedAtUtc: 'bad' }, { endedAtUtc: '2025-01-01T00:00:00Z' }, { truncated: null },
        { redactionsApplied: 'false' }, { omittedContentCount: -1 }, { profile: null }, { messages: null }]) {
        assert.equal(parseTrace(JSON.stringify({ ...valid, ...patch }), run, stage, kind), null);
    }
    for (const invalid of ['null', '[]', '{}', '{private-secret']) assert.equal(parseTrace(invalid, run, stage, kind), null);
});

test('bounds untrusted message/content traversal and rejects malformed content', () => {
    const valid = trace();
    for (const messages of [Array(257).fill(valid.messages[0]), [{ role: 'assistant', contents: Array(1025).fill(valid.messages[0].contents[0]) }],
        [null], [{ role: 'custom', contents: [] }], [{ role: 'user', contents: null }],
        [{ role: 'user', contents: [null] }], [{ role: 'user', contents: [{ kind: 'raw-sdk', text: 'opaque' }] }],
        [{ role: 'user', contents: [{ kind: 'text', text: null }] }],
        [{ role: 'user', contents: [{ kind: 'text', text: 'x'.repeat(1024 * 1024 + 1) }] }],
        [{ role: 'user', contents: [{ kind: 'tool-call', text: '{}', name: 7 }] }]]) {
        assert.equal(parseTrace(JSON.stringify({ ...valid, messages }), run, stage, kind), null);
    }
    assert.equal(parseTrace(' '.repeat(8 * 1024 * 1024 + 1), run, stage, kind), null);
});

test('explicit selection renders metadata and chronological plain-text content without network or storage', async () => {
    const f = fixture();
    assert.equal(f.output.textContent, '');
    const oldFetch = globalThis.fetch;
    globalThis.fetch = () => { throw Error('trace files must not be sent over the network'); };
    try {
        await f.select(trace());
        assert.match(f.status.textContent, /2 messages/);
        assert.match(f.output.textContent, new RegExp(pass));
        assert.match(f.output.textContent, /returned/);
        assert.match(f.output.textContent, /read_file/);
        assert.match(f.output.textContent, /call-1/);
        assert.equal(f.output.all('code')[1].textContent, '<script>private source</script>');
        assert.equal(f.output.all('script').length, 0);
        assert.equal(f.output.all('details').length, 2);
        const scroll = f.output.all('div').find(e => e.className === 'snippet-body');
        assert.equal(scroll.tabIndex, 0); assert.equal(scroll.attributes.role, 'region');
        assert.match(scroll.attributes['aria-label'], /Trace content/);
        assert.doesNotMatch(f.output.textContent, /Result unavailable/);
        f.clear.handlers.click();
        assert.equal(f.output.textContent, ''); assert.equal(f.input.value, '');
        assert.match(f.status.textContent, /cleared/i);
    } finally { globalThis.fetch = oldFetch; f.controller.dispose(); }
});

test('renders a read-only chat with visible text bubbles and expandable tool and reasoning payloads', async () => {
    const f = fixture(), value = trace();
    const prompt = '  Inspect this file.\n<img src=x onerror=alert(1)>\nKeep whitespace.  ';
    value.messages = [
        { role: 'system', contents: [{ kind: 'text', text: 'Retained system message' }] },
        { role: 'user', contents: [{ kind: 'text', text: prompt }] },
        { role: 'assistant', contents: [{ kind: 'text', text: 'I will inspect the file.' },
            value.messages[0].contents[0], { kind: 'reasoning-summary', text: 'Provider summary' }] },
        value.messages[1],
        { role: 'assistant', contents: [{ kind: 'text', text: 'Review complete.' }] },
        { role: 'unsupported', contents: [] }
    ];
    await f.select(value);
    const conversation = f.output.all('ol')[0], bubbles = conversation.children;
    assert.equal(conversation.attributes['aria-label'], 'Recorded agent conversation');
    assert.deepEqual(bubbles.map(b => b.attributes['data-role']), ['system', 'user', 'assistant', 'tool', 'assistant', 'unsupported']);
    assert.ok(bubbles.every(b => b.className.includes('agent-trace-message')));
    assert.equal(bubbles[1].all('strong')[0].textContent, 'User');
    assert.equal(bubbles[2].all('strong')[0].textContent, 'Assistant');
    assert.equal(bubbles[3].all('strong')[0].textContent, 'Tool');
    assert.equal(bubbles[1].children.find(e => e.className === 'agent-trace-text').textContent, prompt);
    assert.equal(bubbles[2].children.find(e => e.className === 'agent-trace-text').textContent, 'I will inspect the file.');
    assert.equal(bubbles[1].all('details').length, 0);
    const payloads = bubbles[2].all('details');
    assert.equal(payloads.length, 2);
    assert.match(payloads[0].all('summary')[0].textContent, /Tool call.*read_file.*call-1/);
    assert.match(payloads[1].all('summary')[0].textContent, /Reasoning summary.*provider-exposed/);
    assert.ok(payloads.every(d => !d.attributes?.open));
    assert.match(bubbles[5].textContent, /No retained content/);
    assert.equal(f.output.all('img').length, 0); assert.equal(f.output.all('textarea').length, 0);
    f.controller.dispose();
});

test('shows truncation, redaction, empty history and unmatched tool results without inferring completion', async () => {
    const f = fixture(), value = trace();
    value.truncated = true; value.omittedContentCount = 3; value.redactionsApplied = true; value.outcome = 'failed';
    value.messages.pop();
    value.messages[0].contents.push({ kind: 'reasoning-summary', text: 'Provider summary' }, { kind: 'unsupported', text: '[unsupported content]' });
    await f.select(value);
    assert.match(f.output.textContent, /Truncated/); assert.match(f.output.textContent, /at least 3/);
    assert.match(f.output.textContent, /Redactions applied/); assert.match(f.output.textContent, /Result unavailable/);
    assert.match(f.output.textContent, /Provider summary/); assert.match(f.output.textContent, /failed/);
    await f.select({ ...trace(), messages: [] });
    assert.match(f.output.textContent, /No retained messages/);
    f.controller.dispose();
});

test('invalid, oversized or unreadable files clear old content and show only a safe error', async () => {
    const f = fixture();
    for (const file of [new File(['{private-secret'], 'bad.json'), { size: 8 * 1024 * 1024 + 1, text: () => { throw Error('must not read'); } },
        { size: 1, text: async () => { throw Error('private-error'); } }, new File([JSON.stringify({ ...trace(), runId: pass })], 'other.json')]) {
        await f.select(trace());
        f.input.files = [file]; await f.input.handlers.change();
        assert.equal(f.output.textContent, ''); assert.match(f.status.textContent, /Could not open trace/);
        assert.doesNotMatch(f.status.textContent, /private-/);
    }
    f.input.files = []; await f.input.handlers.change();
    f.controller.dispose();
});

test('replacement, clear and disposal retire pending reads and remove sensitive DOM and listeners', async () => {
    for (const action of ['replace', 'clear', 'dispose']) {
        const f = fixture(); let complete;
        f.input.files = [{ size: 1, text: () => new Promise(resolve => { complete = resolve; }) }];
        const pending = f.input.handlers.change();
        if (action === 'replace') await f.select({ ...trace(), messages: [] });
        else if (action === 'clear') f.clear.handlers.click();
        else f.controller.dispose();
        const before = f.output.textContent;
        complete(JSON.stringify(trace())); await pending;
        assert.equal(f.output.textContent, before);
        f.controller.dispose();
        assert.equal(f.output.textContent, '');
        assert.deepEqual(f.input.handlers, {}); assert.deepEqual(f.clear.handlers, {});
        assert.deepEqual(f.connect.handlers, {}); assert.deepEqual(f.find.handlers, {}); assert.deepEqual(f.forget.handlers, {});
    }
});

function directoryFixture(values = [trace()]) {
    const calls = [], files = values.map(value => exported(value));
    const directory = { async *values() { yield* files; } };
    const root = {
        queryPermission: async options => { calls.push(['permission', options]); return 'granted'; },
        getDirectoryHandle: async (name, options) => {
            calls.push(['directory', name, options]);
            assert.equal(name, run.replaceAll('-', '')); assert.deepEqual(options, { create: false });
            return directory;
        }
    };
    const browser = createTraceBrowser(async options => { calls.push(['picker', options]); return root; });
    return { browser, root, files, calls };
}
function exported(value) {
    return { kind: 'file', name: value.passId.replaceAll('-', '') + '.json',
        getFile: async () => new File([JSON.stringify(value)], 'pass.json') };
}

test('folder access is explicit and read-only; discovery searches only the originating run directory', async () => {
    const f = directoryFixture();
    assert.equal(f.browser.connected, false);
    assert.equal((await f.browser.find(run, stage, kind)).state, 'need-folder');
    assert.deepEqual(f.calls, []);
    assert.equal(await f.browser.connect(), 'connected');
    assert.deepEqual(f.calls[0], ['picker', { mode: 'read' }]);
    const result = await f.browser.find(run, stage, kind);
    assert.equal(result.state, 'matched'); assert.equal(result.matches, 1);
    assert.deepEqual(result.trace, trace());
    assert.deepEqual(f.calls[1], ['permission', { mode: 'read' }]);
    assert.equal(f.calls[2][1], run.replaceAll('-', ''));
    f.browser.forget(); assert.equal(f.browser.connected, false);
    assert.equal((await f.browser.find(run, stage, kind)).state, 'need-folder');
});

test('best match is newest started pass, then end time and pass ID, never a preferred outcome', async () => {
    const second = '33333333-3333-3333-3333-333333333333';
    const third = '44444444-4444-4444-4444-444444444444';
    const latest = { ...trace(), passId: second, startedAtUtc: '2026-01-02T00:00:00Z', endedAtUtc: '2026-01-02T00:00:01Z', outcome: 'failed' };
    const f = directoryFixture([latest, trace(), { ...latest, passId: '55555555-5555-5555-5555-555555555555', stage: 'VerifyFindings', endedAtUtc: '2026-02-01T00:00:00Z' }]);
    await f.browser.connect();
    let result = await f.browser.find(run.toUpperCase(), stage, kind);
    assert.equal(result.trace.passId, second); assert.equal(result.trace.outcome, 'failed'); assert.equal(result.matches, 2);
    f.files.unshift(exported({ ...latest, passId: third, endedAtUtc: '2026-01-02T00:00:02Z' }));
    result = await f.browser.find(run, stage, kind); assert.equal(result.trace.passId, third);
    f.files[f.files.findIndex(file => file.name === second.replaceAll('-', '') + '.json')] = exported({ ...latest, endedAtUtc: '2026-01-02T00:00:02Z' });
    result = await f.browser.find(run, stage, kind); assert.equal(result.trace.passId, third);
});

test('automatic selection ignores other runs/kinds/stages, malformed exports and unrelated entries', async () => {
    const f = directoryFixture([{ ...trace(), runId: pass }, { ...trace(), runKind: 'Resolve' },
        { ...trace(), stage: 'VerifyFindings' }, { ...trace(), schemaVersion: 2 }]);
    f.files.push({ kind: 'directory', name: 'nested' }, { kind: 'file', name: 'secrets.json', getFile: () => { throw Error('must not read'); } },
        { ...exported(trace()), name: '33333333333333333333333333333333.json' });
    await f.browser.connect();
    const result = await f.browser.find(run, stage, kind);
    assert.equal(result.state, 'no-match'); assert.equal(result.trace, undefined);
    const before = f.calls.length;
    assert.equal((await f.browser.find('../escape', stage, kind)).state, 'invalid-context');
    assert.equal((await f.browser.find(run, 'FetchPrContext', kind)).state, 'invalid-context');
    assert.equal(f.calls.length, before);
});

test('permissions, missing directories, unsupported pickers and failures produce safe explicit states', async () => {
    const unsupported = createTraceBrowser(null);
    assert.equal(unsupported.supported, false); assert.equal(await unsupported.connect(), 'unsupported');
    for (const [name, expected] of [['AbortError', 'cancelled'], ['NotAllowedError', 'permission'], ['Error', 'unavailable']]) {
        const browser = createTraceBrowser(async () => { throw new DOMException('private-secret', name); });
        assert.equal(await browser.connect(), expected); assert.equal(browser.connected, false);
    }
    const f = directoryFixture(); await f.browser.connect();
    f.root.queryPermission = async () => 'prompt';
    assert.equal((await f.browser.find(run, stage, kind)).state, 'permission');
    f.root.queryPermission = async () => 'granted';
    for (const [name, expected] of [['NotFoundError', 'not-found'], ['NotAllowedError', 'permission'], ['Error', 'unavailable']]) {
        f.root.getDirectoryHandle = async () => { throw new DOMException('private-secret', name); };
        const result = await f.browser.find(run, stage, kind);
        assert.equal(result.state, expected); assert.ok(!JSON.stringify(result).includes('private-secret'));
    }
});

test('scan limits never return an arbitrary partial best match and oversized/unreadable files are reported', async () => {
    const f = directoryFixture(); await f.browser.connect();
    f.files.push({ ...exported(trace()), getFile: async () => ({ size: 8 * 1024 * 1024 + 1, text: () => { throw Error('must not read'); } }) },
        { ...exported(trace()), getFile: async () => { throw Error('private-error'); } });
    let result = await f.browser.find(run, stage, kind);
    assert.equal(result.state, 'matched'); assert.equal(result.skipped, 2);
    f.files.splice(0, f.files.length, exported(trace()), ...Array.from({ length: 512 }, () => ({ kind: 'directory', name: 'ignored' })));
    result = await f.browser.find(run, stage, kind);
    assert.equal(result.state, 'limit'); assert.equal(result.trace, undefined);
    f.files.splice(0, f.files.length, ...Array.from({ length: 5 }, () => ({ ...exported(trace()),
        getFile: async () => ({ size: 8 * 1024 * 1024, text: async () => JSON.stringify(trace()) }) })));
    result = await f.browser.find(run, stage, kind);
    assert.equal(result.state, 'limit'); assert.equal(result.trace, undefined);
});

test('forgetting or cancelling retires in-flight discovery and late folder permissions', async () => {
    const f = directoryFixture(); await f.browser.connect(); let complete;
    let reading;
    const started = new Promise(resolve => { reading = resolve; });
    f.files[0].getFile = async () => ({ size: 1, text: () => { reading(); return new Promise(resolve => { complete = resolve; }); } });
    const pending = f.browser.find(run, stage, kind); await started;
    f.browser.forget(); complete(JSON.stringify(trace()));
    assert.equal((await pending).state, 'cancelled');
    let choose;
    const browser = createTraceBrowser(() => new Promise(resolve => { choose = resolve; })), abort = new AbortController();
    const connecting = browser.connect(abort.signal); abort.abort(); choose(f.root);
    assert.equal(await connecting, 'cancelled'); assert.equal(browser.connected, false);
});

test('a remembered folder automatically loads the best match in later modals without another picker', async () => {
    const d = directoryFixture(), first = fixture(d.browser), searches = [];
    const find = d.browser.find;
    d.browser.find = (...args) => { const result = find(...args); searches.push(result); return result; };
    await first.connect.handlers.click();
    assert.match(first.status.textContent, /newest.*1 matching pass/i);
    first.controller.dispose();
    assert.equal(d.browser.connected, true);
    const second = fixture(d.browser);
    await searches.at(-1);
    assert.match(second.output.textContent, new RegExp(pass));
    assert.equal(d.calls.filter(c => c[0] === 'picker').length, 1);
    second.forget.handlers.click();
    assert.equal(d.browser.connected, false); assert.equal(second.output.textContent, '');
    second.controller.dispose();
});

test('clear, disposal and manual selection retire automatic matches without late DOM updates', async () => {
    for (const action of ['clear', 'dispose', 'manual']) {
        const d = directoryFixture(); await d.browser.connect();
        let complete, reading;
        const started = new Promise(resolve => { reading = resolve; });
        d.files[0].getFile = async () => ({ size: 1, text: () => { reading(); return new Promise(resolve => { complete = resolve; }); } });
        const find = d.browser.find, searches = [];
        d.browser.find = (...args) => { const result = find(...args); searches.push(result); return result; };
        const f = fixture(d.browser); await started;
        if (action === 'clear') f.clear.handlers.click();
        else if (action === 'dispose') f.controller.dispose();
        else await f.select({ ...trace(), messages: [{ role: 'user', contents: [{ kind: 'text', text: 'Manual selection kept' }] }] });
        const before = f.output.textContent;
        complete(JSON.stringify(trace())); await searches[0];
        assert.equal(f.output.textContent, before);
        if (action === 'manual') assert.match(f.output.textContent, /Manual selection kept/);
        f.controller.dispose();
    }
});

test('directory errors stay content-free and folder controls preserve the manual picker', async () => {
    const f = fixture(createTraceBrowser(null));
    assert.match(f.status.textContent, /not supported/);
    await f.connect.handlers.click(); assert.match(f.status.textContent, /not supported/);
    await f.find.handlers.click(); assert.match(f.status.textContent, /folder/i);
    await f.select(trace()); assert.match(f.output.textContent, new RegExp(pass));
    f.controller.dispose();
});
