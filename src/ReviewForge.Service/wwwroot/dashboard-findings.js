// Focus after Blazor renders the destination; never focus a background pane behind a modal.
const transitions = new WeakMap();
export function focus(root, kind, id) {
    const generation = (transitions.get(root) ?? 0) + 1;
    transitions.set(root, generation);
    requestAnimationFrame(() => {
        if (!root.isConnected || transitions.get(root) !== generation) return;
        const dialog = root.querySelector('dialog[open]');
        let target;
        if (kind === 'palette') target = dialog?.querySelector('[data-palette-search]');
        else if (kind === 'reason') target = dialog?.querySelector('.finding-decision-editor textarea');
        else if (kind === 'inspector') target = dialog?.querySelector('[data-inspector-focus]');
        else if (kind === 'search' && !dialog) target = root.querySelector('[data-queue-search]');
        else if (!dialog) target = [...root.querySelectorAll('[data-finding-id]')].find(row => row.dataset.findingId === id)
            ?? root.querySelector('.board-column.phone-active h2') ?? root.querySelector('[data-queue-search]');
        target?.focus({ preventScroll: true });
        target?.scrollIntoView?.({ block: 'nearest' });
    });
}
