# Review quality evaluation

Developer tools for the agreed [quality-loop plan](../../plans/review-quality-loop-progress.md).
Offline analysis requires Python 3.9+ with its standard library. The draft matrix also needs .NET 11
and prebuilt service tests; only explicitly selected live mode needs provider credentials. No running
production service is required.
Reporting and scoring are offline. The draft runner uses synthetic ports and calls real models
only with an explicit `--live` invocation. Nothing publishes findings or alters publication policy.

The frozen corpus, isolated draft driver, output projection and paired analysis are implemented.
Scripted runs test the instruments and pipeline plumbing, **not model accuracy**. Real quality claims
still require separately authorized live runs and blinded adjudication.

## Read dashboard decision counts

Use an explicitly authorized SQLite copy made with a consistent SQLite backup or while the service
is stopped. Copying a live `.db` without its WAL can omit recent decisions. Do not copy credentials
or put database copies/results in source control.

```bash
python tools/review-quality/decision_report.py /absolute/path/to/reviewforge-copy.db
```

The connection uses `mode=ro` and `query_only`; a missing database is an error, never a new file.
The report exports aggregate counts and rule IDs only, not claims, rejection reasons, actors or source.

- Include completed successful Review/ReviewDraft runs only.
- Use the latest decision version for each run/finding at the run's revision. An explicit Pending
  event reverses an earlier rejection; a missing decision also counts as Pending.
- Use observation IDs when observations exist, and dedupe keys for legacy payload-backed findings
  otherwise. An empty observation array does not fall back to carried-forward findings.
- `acceptanceRate = Approved / (Approved + Rejected)`; no decided samples gives JSON `null`.
  Pending and Deferred have separate counts.
- `candidates` and `runs` expose sample size. Repeated reviews of the same PR are not independent
  defects. These are publication preferences, not correctness labels; inspect reasons in the
  dashboard before curating gold cases. The report never implements rejection suppression.

The SQL lives in [decision-report.sql](decision-report.sql). It deliberately fails on malformed
stored JSON or unsupported decision states instead of returning misleading partial counts.

## Score a structured run offline

Run only after obtaining authorization for the local check:

```bash
python tools/review-quality/quality_score.py selftest
python -m unittest discover -s tools/review-quality -p 'test_*.py'
```

Every scorer CLI command runs the good/bad instrument selftest before opening user inputs.
The references prove only the scorer's expected discrimination; they are synthetic claims, not
executable code or empirical model results. The separate tests exercise malformed inputs,
publication projection, abstention, clean cases, failure outcomes and read-only reporting.

### Case contract

A case is a JSON object with exactly these fields:

- `id`: stable case ID.
- `snapshotHash`: SHA-256 of a canonical frozen input manifest covering pinned source/target,
  repository contents, diff, PR metadata, discussions/statuses, work items, enrichments,
  authenticated identity and any prior-review context. Keep expected labels outside that input.
- `models`: exactly `review`, `verification`, `comparison`, each with the pinned provider/model
  version. The current and candidate run must match these values.
- `settingsHash`: SHA-256 of the fixed effective configuration, tool schemas, model settings and
  budgets. Intended prompt/rule changes are recorded separately, not hidden in this hash.
- `mustFind` / `mustNotPost`: arrays of `{ "id": "issue-id", "fingerprints": ["<SHA-256>"] }`.
  Each fingerprint is an exact, human-curated reference claim/location. IDs and fingerprints must
  be unambiguous. Reserved adjudication labels are `valid`, `noise` and `uncertain`.

No match is inferred from a shared rule, topic, snippet or overlapping range. Compute a reference
fingerprint from a finding JSON file:

```bash
python tools/review-quality/quality_score.py fingerprint reference-finding.json
```

Fingerprints cover `ruleId`, `path`, `startLine`, `endLine` and the complete `description`, preserving
claim whitespace and quoted values. Exact matches may be scored automatically only after a human
has established the reference defect identity and consequence for that frozen case. Paraphrases
require adjudication; do not broaden a matcher merely to make recall look better.

### Run contract

A run is a JSON object with exactly:

- `caseId`, `arm` (`current` or `candidate`), positive integer `repetition`.
- `outcome`: `completed`, `failed`, `timeout` or `budget-exhausted`.
- `snapshotHash`, `models`, `settingsHash`: must match the frozen case.
- `rulebookHash`: actual effective `RuleBook.VersionHash` (12 hex characters), or a full content
  SHA-256. Do not compare old title-only hashes with the new full-definition identity as if they
  used the same algorithm.
- `templateHashes`: exactly `review`, `verification`, `comparison`, each a SHA-256 of the effective
  instructions, including authorized review overrides. The driver also includes all embedded
  verifier framing/retry templates in its verification hash, so candidate layout changes are
  not invisible. The scorer validates their shape, not whether an exporter honestly captured them.
- `metrics`: `inputTokens`, `outputTokens`, `costUsd`, `durationMs`. Use nonnegative numbers;
  token counts are integers. Unsupported metrics are `null`, never invented zeroes.
- `findings`: structured candidates, each with exactly:
  - `id`, `ruleId`, `path`, `startLine`, `endLine`, `description`;
  - `validation`: `not-run`, `accepted`, `rejected`;
  - `verification`: `unverified`, `confirmed`, `rejected`, `deterministic`, `failed`;
  - `likelihood`: `unknown`, `expected`, `plausible`, `theoretical`;
  - Boolean `duplicate` and `anchorDowngraded`.

Project these fields from sanitized observations; do not feed a raw SDK response, finding store
row, prompt, tool result or transcript into the tool. Secret suppression remains required before
creating artifacts. Unknown fields are rejected, but schema checks are not a secret detector.

```bash
python tools/review-quality/quality_score.py score case.json run.json
```

`recall` counts distinct expected defects among recorded candidates. `publishRecall` counts those
qualifying under the agreed 09c Verified projection. Multiple reports cannot inflate either rate.
`projectedNoise` counts qualifying known-negative claims; `repeatedReports` separately counts
redundant qualifying reports of an already matched positive defect.

`wouldPublish` and `wouldInline` are **offline projections**, never actual ADO thread counts or a
new service publication policy: accepted, nonduplicate findings qualify when Deterministic, or
Confirmed with Expected/Plausible likelihood. Downgraded anchors do not count as inline. Severity
never overrides evidence. The projection is not a substitute for writer/head/claim/authorization guards.

A clean case has `null` recall, not 1.0 or a division error. Failed/time-limited/budget-exhausted
runs have `null` quality metrics, not zero-noise wins. Partial evidence/usage remains visible.
Unknown claims remain in `unmatched`; an incomplete adjudication cannot support a quality conclusion.

### Blinded human adjudication

```bash
python tools/review-quality/quality_score.py blind case.json run.json
python tools/review-quality/quality_score.py score case.json run.json --adjudications labels.json
```

The blind packet includes only the snapshot hash and unique unmatched claims, ordered by
fingerprint. It excludes arm, model/settings, reference labels and scores. A coordinator should
combine/deduplicate packets for both arms and give the reviewer the frozen source evidence without
arm-identifying filenames. Do not send expected gold labels to the reviewer or review model.

`labels.json` maps a fingerprint to a known case issue ID, `valid` (a new real issue not in the gold
set), `noise`, or `uncertain`. A new valid issue is not noise and does not inflate gold recall.
Uncertain claims stay unresolved. Adjudication cannot contradict an existing curated match; correct
and version the gold case separately before rescoring both arms.

## Run the frozen draft matrix

The `cases/` fixtures contain post-change source, unified diffs, immutable PR/work-item/discussion
inputs and separate expected reference findings. Python oracle tests execute the planted examples:
untouched-reader breakage, shared-debit omission, inclusive boundaries, intended best-effort delivery,
complete exports, clean code, decided threads, fixed regressions, new security impact and unreachable
edge-case bait. Their synthetic source/target identifiers pin fixture contents; they are not claims
about historical Git commits. Gold references stay outside the model-readable checkout.

The driver is the existing service-test project, not a second review engine. It invokes the real
`ReviewDraft` pipeline with fake PR/Git ports and a fresh SQLite database and checkout per run.
Assertions reject PR/Git writes. No source adapter capable of writing to a real PR is registered.
Only filtered observations, evidence statuses, hashes and usage are exported; no conversation is saved.

First restore/build both explicitly selected service-test projects in their respective existing
checkouts. The runner never creates worktrees, restores dependencies or builds code. It invokes only
the prebuilt `QualityBenchmarkTests.Run_requested_frozen_draft` fact with `--no-build --no-restore`.
This fact's normal full-suite path is scripted and cannot call a provider.

```bash
python tools/review-quality/quality_run.py \
  --current-project /absolute/current/tests/ReviewForge.Service.Tests/ReviewForge.Service.Tests.csproj \
  --candidate-project /absolute/candidate/tests/ReviewForge.Service.Tests/ReviewForge.Service.Tests.csproj \
  --output /absolute/new-results-directory
```

This defaults to **scripted-reference** models and six interleaved repetitions per arm/case. It
exercises the pipeline but cannot prove a prompt helps a model. Baseline revisions predating the
benchmark driver need the same driver-only changes applied and built first; do not silently substitute
a different engine or call an older checkout lacking the driver a completed run.

For an explicitly authorized live evaluation, add `--live --provider openai --model <pinned-id>`
(or `--provider openai-codex`) and optionally `--fast-model <pinned-id>`. Provider credentials remain
in the existing environment/auth-file mechanisms, never CLI arguments or fixtures. Use only audited
synthetic material unless uploading private source has separate approval. `--current-prompt` and
`--candidate-prompt` use the existing literal review-prompt override, not new verifier/resolve knobs.
Models are configured pinned IDs; the provider's serving-version guarantees still need checking.

The output directory must not already exist. Each invocation gets its own request, SQLite store,
checkout and result path. Frozen input files are separate from expected references, and live requests
have no reference-file path. Both scorer instruments self-test before any driver invocation.
Provider/source failures remain failed rows; process timeouts and invalid/missing captures remain in
`invocations.json`. Raw process logs are discarded instead of retaining possible model content.

`captured-runs.json` checkpoints valid partial results. The analyzer-ready `runs.json` is written
only when **every planned invocation** has a valid capture and a successful driver exit. On incomplete
capture the runner exits nonzero and withholds that file, so an omitted final pair cannot quietly
become a smaller successful matrix. Inspect `capture.json` before analyzing results. Partial/failed
runs are not retried automatically, and their absence never means a clean review.

## Analyze paired results

```bash
python tools/review-quality/quality_matrix.py selftest
python tools/review-quality/quality_matrix.py analyze cases.json runs.json --adjudications labels.json
```

Here `labels.json` maps case IDs to the per-fingerprint human adjudications described above; omit
it only if no adjudication is required. The analyzer rejects duplicate, missing or noncontiguous
pairs, input/model/settings mismatches and within-arm rulebook/template drift. At least six complete
pairs, no failed runs and no unresolved adjudication are needed for a quality-ready case.

Per-case output includes recall, publication recall, noise/repeated/publication totals, verification
coverage and resource medians with missing-value counts. Noise differences are absolute. Clean-case
recall is N/A; geometric candidate/current resource ratios include only positive values and show
exclusions. Sign tests use case aggregates, not repeated runs as independent samples; callers must
justify case independence. Data readiness is not proof of improvement or merge approval, and a
scripted-reference matrix remains instrument evidence only.

Candidate comparison, formatting, evidence/workload, verifier-rule-context and resolve-root-cause
changes are implemented and can be evaluated against a prepared current checkout. The additive
`lean` pack is always active; no repository marker is required. For a lean experiment, freeze
identical source inputs for both arms; only the candidate build should contain the new pack.
The scripted draft test covers default availability, not empirical review quality. Writing
candidates is not blocked on the experiment they are needed to run.
A demonstrated improvement and regression checks against cases they could break remain merge-readiness
evidence; passing scripted tests is not a model-quality result. Rule evidence guards, publication
policy, sandbox limits and the new-evidence exception for decisions remain intact. No LLM judge,
public withheld details, special shortcut suppression or transcript collection is added.
