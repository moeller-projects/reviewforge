// Explicit authenticated reads only. Sensitive content stays out of interop, circuit state and browser storage.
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

function renderTrace(document, trace) {
    const node = (tag, value, css) => {
        const element = document.createElement(tag);
        if (value !== undefined) element.textContent = value;
        if (css) element.className = css;
        return element;
    };
    const view = node('div', undefined, 'agent-trace-record');
    const overview = node('div', undefined, 'agent-trace-overview');
    const facts = node('div', undefined, 'agent-trace-facts');
    facts.append(node('span', trace.outcome, `agent-trace-outcome outcome-${trace.outcome}`),
        node('span', `${trace.profile} profile`), node('span', `${trace.messages.length} messages`));
    overview.append(facts);
    const pass = node('details', undefined, 'agent-trace-pass');
    pass.append(node('summary', 'Pass details'));
    const metadata = node('dl', undefined, 'run-context-metadata');
    for (const [label, value] of [['Pass ID', trace.passId],
        ['Started (UTC)', new Date(trace.startedAtUtc).toISOString()], ['Ended (UTC)', new Date(trace.endedAtUtc).toISOString()]]) {
        metadata.append(node('dt', label), node('dd', value));
    }
    pass.append(metadata); overview.append(pass); view.append(overview);
    if (trace.truncated || trace.omittedContentCount > 0) {
        view.append(node('p', `Truncated history: at least ${trace.omittedContentCount} content omissions.`, 'notice'));
    }
    view.append(node('p', trace.redactionsApplied
        ? 'Redactions applied. Source and natural-language secrets may still remain.'
        : 'No redactions reported. This does not mean the content is free of secrets.', 'agent-trace-redaction'));
    if (!trace.messages.length) view.append(node('p', 'No retained messages. This is not proof that the agent did not execute.', 'agent-trace-empty'));
    const messages = node('ol', undefined, 'agent-trace-messages');
    messages.setAttribute('aria-label', 'Recorded agent conversation');
    const results = new Set(trace.messages.flatMap(m => m.contents).filter(p => p.kind === 'tool-result' && p.callId).map(p => p.callId));
    for (const [index, message] of trace.messages.entries()) {
        const item = node('li', undefined, 'agent-trace-message');
        item.setAttribute('data-role', message.role);
        const header = node('header');
        const role = { user: 'User', assistant: 'Assistant', tool: 'Tool', system: 'System', unsupported: 'Unsupported role' }[message.role];
        header.append(node('strong', role), node('span', `Message ${index + 1}`, 'worklist-muted'));
        item.append(header);
        if (!message.contents.length) item.append(node('p', 'No retained content.', 'worklist-muted'));
        for (const part of message.contents) {
            if (part.kind === 'text') {
                item.append(node('p', part.text, 'agent-trace-text'));
                continue;
            }
            const details = node('details', undefined, 'agent-trace-payload');
            const label = { 'tool-call': 'Tool call', 'tool-result': 'Tool result',
                'reasoning-summary': 'Reasoning summary (provider-exposed)', unsupported: 'Unsupported content' }[part.kind];
            details.append(node('summary', [label, part.name].filter(Boolean).join(': ')));
            const panel = node('div', undefined, 'code-panel');
            if (part.callId) panel.append(node('div', `Call ID: ${part.callId}`, 'code-heading'));
            const body = node('div', undefined, 'snippet-body'), pre = node('pre', undefined, 'finding-snippet');
            body.tabIndex = 0;
            body.setAttribute('role', 'region');
            body.setAttribute('aria-label', `Trace content: ${part.kind}`);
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

async function readResponse(response) {
    // The small allowance covers the response envelope, not additional trace content.
    const limit = maxBytes + 1024;
    if (Number(response.headers.get('content-length')) > limit || !response.body) throw new Error('size');
    const reader = response.body.getReader(), decoder = new TextDecoder();
    let bytes = 0, json = '';
    try {
        while (true) {
            const { done, value } = await reader.read();
            if (done) break;
            if ((bytes += value.byteLength) > limit) throw new Error('size');
            json += decoder.decode(value, { stream: true });
        }
        return JSON.parse(json + decoder.decode());
    } finally {
        await reader.cancel().catch(() => {});
        reader.releaseLock();
    }
}

export function attach(root, runId, stage, runKind, fetcher = globalThis.fetch.bind(globalThis)) {
    const status = root.querySelector('[data-trace-status]'), output = root.querySelector('[data-trace-output]');
    const find = root.querySelector('[data-trace-find]');
    let disposed = false, revision = 0, pending;
    const current = operation => !disposed && operation === revision;
    const search = async () => {
        if (disposed) return;
        pending?.abort();
        const controller = new AbortController(), operation = ++revision;
        pending = controller;
        output.replaceChildren();
        root.setAttribute('aria-busy', 'true');
        status.textContent = 'Loading the latest recorded pass…';
        try {
            if (!guid(runId) || !stages.has(stage)) throw new Error('context');
            const response = await fetcher(`/reviews/${runId}/agent-trace/${stage}`, {
                credentials: 'same-origin', cache: 'no-store', redirect: 'error',
                headers: { Accept: 'application/json' }, signal: controller.signal
            });
            if (!current(operation)) { await response.body?.cancel(); return; }
            if (!response.ok) {
                await response.body?.cancel();
                if (!current(operation)) return;
                status.textContent = response.status === 401 ? 'Your session has expired. Close this trace and sign in again.'
                    : response.status === 404 ? 'This run is no longer available. Close this trace and refresh the run.'
                    : response.status === 429 ? 'Too many requests. Wait a moment, then choose Refresh trace.'
                    : 'Could not load the trace. Choose Refresh trace to try again; contact the operator if it persists.';
                return;
            }
            const result = await readResponse(response);
            if (!current(operation)) return;
            if (result.state === 'disabled') {
                status.textContent = 'Trace collection is disabled. Ask the operator to enable AgentTrace:Enabled for future runs.';
                return;
            }
            if (result.state === 'not-found') {
                status.textContent = 'No retained trace for this stage. It may still be running, collection was off, or the export expired. Choose Refresh trace after the pass ends.';
                return;
            }
            const trace = result.state === 'available' && parseTrace(JSON.stringify(result.trace), runId, stage, runKind);
            if (!trace) throw new Error('format');
            output.replaceChildren(renderTrace(root.ownerDocument, trace));
            status.textContent = `Latest recorded pass loaded: ${trace.messages.length} messages.`;
        } catch {
            if (current(operation)) {
                output.replaceChildren();
                status.textContent = 'Could not load the trace. Choose Refresh trace to try again; contact the operator if it persists.';
            }
        } finally {
            if (current(operation)) root.setAttribute('aria-busy', 'false');
        }
    };
    find.addEventListener('click', search);
    void search();
    return {
        dispose() {
            if (disposed) return;
            disposed = true; revision++; pending?.abort();
            find.removeEventListener('click', search);
            output.replaceChildren(); status.textContent = '';
            root.setAttribute('aria-busy', 'false');
        }
    };
}
