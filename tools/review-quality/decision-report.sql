-- Latest effective decisions per candidate in completed successful review runs.
-- Identity matches FindingDecisionService.ResolveFindings / SqliteFindingStore.History.
WITH scoped AS (
    SELECT Id, HeadSha, FindingObservationsJson FROM Runs
    WHERE Pipeline IN ('Review', 'ReviewDraft') AND CompletedAt IS NOT NULL AND Success=1
), candidates AS (
    SELECT r.Id RunId, r.HeadSha,
        lower(replace(json_extract(o.value, '$.id'), '-', '')) FindingId,
        lower(COALESCE(NULLIF(json_extract(json_extract(o.value, '$.findingJson'), '$.ruleId'), ''), '<unknown>')) RuleId
    FROM scoped r, json_each(r.FindingObservationsJson) o
    UNION ALL
    SELECT r.Id, r.HeadSha, f.DedupeKey, lower(f.RuleId)
    FROM scoped r JOIN Findings f ON f.RunId=r.Id
    WHERE r.FindingObservationsJson IS NULL AND f.FindingJson IS NOT NULL
), effective AS (
    SELECT c.*, COALESCE(d.State, 'Pending') State
    FROM candidates c LEFT JOIN FindingDecisions d
        ON d.RunId=c.RunId AND d.FindingId=c.FindingId AND d.HeadSha=c.HeadSha
        AND d.Version=(SELECT MAX(v.Version) FROM FindingDecisions v
            WHERE v.RunId=c.RunId AND v.FindingId=c.FindingId)
)
SELECT RuleId ruleId, COUNT(*) candidates, COUNT(DISTINCT RunId) runs,
    SUM(State='Approved') approved, SUM(State='Rejected') rejected,
    SUM(State='Pending') pending, SUM(State='Deferred') deferred,
    1.0 * SUM(State='Approved') / NULLIF(SUM(State IN ('Approved', 'Rejected')), 0) acceptanceRate
FROM effective GROUP BY RuleId ORDER BY RuleId;
