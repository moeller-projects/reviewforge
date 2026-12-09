using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Resolve.Domain;

namespace ReviewForge.Core.Reasoning;

/// <summary>
/// Per-run sink for everything the agent records: findings, uncertainties, the final
/// narrative. In-memory first (a crashed loop keeps what was recorded), optionally
/// mirrored to a per-run <c>findings/{runId}.jsonl</c> stream for process-crash durability.
/// </summary>
public sealed class ReviewCollector
{
    private static readonly JsonSerializerOptions JsonOptions = new() {WriteIndented = false};

    private readonly List<RichFinding> _Findings = [];
    private readonly List<FindingObservation> _FindingObservations = [];

    public IReadOnlyList<FindingObservation> FindingObservations
    {
        get { lock (_Gate) { return [.. _FindingObservations]; } }
    }

    /// <summary>A valid candidate suppressed by prior-run dedupe; not a new identity.</summary>
    public void RecordSuppressedFinding(RichFinding finding) => RecordSuppressed(finding, CandidateOrigin.Model);

    internal void RecordSuppressedAnalyzerFinding(RichFinding finding) => RecordSuppressed(finding, CandidateOrigin.Analyzer);

    private void RecordSuppressed(RichFinding finding, CandidateOrigin origin)
    {
        lock (_Gate)
        {
            if (!_FindingObservations.Any(o => o.PreviouslyKnown && o.DedupeKey == finding.DedupeKey && o.Origin == origin))
                _FindingObservations.Add(FindingObservation.CreateCandidate(finding, origin, previouslyKnown: true));
        }
    }
    private readonly List<ReviewUncertainty> _Uncertainties = [];
    private readonly object _Gate = new();
    private readonly TextWriter? _Jsonl;
    private readonly HashSet<string> _KnownKeys;
    private readonly HashSet<string> _PriorKnownKeys;
    private readonly HashSet<string> _RedetectedKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _RegressedKeys = new(StringComparer.Ordinal);
    private readonly List<ThreadVerdict> _Verdicts = [];
    private readonly Guid? _RunId;
    private readonly string? _HeadSha;
    private readonly TimeProvider _Clock;
    /// <summary>Verdicts recorded by the read-only resolve triage pass.</summary>
    public IReadOnlyList<ThreadVerdict> ThreadVerdicts
    {
        get
        {
            lock (_Gate)
            {
                return [.. _Verdicts];
            }
        }
    }

    /// <summary>Appends a validated resolve triage verdict.</summary>
    public void AddVerdict(ThreadVerdict verdict)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        lock (_Gate)
        {
            _Verdicts.Add(verdict);
        }
    }

    /// <summary>Completes a triage pass without creating review findings.</summary>
    public void CompleteTriage(string summary)
    {
        if (string.IsNullOrWhiteSpace(summary)) throw new ArgumentException("A triage summary is required.", nameof(summary));
        Complete(new ReviewNarrative { ReviewSummary = summary });
    }

    public ReviewCollector(
        IEnumerable<string>? knownDedupeKeys = null,
        TextWriter? jsonlSink = null,
        Guid? runId = null,
        string? headSha = null,
        TimeProvider? clock = null)
    {
        _PriorKnownKeys = new HashSet<string>(knownDedupeKeys ?? [], StringComparer.Ordinal);
        _KnownKeys = new HashSet<string>(_PriorKnownKeys, StringComparer.Ordinal);
        _Jsonl = jsonlSink;
        _RunId = runId;
        _HeadSha = headSha;
        _Clock = clock ?? TimeProvider.System;
    }

    public bool Done { get; private set; }

    public ReviewNarrative? Narrative { get; private set; }

    public IReadOnlyList<RichFinding> Findings
    {
        get
        {
            lock (_Gate)
            {
                return [.. _Findings];
            }
        }
    }

    public IReadOnlyList<ReviewUncertainty> Uncertainties
    {
        get
        {
            lock (_Gate)
            {
                return [.. _Uncertainties];
            }
        }
    }

    /// <summary>True when the key was already recorded (this run or a prior one).</summary>
    public bool IsKnown(string dedupeKey)
    {
        lock (_Gate)
        {
            return _KnownKeys.Contains(dedupeKey);
        }
    }

    /// <summary>True when the key came from a prior persisted run rather than this run.</summary>
    public bool WasKnownAtStart(string dedupeKey)
    {
        lock (_Gate)
        {
            return _PriorKnownKeys.Contains(dedupeKey);
        }
    }

    /// <summary>Keys the agent re-detected this run that were rejected as already known —
    /// positive evidence the finding still reproduces.</summary>
    public IReadOnlyCollection<string> RedetectedKeys
    {
        get
        {
            lock (_Gate)
            {
                return [.. _RedetectedKeys];
            }
        }
    }

    /// <summary>Records that a known key was re-detected (dedupe-rejected) this run.</summary>
    public void MarkRedetected(string dedupeKey)
    {
        lock (_Gate)
        {
            _RedetectedKeys.Add(dedupeKey);
        }
    }

    /// <summary>Keys accepted this run as verbatim regressions of previously resolved
    /// findings — their Fixed/Closed threads are reopened by triage.</summary>
    public IReadOnlyCollection<string> RegressedKeys
    {
        get
        {
            lock (_Gate)
            {
                return [.. _RegressedKeys];
            }
        }
    }

    /// <summary>Records that a known key regressed verbatim against a resolved thread and
    /// was accepted through the normal finding path.</summary>
    public void MarkRegressed(string dedupeKey)
    {
        lock (_Gate)
        {
            _RegressedKeys.Add(dedupeKey);
        }
    }

    /// <summary>Appends a validated finding and streams it to the JSONL sink.</summary>
    public void AddFinding(RichFinding finding) => AddCandidate(finding, CandidateOrigin.Model);

    internal void AddAnalyzerFinding(RichFinding finding) => AddCandidate(finding, CandidateOrigin.Analyzer);

    private void AddCandidate(RichFinding finding, CandidateOrigin origin)
    {
        lock (_Gate)
        {
            _FindingObservations.Add(FindingObservation.CreateCandidate(finding, origin));
            _Findings.Add(finding);
            if (finding.DedupeKey is { Length: > 0 } dedupeKey)
            {
                _KnownKeys.Add(dedupeKey);
            }

            if (_Jsonl is not null)
            {
                var envelope = new FindingEnvelope(_RunId, _HeadSha, _Clock.GetUtcNow(), finding);
                _Jsonl.WriteLine(JsonSerializer.Serialize(envelope, JsonOptions));
                _Jsonl.Flush();
            }
        }
    }

    public void AddUncertainty(ReviewUncertainty uncertainty)
    {
        lock (_Gate)
        {
            _Uncertainties.Add(uncertainty);
        }
    }

    /// <summary>Marks the loop complete and stores the final narrative. Idempotent.</summary>
    public void Complete(ReviewNarrative narrative)
    {
        lock (_Gate)
        {
            Narrative ??= narrative;
            Done = true;
        }
    }

    /// <summary>Builds the run result; narrative defaults to an empty one when the loop never called task_done.</summary>
    public ReviewResult ToResult(string reviewDepth, string? ruleBookVersion = null)
        => new()
        {
            Narrative = Narrative ?? new ReviewNarrative(),
            Findings = Findings,
            Uncertainties = Uncertainties,
            ReviewDepth = reviewDepth,
            RuleBookVersion = ruleBookVersion,
        };

}

/// <summary>One JSONL line: run metadata plus the recorded finding.</summary>
internal sealed record FindingEnvelope(Guid? RunId, string? HeadSha, DateTimeOffset RecordedAt, RichFinding Finding);