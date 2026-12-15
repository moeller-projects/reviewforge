namespace ReviewForge.Core.Reasoning;

/// <summary>Comparison cannot include all evidence within its input limit; no discussions are omitted.</summary>
public sealed class ComparisonPromptTooLargeException(long actualChars, int limit)
    : InvalidOperationException($"Comparison prompt is {actualChars} characters, exceeding the {limit}-character limit; no discussions were omitted.");
