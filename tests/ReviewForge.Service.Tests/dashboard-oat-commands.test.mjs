import { readFile } from 'node:fs/promises';
import { runInNewContext } from 'node:vm';
import assert from 'node:assert/strict';
import test from 'node:test';

const source = await readFile(new URL('../../src/ReviewForge.Service/wwwroot/vendor/oat/1.1.0/oat.min.js', import.meta.url), 'utf8');
function load(nativeCommands) {
    const listeners = new Map();
    class Element {}
    class Button extends Element {}
    class Dialog extends Element {
        open = true;
        closes = 0;
        close() { this.open = false; this.closes++; }
        showModal() { this.open = true; }
    }
    if (nativeCommands) Button.prototype.commandForElement = null;
    const dialog = new Dialog();
    runInNewContext(source, {
        HTMLElement: Element, HTMLButtonElement: Button, HTMLDialogElement: Dialog,
        customElements: { define() {} }, window: {},
        document: {
            addEventListener(name, fn) { listeners.set(name, [...(listeners.get(name) ?? []), fn]); },
            getElementById: id => id === 'help' ? dialog : null,
            querySelector: () => null
        }
    });
    return { dialog, listeners };
}

test('pinned Oat command polyfill closes explicitly targeted help without toggling another dialog', () => {
    const { dialog, listeners } = load(false);
    const button = { getAttribute: name => ({ commandfor: 'help', command: 'close' })[name] };
    const event = { target: { closest: selector => selector === 'button[commandfor]' ? button : null } };
    for (const listener of listeners.get('click')) listener(event);
    assert.equal(dialog.open, false);
    assert.equal(dialog.closes, 1);
});

test('pinned Oat does not install command polyfill when native commands exist', () => {
    const { dialog, listeners } = load(true);
    const event = { target: { closest: () => null } };
    for (const listener of listeners.get('click')) listener(event);
    assert.equal(dialog.closes, 0);
    // Only the sidebar click listener remains; native browser commands own modal transitions.
    assert.equal(listeners.get('click').length, 1);
});
