using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.AI;

namespace ReviewForge.Infrastructure.Chat;

public enum ChatProviderKind
{
    Unspecified,
    OpenAiCodex,
    OpenAi,
}

public static class ChatProviderKindExtensions
{
    public static bool TryParseConfigurationValue(string? value, out ChatProviderKind provider)
    {
        provider = value?.ToLowerInvariant() switch
        {
            "openai-codex" => ChatProviderKind.OpenAiCodex,
            "openai" => ChatProviderKind.OpenAi,
            _ => ChatProviderKind.Unspecified,
        };
        return provider != ChatProviderKind.Unspecified;
    }
}

/// <summary>
/// Typed reasoning-provider configuration. Provider format: "openai-codex" (OAuth file
/// credential) or "openai" (API key from OPENAI_API_KEY). Model may carry a routing
/// prefix ("openai-codex:gpt-5.6-luna") — stripped before addressing the model.
/// </summary>
public sealed class ChatProviderOptions : IValidatableObject
{
    public const string SectionName = "Reasoning";

    [Required]
    public required ChatProviderKind Provider { get; init; }

    private string? _Model;
    private string? _FollowUpModel;

    /// <summary>Full-tier model; retained as an alias for legacy configuration and callers.</summary>
    [Required]
    public string Model
    {
        get => Models.Full.Model ?? _Model ?? string.Empty;
        init => _Model = value;
    }

    /// <summary>Legacy alias for the optional Fast-tier model. Blank aliases the Full client.</summary>
    public string? FollowUpModel
    {
        get => Models.Fast.Model ?? _FollowUpModel;
        init => _FollowUpModel = value;
    }

    public ChatModelsOptions Models { get; init; } = new();

    /// <summary>Bound from legacy Review:ReasoningEffort by the host; null keeps provider defaults.</summary>
    public ReasoningEffort? LegacyReasoningEffort { get; init; }

    /// <summary>OAuth credential file for openai-codex; defaults to ~/.codex/auth.json.</summary>
    public string? CredentialPath { get; init; }

    /// <summary>
    /// Process-wide cap on concurrent provider HTTP requests (across both model tiers).
    /// Defaults to Host:WorkerCount × 2 during options post-configuration.
    /// </summary>
    [Range(1, 10_000)]
    public int MaxConcurrentRequests { get; set; }

    /// <summary>Seconds a request waits for a governor slot before the run fails with a
    /// visible <see cref="LlmGovernorTimeoutException"/>. Default 300.</summary>
    [Range(1, 3_600)]
    public int GovernorAcquireTimeoutSeconds { get; init; } = 300;

    public static string DefaultCredentialPath()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "auth.json");

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Provider is not ChatProviderKind.OpenAiCodex and not ChatProviderKind.OpenAi)
        {
            yield return new ValidationResult(
                "Reasoning:Provider must be openai-codex or openai",
                [nameof(Provider)]);
        }

        foreach (var (name, effort) in new[]
                 {
                     ("Models:Full:ReasoningEffort", Models.Full.ReasoningEffort),
                     ("Models:Fast:ReasoningEffort", Models.Fast.ReasoningEffort),
                     ("Review:ReasoningEffort", LegacyReasoningEffort),
                 })
        {
            if (effort is { } value && !Enum.IsDefined(value))
                yield return new ValidationResult($"{name} must be a defined reasoning effort", [name]);
        }

        if (string.IsNullOrWhiteSpace(Model))
        {
            yield break; // [Required] reports a missing Model cleanly; nothing to cross-check
        }

        if (!string.IsNullOrWhiteSpace(FollowUpModel)
            && !string.Equals(ProviderPrefix(FollowUpModel), ProviderPrefix(Model), StringComparison.Ordinal))
        {
            yield return new ValidationResult(
                "FollowUpModel must use the same provider routing prefix as Model " +
                $"(got '{FollowUpModel}' vs '{Model}')",
                [nameof(FollowUpModel)]);
        }
    }

    /// <summary>The routing prefix before ':' (empty when absent); the provider decides
    /// the transport, so a cross-prefix pair would silently hit the wrong endpoint.</summary>
    private static string ProviderPrefix(string model)
        => model.Split(':', 2) is [var prefix, _] ? prefix : string.Empty;
}

public sealed class ChatModelsOptions
{
    public ChatModelOptions Full { get; init; } = new();
    public ChatModelOptions Fast { get; init; } = new();
}

public sealed class ChatModelOptions
{
    public string? Model { get; init; }
    public ReasoningEffort? ReasoningEffort { get; init; }
}
