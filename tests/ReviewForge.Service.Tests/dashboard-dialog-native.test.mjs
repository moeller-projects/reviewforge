import { readFile } from 'node:fs/promises';
import assert from 'node:assert/strict';
import test from 'node:test';
const source = await readFile(new URL('../../src/ReviewForge.Service/wwwroot/dashboard-dialog.js', import.meta.url), 'utf8');
const { open, close } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);

function dialog() {
    const listeners = new Map();
    let returned = 0;
    const element = { open: false, ownerDocument: { activeElement: { isConnected: true, focus() { returned++; } } },
        addEventListener: (name, fn) => listeners.set(name, fn), removeEventListener: name => listeners.delete(name),
        showModal() { this.open = true; }, close() { this.open = false; return listeners.get('close')?.({ target: this }); },
        querySelector() { return null; }, focus() {} };
    return { element, listeners, returned: () => returned };
}

test('read-only help uses native Escape/Oat close and notifies Blazor once', async () => {
    const { element, listeners, returned } = dialog();
    const calls = [];
    open(element, null, { invokeMethodAsync: async name => calls.push(name) });
    assert.equal(listeners.has('cancel'), false, 'native help must not synthesize a cancel-button click');
    assert.ok(listeners.has('close'));
    element.close();
    listeners.get('close')?.({ target: element });
    await Promise.resolve();
    assert.deepEqual(calls, ['OnNativeClose']);
    close(element);
    assert.equal(returned(), 1);
    assert.equal(listeners.size, 0);
});

test('failed help dismissal restores the same modal and allows a successful retry', async () => {
    const { element, listeners } = dialog();
    let attempts = 0;
    open(element, null, { async invokeMethodAsync() { if (++attempts === 1) throw Error('circuit unavailable'); } });
    await element.close();
    assert.equal(element.open, true, 'restore client/server open-state agreement after failed callback');
    await element.close();
    assert.equal(element.open, false);
    await listeners.get('close')();
    assert.equal(attempts, 2);
    close(element);
});

test('in-flight failed dismissal is handled without reopening a retired modal', async () => {
    const { element } = dialog();
    let reject;
    open(element, null, { invokeMethodAsync: () => new Promise((_, fail) => { reject = fail; }) });
    const pending = element.close();
    close(element);
    reject(Error('circuit ended'));
    await pending;
    assert.equal(element.open, false);
});

test('state-driven disposal never reports a native dismissal or calls a retired callback', () => {
    const { element, listeners, returned } = dialog();
    open(element, null, { invokeMethodAsync() { assert.fail('disposal is not user dismissal'); } });
    const late = listeners.get('close');
    close(element);
    late?.({ target: element });
    assert.equal(returned(), 1);
    assert.equal(listeners.size, 0);
});
