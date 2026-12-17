// Route-owned command scopes; only harmless keyboard preferences enter storage.
const scopes = new WeakMap();
const activeScopes = new Set();
function ownsEvent(scope, target, doc) {
    const candidates = [...activeScopes].filter(s => s.root.isConnected && s.root.ownerDocument === doc
        && !s.root.closest?.('[hidden]') && (target === doc.body || s.root.contains(target)));
    // The innermost visible page/modal scope wins, independent of listener registration order.
    return candidates.find(s => !candidates.some(other => other !== s && s.root.contains(other.root))) === scope;
}
const key = 'reviewforge.commands';
export function preferences() {
    try {
        const value = JSON.parse(localStorage.getItem(key));
        return { singleLetter: value?.singleLetter === true, advance: value?.advance !== false };
    } catch { return { singleLetter: false, advance: true }; }
}
export function scopePreferences(root) { return scopes.get(root)?.preferences ?? preferences(); }
export function savePreferences(root, singleLetter, advance) {
    const value = { singleLetter: singleLetter === true, advance: advance !== false };
    for (const scope of activeScopes)
        if (scope.root.ownerDocument === root.ownerDocument) scope.preferences = value;
    try { localStorage.setItem(key, JSON.stringify(value)); } catch { /* Optional presentation preference. */ }
}
export function attach(root, callback, mode = 'findings') {
    detach(root);
    const scope = { root, preferences: preferences() };
    scope.keydown = event => {
        const target = event.target, doc = root.ownerDocument;
        if (!root.isConnected || root.closest?.('[hidden]') || (!root.contains(target) && target !== doc.body)
            || event.defaultPrevented || event.repeat || event.isComposing || event.keyCode === 229 || event.altKey || !ownsEvent(scope, target, doc)) return;
        const dialog = doc.querySelectorAll ? [...doc.querySelectorAll('dialog[open]')].at(-1) : doc.querySelector('dialog[open]');
        if (dialog && (!root.contains(dialog) || dialog.dataset?.commandScope !== mode || !dialog.contains?.(target))) return;
        const palette = (event.ctrlKey || event.metaKey) && !event.shiftKey && event.key.toLowerCase() === 'k';
        const worklist = mode === 'worklist';
        const row = target?.closest?.(worklist ? '[data-worklist-row]' : '[data-finding-id]');
        const commandPalette = dialog?.querySelector?.('.command-palette');
        if (commandPalette && !palette) {
            const search = target?.closest?.('[data-palette-search]');
            const result = target?.closest?.('[data-palette-command]');
            if (!event.ctrlKey && !event.metaKey && !event.shiftKey && (search || result)
                && (['ArrowDown', 'ArrowUp'].includes(event.key) || result && ['Home', 'End'].includes(event.key))) {
                // Server-side filtering must catch up before focus can enter its results.
                if (search && commandPalette.dataset?.paletteQuery !== target.value?.trim()) { event.preventDefault(); return; }
                const results = [...commandPalette.querySelectorAll('[data-palette-command]:not(:disabled)')];
                const index = results.indexOf(result);
                const next = event.key === 'Home' ? 0 : event.key === 'End' ? results.length - 1
                    : event.key === 'ArrowDown' ? Math.min(results.length - 1, index + 1)
                    : index < 0 ? results.length - 1 : Math.max(0, index - 1);
                if (results[next]) { event.preventDefault(); results[next].focus(); results[next].scrollIntoView?.({ block: 'nearest' }); }
                return;
            }
            if (event.key === 'Enter' && !event.ctrlKey && !event.metaKey && !event.shiftKey && search) {
                event.preventDefault();
                // Interactive-server filtering may still be in flight; never execute an old result.
                if (commandPalette.dataset?.paletteQuery === target.value?.trim())
                    commandPalette.querySelector('[data-palette-command]:not(:disabled)')?.click();
            }
            return;
        }
        if (!palette && (target?.isContentEditable || target?.closest?.('input, textarea, select, [contenteditable]'))) return;
        if (!palette && !row && target?.closest?.('button, a[href], summary, [role="button"]') && !['j', 'k', 'a', 'r', 'd', 'n', '?', '/'].includes(event.key)) return;
        if (worklist && row && !event.ctrlKey && !event.metaKey && !event.shiftKey) {
            const rows = [...root.querySelectorAll('[data-worklist-row]')], index = rows.indexOf(row);
            let next;
            if (event.key === 'ArrowDown') next = Math.min(rows.length - 1, index + 1);
            else if (event.key === 'ArrowUp') next = Math.max(0, index - 1);
            else if (event.key === 'Home') next = 0;
            else if (event.key === 'End') next = rows.length - 1;
            if (next !== undefined && rows[next]) { event.preventDefault(); rows[next].focus(); return; }
            const expanded = row.getAttribute('aria-expanded');
            if ((event.key === 'ArrowRight' && expanded === 'false') || (event.key === 'ArrowLeft' && expanded === 'true')) {
                event.preventDefault(); row.click(); return;
            }
        }
        let command;
        if (palette) command = 'commands';
        else if (event.ctrlKey || event.metaKey) return;
        else if (!worklist && row && ['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(event.key))
            command = { ArrowDown: 'next', ArrowUp: 'previous', Home: 'first', End: 'last' }[event.key];
        else if (!event.shiftKey || event.key === '?') {
            if (event.key === 'Enter' && row && !worklist) command = 'inspect';
            else if (event.key === 'Escape' && !worklist) command = 'escape';
            else if (event.key === '/') command = 'search';
            else if (scope.preferences.singleLetter) {
                try { command = JSON.parse(root.dataset?.shortcutKeys ?? '{}')[event.key]; }
                catch { return; }
            }
        }
        const disabled = (dialog?.dataset?.disabledCommands ?? root.dataset?.disabledCommands ?? '').split(' ');
        if (!command || disabled.includes(command)) return;
        event.preventDefault();
        Promise.resolve(callback.invokeMethodAsync('ExecuteCommand', command, !!event.shiftKey)).catch(() => {
            const feedback = root.querySelector?.('[data-board-status]');
            if (root.isConnected && feedback) feedback.textContent = 'Command could not be confirmed. Refresh before retrying; nothing is replayed automatically.';
        });
    };
    scopes.set(root, scope);
    activeScopes.add(scope);
    root.addEventListener('keydown', scope.keydown);
    root.ownerDocument.addEventListener?.('keydown', scope.keydown);
    return scope.preferences;
}
export function detach(root) {
    const scope = scopes.get(root);
    if (scope) {
        root.removeEventListener('keydown', scope.keydown);
        root.ownerDocument.removeEventListener?.('keydown', scope.keydown);
        if (scope.scroll) scope.window.removeEventListener('scroll', scope.scroll);
        scopes.delete(root);
        activeScopes.delete(scope);
    }
}
export function attachWorklist(root, callback, scrollY) {
    attach(root, callback, 'worklist');
    const scope = scopes.get(root);
    scope.window = root.ownerDocument.defaultView;
    scope.window.scrollTo(0, Math.max(0, scrollY));
    scope.scroll = () => { if (root.isConnected) callback.invokeMethodAsync('RememberScroll', scope.window.scrollY); };
    scope.window.addEventListener('scroll', scope.scroll, { passive: true });
    return scope.preferences;
}
export function focusSearch(root) { root.querySelector('[data-queue-search]')?.focus(); }
export function focusReason(root) { root.querySelector('.finding-decision-editor textarea')?.focus(); }
