// Local files only: trace content never crosses interop, fetch, storage or a server endpoint.
const maxBytes = 8 * 1024 * 1024;
const stages = new Set(['ExecuteReasoning', 'VerifyFindings', 'TriageComments', 'ApplyFixes']);
const roles = new Set(['system', 'user', 'assistant', 'tool', 'unsupported']);
const kinds = new Set(['text', 'reasoning-summary', 'tool-call', 'tool-result', 'unsupported']);
const guid = value => typeof value === 'string' && /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i.test(value);
const text = (value, limit = 16400) => typeof value === 'string' && value.length <= limit;

export function parseTrace(json, runId, stage, runKind) {
    if (json.length > maxBytes) return null;
    let trace;
    try { trace = JSON.parse(json); } catch { return null; }
    if (!trace || trace.schemaVersion !== 1 || trace.historyCoverage !== 'retained-session-history'
        || !guid(trace.runId) || trace.runId.toLowerCase() !== runId.toLowerCase() || !guid(trace.passId)
        || !stages.has(stage) || trace.stage !== stage || trace.runKind !== runKind || !text(trace.profile, 128)
        || !['returned', 'failed', 'cancelled'].includes(trace.outcome)
        || !text(trace.startedAtUtc, 64) || !text(trace.endedAtUtc, 64)
        || !Number.isFinite(Date.parse(trace.startedAtUtc)) || !Number.isFinite(Date.parse(trace.endedAtUtc))
        || Date.parse(trace.endedAtUtc) < Date.parse(trace.startedAtUtc)
        || typeof trace.truncated !== 'boolean' || typeof trace.redactionsApplied !== 'boolean'
        || !Number.isSafeInteger(trace.omittedContentCount) || trace.omittedContentCount < 0
        || !Array.isArray(trace.messages) || trace.messages.length > 256) return null;
    let count = 0;
    for (const message of trace.messages) {
        if (!message || !roles.has(message.role) || !Array.isArray(message.contents)) return null;
        count += message.contents.length;
        if (count > 1024) return null;
        for (const part of message.contents) {
            if (!part || !kinds.has(part.kind) || !text(part.text, 1024 * 1024)
                || (part.callId != null && !text(part.callId)) || (part.name != null && !text(part.name))) return null;
        }
    }
    return trace;
}

// One in-memory folder handle per page, shared by successive stage modals; no trace cache or writes.
export function createTraceBrowser(pickDirectory = globalThis.showDirectoryPicker?.bind(globalThis)) {
    let directory = null, version = 0;
    return {
        supported: typeof pickDirectory === 'function',
        get connected() { return directory !== null; },
        async connect(signal) {
            if (signal?.aborted) return 'cancelled';
            if (typeof pickDirectory !== 'function') return 'unsupported';
            const current = ++version;
            try {
                const selected = await pickDirectory({ mode: 'read' });
                if (signal?.aborted || current !== version) return 'cancelled';
                directory = selected;
                return 'connected';
            } catch (error) {
                return error?.name === 'AbortError' ? 'cancelled'
                    : error?.name === 'NotAllowedError' ? 'permission' : 'unavailable';
            }
        },
        forget() { directory = null; version++; },
        async find(runId, stage, runKind, signal) {
            if (!guid(runId) || !stages.has(stage)) return { state: 'invalid-context' };
            if (!directory) return { state: 'need-folder' };
            const root = directory, current = version;
            const cancelled = () => signal?.aborted || current !== version;
            let best, matches = 0, skipped = 0, entries = 0, bytes = 0;
            try {
                if (cancelled()) return { state: 'cancelled' };
                const permission = await root.queryPermission({ mode: 'read' });
                if (cancelled()) return { state: 'cancelled' };
                if (permission !== 'granted') return { state: 'permission' };
                const run = await root.getDirectoryHandle(runId.replaceAll('-', '').toLowerCase(), { create: false });
                if (cancelled()) return { state: 'cancelled' };
                // shortcut: large archived runs use manual selection; profile before raising these scan budgets.
                for await (const entry of run.values()) {
                    if (cancelled()) return { state: 'cancelled' };
                    if (++entries > 512) return { state: 'limit' };
                    if (entry.kind !== 'file' || !/^[0-9a-f]{32}\.json$/i.test(entry.name)) continue;
                    let candidate;
                    try {
                        const file = await entry.getFile();
                        if (cancelled()) return { state: 'cancelled' };
                        if (file.size > maxBytes) { skipped++; continue; }
                        bytes += file.size;
                        if (bytes > 32 * 1024 * 1024) return { state: 'limit' };
                        const json = await file.text();
                        if (cancelled()) return { state: 'cancelled' };
                        candidate = parseTrace(json, runId, stage, runKind);
                    } catch (error) {
                        if (cancelled()) return { state: 'cancelled' };
                        if (error?.name === 'NotAllowedError') return { state: 'permission' };
                        skipped++;
                        continue;
                    }
                    if (cancelled()) return { state: 'cancelled' };
                    if (!candidate || candidate.passId.replaceAll('-', '').toLowerCase() !== entry.name.slice(0, -5).toLowerCase()) continue;
                    matches++;
                    if (!best || newer(candidate, best)) best = candidate;
                }
                if (cancelled()) return { state: 'cancelled' };
                return best ? { state: 'matched', trace: best, matches, skipped } : { state: 'no-match', matches, skipped };
            } catch (error) {
                if (cancelled()) return { state: 'cancelled' };
                return { state: error?.name === 'NotFoundError' ? 'not-found'
                    : error?.name === 'NotAllowedError' ? 'permission' : 'unavailable' };
            }
        }
    };
}

function newer(candidate, previous) {
    const started = Date.parse(candidate.startedAtUtc) - Date.parse(previous.startedAtUtc);
    if (started !== 0) return started > 0;
    const ended = Date.parse(candidate.endedAtUtc) - Date.parse(previous.endedAtUtc);
    if (ended !== 0) return ended > 0;
    return candidate.passId.toLowerCase() > previous.passId.toLowerCase();
}

const traceBrowser = createTraceBrowser();

function renderTrace(document, trace) {
    const node = (tag, value, css) => {
        const element = document.createElement(tag);
        if (value !== undefined) element.textContent = value;
        if (css) element.className = css;
        return element;
    };
    const view = node('div');
    const metadata = node('dl', undefined, 'run-context-metadata');
    for (const [label, value] of [['Pass ID', trace.passId], ['Profile', trace.profile], ['Pass outcome', trace.outcome],
        ['Started (UTC)', new Date(trace.startedAtUtc).toISOString()], ['Ended (UTC)', new Date(trace.endedAtUtc).toISOString()]]) {
        metadata.append(node('dt', label), node('dd', value));
    }
    view.append(metadata);
    if (trace.truncated || trace.omittedContentCount > 0) {
        view.append(node('p', `Truncated history · at least ${trace.omittedContentCount} content omissions.`, 'notice'));
    }
    view.append(node('p', trace.redactionsApplied
        ? 'Redactions applied. Source and natural-language secrets may still remain.'
        : 'No redactions reported. This does not mean the content is free of secrets.', 'worklist-muted'));
    if (!trace.messages.length) view.append(node('p', 'No retained messages. This is not proof that the agent did not execute.'));
    const messages = node('ol', undefined, 'agent-trace-messages');
    messages.setAttribute('aria-label', 'Recorded agent conversation');
    const results = new Set(trace.messages.flatMap(m => m.contents).filter(p => p.kind === 'tool-result' && p.callId).map(p => p.callId));
    for (const [index, message] of trace.messages.entries()) {
        const item = node('li', undefined, 'agent-trace-message');
        item.setAttribute('data-role', message.role);
        const header = node('header', undefined, 'hstack');
        const role = { user: 'User', assistant: 'Assistant', tool: 'Tool', system: 'System', unsupported: 'Unsupported role' }[message.role];
        header.append(node('strong', role), node('span', `Message ${index + 1}`, 'worklist-muted'));
        item.append(header);
        if (!message.contents.length) item.append(node('p', 'No retained content.', 'worklist-muted'));
        for (const part of message.contents) {
            if (part.kind === 'text') {
                item.append(node('p', part.text, 'agent-trace-text'));
                continue;
            }
            const details = node('details');
            const label = { 'tool-call': 'Tool call', 'tool-result': 'Tool result',
                'reasoning-summary': 'Reasoning summary · provider-exposed', unsupported: 'Unsupported content' }[part.kind];
            details.append(node('summary', [label, part.name, part.callId && `Call ID: ${part.callId}`].filter(Boolean).join(' · ')));
            const panel = node('div', undefined, 'code-panel');
            panel.append(node('div', [part.kind, part.name, part.callId && `Call ID: ${part.callId}`].filter(Boolean).join(' · '), 'code-heading'));
            const body = node('div', undefined, 'snippet-body'), pre = node('pre', undefined, 'finding-snippet');
            body.tabIndex = 0;
            body.setAttribute('role', 'region');
            body.setAttribute('aria-label', `Trace content · ${part.kind}`);
            pre.append(node('code', part.text)); body.append(pre); panel.append(body); details.append(panel);
            item.append(details);
            if (part.kind === 'tool-call' && (!part.callId || !results.has(part.callId))) {
                item.append(node('p', 'Result unavailable in retained history.', 'worklist-muted'));
            }
        }
        messages.append(item);
    }
    view.append(messages);
    return view;
}

export function attach(root, runId, stage, runKind, browser = traceBrowser) {
    const input = root.querySelector('[data-trace-file]'), clear = root.querySelector('[data-trace-clear]');
    const status = root.querySelector('[data-trace-status]'), output = root.querySelector('[data-trace-output]');
    const connect = root.querySelector('[data-trace-connect]'), find = root.querySelector('[data-trace-find]'), forget = root.querySelector('[data-trace-forget]');
    const messages = {
        unsupported: 'Automatic folder access is not supported in this browser. Open a local JSON file instead.',
        'need-folder': 'Choose the root trace folder first, or open a local JSON file.',
        permission: 'Read access to the trace folder is unavailable. Choose the folder again or open JSON manually.',
        'not-found': 'No run directory was found. Choose the root trace folder containing run-ID folders, or open JSON manually.',
        'no-match': 'No valid export matches this run, kind and stage. Refresh after export, or open JSON manually.',
        limit: 'Automatic search limit reached (512 entries or 32 MiB). Open a pass JSON manually; no partial match was selected.',
        cancelled: 'Folder selection or search cancelled. Choose a folder, find again, or open JSON manually.',
        unavailable: 'Could not read the trace folder. Choose it again or open JSON manually.'
    };
    let disposed = false, revision = 0, pending;
    const current = operation => !disposed && operation.revision === revision;
    const begin = message => {
        pending?.abort(); pending = new AbortController(); revision++;
        output.replaceChildren(); status.textContent = message;
        return { revision, signal: pending.signal };
    };
    const reset = () => {
        pending?.abort(); revision++; input.value = ''; output.replaceChildren(); status.textContent = 'Local trace cleared.';
    };
    const search = async () => {
        if (disposed) return;
        const operation = begin('Looking for the newest matching local pass…');
        input.value = '';
        try {
            const result = await browser.find(runId, stage, runKind, operation.signal);
            if (!current(operation)) return;
            if (result.state === 'matched') {
                output.replaceChildren(renderTrace(root.ownerDocument, result.trace));
                status.textContent = `Opened newest of ${result.matches} matching pass${result.matches === 1 ? '' : 'es'} · ${result.trace.messages.length} messages. Content stays in this browser.`;
            } else status.textContent = messages[result.state] ?? messages.unavailable;
            if (result.skipped) status.textContent += ` ${result.skipped} oversized or unreadable exports skipped; selection covers readable valid exports only.`;
        } catch {
            if (current(operation)) { output.replaceChildren(); status.textContent = messages.unavailable; }
        }
    };
    const choose = async () => {
        if (disposed) return;
        const operation = begin('Choose the local root trace folder…');
        try {
            // Called directly from the click so the picker retains user activation.
            const result = await browser.connect(operation.signal);
            if (!current(operation)) return;
            if (result === 'connected') await search();
            else status.textContent = messages[result] ?? messages.unavailable;
        } catch { if (current(operation)) status.textContent = messages.unavailable; }
    };
    const disconnect = () => {
        if (disposed) return;
        browser.forget(); reset(); status.textContent = 'Trace folder forgotten for this page. Choose a folder or open JSON manually.';
    };
    const change = async () => {
        if (disposed) return;
        const file = input.files?.[0], operation = begin(file ? 'Reading local trace…' : '');
        if (!file) return;
        try {
            if (file.size > maxBytes) throw new Error('size');
            const json = await file.text();
            if (!current(operation)) return;
            const trace = parseTrace(json, runId, stage, runKind);
            if (!trace) throw new Error('format');
            output.replaceChildren(renderTrace(root.ownerDocument, trace));
            status.textContent = `Opened local pass · ${trace.messages.length} messages. Content stays in this browser.`;
        } catch {
            if (current(operation)) {
                output.replaceChildren();
                status.textContent = 'Could not open trace. Select a schema-v1 JSON export for this run and stage (up to 8 MiB).';
            }
        }
    };
    input.addEventListener('change', change);
    clear.addEventListener('click', reset);
    connect.addEventListener('click', choose);
    find.addEventListener('click', search);
    forget.addEventListener('click', disconnect);
    if (browser.connected) void search();
    else status.textContent = browser.supported ? messages['need-folder'] : messages.unsupported;
    return {
        dispose() {
            if (disposed) return;
            disposed = true;
            input.removeEventListener('change', change);
            clear.removeEventListener('click', reset);
            connect.removeEventListener('click', choose);
            find.removeEventListener('click', search);
            forget.removeEventListener('click', disconnect);
            reset();
        }
    };
}
