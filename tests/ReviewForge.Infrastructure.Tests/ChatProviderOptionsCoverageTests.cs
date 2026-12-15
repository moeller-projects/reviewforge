using System.ComponentModel.DataAnnotations;
using ReviewForge.Infrastructure.Chat;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class ChatProviderOptionsCoverageTests
{
    [Theory]
    [InlineData("openai", ChatProviderKind.OpenAi)]
    [InlineData("OPENAI-CODEX", ChatProviderKind.OpenAiCodex)]
    public void Configuration_provider_names_parse_case_insensitively(string value, ChatProviderKind expected)
    {
        Assert.True(ChatProviderKindExtensions.TryParseConfigurationValue(value, out var provider));
        Assert.Equal(expected, provider);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("codex")]
    public void Unknown_configuration_provider_name_is_rejected(string? value)
    {
        Assert.False(ChatProviderKindExtensions.TryParseConfigurationValue(value, out var provider));
        Assert.Equal(ChatProviderKind.Unspecified, provider);
    }

    [Fact]
    public void Provider_validation_accepts_matching_and_unprefixed_models()
    {
        var withPrefix = new ChatProviderOptions
        {
            Provider = ChatProviderKind.OpenAi,
            Models = new() { Full = new() { Model = "openai:gpt-5" }, Fast = new() { Model = "openai:gpt-5-mini" } },
        };
        var withoutPrefix = new ChatProviderOptions
        {
            Provider = ChatProviderKind.OpenAiCodex,
            Models = new() { Full = new() { Model = "gpt-5" }, Fast = new() { Model = "gpt-5-mini" } },
        };

        Assert.Empty(withPrefix.Validate(new ValidationContext(withPrefix)));
        Assert.Empty(withoutPrefix.Validate(new ValidationContext(withoutPrefix)));
    }

    [Fact]
    public void Provider_validation_reports_invalid_kind_and_mismatched_model_prefix()
    {
        var options = new ChatProviderOptions
        {
            Provider = (ChatProviderKind)99,
            Models = new() { Full = new() { Model = "openai:gpt-5" }, Fast = new() { Model = "openai-codex:gpt-5-mini" } },
        };

        var failures = options.Validate(new ValidationContext(options)).ToArray();

        Assert.Equal(2, failures.Length);
        Assert.Contains(failures, failure => failure.MemberNames.Contains(nameof(options.Provider)));
        Assert.Contains(failures, failure => failure.MemberNames.Contains("Models:Fast:Model"));
    }
}
