const dialogs = new WeakMap();
export function open(element, returnFocusId, nativeClosed) {
    if (dialogs.has(element)) return;
    const previous = (returnFocusId ? element.ownerDocument.getElementById(returnFocusId) : null)
        ?? element.ownerDocument.activeElement;
    const cancel = event => {
        // Escape uses the same Blazor cancellation control and never confirms.
        event.preventDefault();
        element.querySelector('[data-dialog-cancel]')?.click();
    };
    // Oat's document touch handler closes dialogs without the Blazor cancel gate.
    // Isolate only bare-dialog/backdrop touches; content keeps native touch behavior.
    const touch = event => {
        if (event.target === element) event.stopPropagation();
    };
    const click = event => {
        if (event.target !== element) return;
        if (nativeClosed) element.close();
        else cancel(event);
    };
    const state = { previous, cancel, touch, click, active: true, notified: false };
    state.closed = async () => {
        if (!state.active || state.notified) return;
        state.notified = true;
        // Read-only help uses native Escape and Oat/native command="close".
        try { await nativeClosed.invokeMethodAsync('OnNativeClose'); }
        catch {
            if (!state.active || element.isConnected === false) return;
            state.notified = false;
            // A disconnected circuit still considers help open. Restore that same modal
            // so closure can be retried after reconnect, rather than stranding hidden help.
            console.warn('Help dismissal could not reach the server. Close help again after reconnecting.');
            if (!element.open) element.showModal();
        }
    };
    dialogs.set(element, state);
    if (nativeClosed) element.addEventListener('close', state.closed);
    else element.addEventListener('cancel', cancel);
    element.addEventListener('touchstart', touch);
    element.addEventListener('click', click);
    element.showModal();
    (element.querySelector('[autofocus]') ?? element).focus();
}
export function close(element) {
    const state = dialogs.get(element);
    if (!state) return;
    state.active = false;
    element.removeEventListener('close', state.closed);
    element.removeEventListener('cancel', state.cancel);
    element.removeEventListener('touchstart', state.touch);
    element.removeEventListener('click', state.click);
    if (element.open) element.close();
    dialogs.delete(element);
    if (state.previous?.isConnected) state.previous.focus();
}
