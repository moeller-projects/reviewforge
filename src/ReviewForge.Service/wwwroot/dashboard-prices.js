// Browser-only OpenAI list-price preferences, never credentials, run data or billing records.
const key = 'reviewforge.token-prices.v1';
const url = 'https://models.dev/api.json';
const validId = id => typeof id === 'string' && /^[a-zA-Z0-9._:/-]{1,80}$/.test(id);
const validRate = value => typeof value === 'number' && Number.isFinite(value)
    && value >= 0 && value <= 1_000_000 && (value === 0 || value >= 1e-12);
const validModels = models => Array.isArray(models) && models.length <= 128
    && models.every(m => validId(m?.id) && validRate(m.input) && validRate(m.output))
    && new Set(models.map(m => m.id)).size === models.length;

export function create() {
    let state = { models: [], selected: '', fetchedAt: null, warning: null };
    let disposed = false, request;
    const snapshot = () => disposed ? null : { ...state };
    const save = () => {
        try {
            localStorage.setItem(key, JSON.stringify({ version: 1, models: state.models,
                selected: state.selected, fetchedAt: state.fetchedAt }));
        } catch { state.warning = 'Browser storage unavailable; selection and prices last only on this page.'; }
    };
    try {
        const raw = localStorage.getItem(key);
        if (raw !== null) {
            if (raw.length > 24_000) throw Error();
            const saved = JSON.parse(raw);
            if (saved?.version !== 1 || !validModels(saved.models) || typeof saved.selected !== 'string'
                || typeof saved.fetchedAt !== 'string' || saved.fetchedAt.length > 35 || !Number.isFinite(Date.parse(saved.fetchedAt))) throw Error();
            state = { models: saved.models.map(m => ({ id: m.id, input: m.input, output: m.output })),
                selected: saved.models.some(m => m.id === saved.selected) ? saved.selected : '', fetchedAt: saved.fetchedAt, warning: null };
        }
    } catch { state.warning = 'Browser storage unavailable or saved prices invalid. Load prices again, or enter rates manually.'; }
    return {
        read: snapshot,
        select(id) {
            if (disposed) return null;
            if (id !== '' && !state.models.some(m => m.id === id)) {
                state.warning = 'Model unavailable. Choose a listed model or use manual rates.';
                return snapshot();
            }
            state.selected = id;
            state.warning = null;
            if (state.fetchedAt) save();
            return snapshot();
        },
        async refresh() {
            if (disposed || request) return snapshot();
            const controller = request = new AbortController();
            const timeout = setTimeout(() => controller.abort(), 10_000);
            try {
                const response = await fetch(url, { credentials: 'omit', referrerPolicy: 'no-referrer',
                    redirect: 'error', cache: 'no-store', signal: controller.signal });
                if (!response.ok || Number(response.headers.get('Content-Length')) > 16 * 1024 * 1024) throw Error();
                if (disposed) return null;
                const reader = response.body.getReader(), chunks = [];
                let size = 0;
                try {
                    while (true) {
                        const { value, done } = await reader.read();
                        if (done) break;
                        size += value.byteLength;
                        if (size > 16 * 1024 * 1024) { await reader.cancel(); throw Error(); }
                        chunks.push(value);
                    }
                } finally { reader.releaseLock(); }
                const data = JSON.parse(await new Blob(chunks).text());
                const models = Object.entries(data?.openai?.models ?? {})
                    .filter(([id, m]) => validId(id) && Array.isArray(m?.modalities?.output) && m.modalities.output.includes('text')
                        && validRate(m.cost?.input) && validRate(m.cost?.output))
                    .map(([id, m]) => ({ id, input: m.cost.input, output: m.cost.output }))
                    .sort((a, b) => a.id.localeCompare(b.id));
                if (!models.length || !validModels(models)) throw Error();
                if (disposed) return null;
                const selected = models.some(m => m.id === state.selected) ? state.selected : '';
                state = { models, selected, fetchedAt: new Date().toISOString(), warning: state.selected && !selected
                    ? 'Saved model is no longer available. Choose another model or use manual rates.' : null };
                save();
            } catch {
                if (!disposed) state.warning = state.models.length
                    ? 'Could not refresh prices. Cached prices kept; retry or use manual rates.'
                    : 'Could not load prices. Retry or enter rates manually.';
            } finally { clearTimeout(timeout); request = null; }
            return snapshot();
        },
        dispose() { disposed = true; request?.abort(); }
    };
}
