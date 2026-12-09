namespace ReviewForge.Core.Domain;

internal static class SourcePublicationValidation
{
    internal static void Validate(FixSourceWrite[] writes, IReadOnlyDictionary<string, FixSourceTargetIntent> targets)
    {
        if (writes is null || targets is null
            || targets.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is not { } target
                || string.IsNullOrWhiteSpace(target.NewBody) || string.IsNullOrWhiteSpace(target.UpdateBody)
                || (target.NewAnchor is not null && !FixContinuationSelection.ValidAnchor(target.NewAnchor))
                || target.ExistingThreadId is <= 0
                || (target.ExistingThreadId is null && (target.ExistingAnchor is not null || target.ExistingBody is not null))
                || (target.ExistingThreadId is not null && string.IsNullOrWhiteSpace(target.ExistingBody))
                || (target.ExistingAnchor is not null && !FixContinuationSelection.ValidAnchor(target.ExistingAnchor)))
            || writes.Select(w => w.Id).Distinct(StringComparer.Ordinal).Count() != writes.Length
            || writes.Any(w => string.IsNullOrWhiteSpace(w.Id) || w.ThreadId <= 0 || w.Root is null
                || string.IsNullOrWhiteSpace(w.Root.AuthorId) || !Enum.IsDefined(w.Root.Origin)
                || (w.ExpectedHuman is not null && w.ExpectedHuman.Origin != ThreadCommentOrigin.Human)
                || (w.Body is null && w.Status is null) || (w.Body is not null && string.IsNullOrWhiteSpace(w.Body))
                || (w.Status is { } status && !Enum.IsDefined(status))))
            throw new ArgumentException("Malformed source delivery intent.");
    }
}
