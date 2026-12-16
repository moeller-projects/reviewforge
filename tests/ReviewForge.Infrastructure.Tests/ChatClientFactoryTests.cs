using System.ClientModel;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI.Responses;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Chat;
using ReviewForge.Infrastructure.Codex;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

[Collection(EnvironmentVariableCollection.Name)]
public class ChatClientFactoryTests
{
    [Theory]
    [InlineData("openai-codex:gpt-5.6-luna", "gpt-5.6-luna")]
    [InlineData("openai:gpt-5", "gpt-5")]
    [InlineData("gpt-5", "gpt-5")]
    [InlineData("other:model", "other:model")]
    public void ResolveModelName_strips_only_openai_prefixes(string configured, string expected)
        => Assert.Equal(expected, ChatClientFactory.ResolveModelName(configured));

    [Fact]
    public void Transport_retry_classification_preserves_transient_boundaries()
    {
        var factory = new ChatClientFactory(new ChatProviderOptions {Provider = ChatProviderKind.OpenAi, Models = new() { Full = new() { Model = "m" } }});

        Assert.True(factory.IsTransientFailure(new HttpRequestException("connection lost")));
        Assert.True(factory.IsTransientFailure(new HttpRequestException("timeout", null, HttpStatusCode.RequestTimeout)));
        Assert.True(factory.IsTransientFailure(new HttpRequestException("throttled", null, HttpStatusCode.TooManyRequests)));
        Assert.True(factory.IsTransientFailure(new HttpRequestException("server", null, HttpStatusCode.InternalServerError)));
        Assert.True(factory.IsTransientFailure(new TimeoutException()));
        Assert.False(factory.IsTransientFailure(new HttpRequestException("bad request", null, HttpStatusCode.BadRequest)));
        Assert.False(factory.IsTransientFailure(new InvalidOperationException()));
    }

    [Theory]
    [InlineData(ChatTier.Full, ReasoningEffort.High)]
    [InlineData(ChatTier.Fast, ReasoningEffort.Low)]
    public void Grouped_tier_efforts_select_configured_effort(ChatTier tier, ReasoningEffort expected)
    {
        using var factory = new ChatClientFactory(new ChatProviderOptions
        {
            Provider = ChatProviderKind.OpenAiCodex,
            Models = new()
            {
                Full = new() { Model = "openai-codex:full", ReasoningEffort = ReasoningEffort.High },
                Fast = new() { Model = "openai-codex:fast", ReasoningEffort = ReasoningEffort.Low },
            },
        });
        IChatClientFactory port = factory;

        var options = port.CreateChatOptions(tier);

        Assert.Equal(tier == ChatTier.Full ? "full" : "fast", options.ModelId);
        Assert.Equal(expected, options.Reasoning!.Effort);
        Assert.Equal(ReasoningOutput.Full, options.Reasoning.Output);
        Assert.Equal(expected, port.CreateChatOptions(tier).Reasoning!.Effort);
        Assert.NotSame(factory.Create(ChatTier.Full), factory.Create(ChatTier.Fast));
    }

    [Theory]
    [InlineData(null, ReasoningEffort.High)]
    [InlineData(ReasoningEffort.None, ReasoningEffort.None)]
    public void Fast_effort_inherits_independently_without_creating_another_transport(
        ReasoningEffort? fastEffort, ReasoningEffort expected)
    {
        using var factory = new ChatClientFactory(new ChatProviderOptions
        {
            Provider = ChatProviderKind.OpenAiCodex,
            Models = new()
            {
                Full = new() { Model = "openai-codex:full", ReasoningEffort = ReasoningEffort.High },
                Fast = new() { ReasoningEffort = fastEffort },
            },
        });

        Assert.Equal("full", factory.CreateChatOptions(ChatTier.Fast).ModelId);
        Assert.Equal(expected, factory.CreateChatOptions(ChatTier.Fast).Reasoning!.Effort);
        Assert.Same(factory.Create(ChatTier.Full), factory.Create(ChatTier.Fast));
    }

    [Fact]
    public void Fast_model_inherits_full_effort()
    {
        using var factory = new ChatClientFactory(new ChatProviderOptions
        {
            Provider = ChatProviderKind.OpenAi,
            Models = new()
            {
                Full = new() { Model = "full", ReasoningEffort = ReasoningEffort.High },
                Fast = new() { Model = "fast" },
            },
        });

        Assert.Equal("fast", factory.CreateChatOptions(ChatTier.Fast).ModelId);
        Assert.Equal(ReasoningEffort.High, factory.CreateChatOptions(ChatTier.Fast).Reasoning!.Effort);
    }

    [Theory]
    [InlineData(ChatTier.Full)]
    [InlineData(ChatTier.Fast)]
    public void Unconfigured_effort_preserves_provider_default(ChatTier tier)
    {
        using var factory = new ChatClientFactory(new ChatProviderOptions
        {
            Provider = ChatProviderKind.OpenAi, Models = new() { Full = new() { Model = "full" } },
        });

        var reasoning = factory.CreateChatOptions(tier).Reasoning;
        Assert.NotNull(reasoning);
        Assert.Null(reasoning.Effort);
        Assert.Equal(ReasoningOutput.Full, reasoning.Output);
    }

    [Theory]
    [InlineData("Full")]
    [InlineData("Fast")]
    public void Undefined_efforts_fail_direct_options_validation(string tier)
    {
        var options = new ChatProviderOptions
        {
            Provider = ChatProviderKind.OpenAi, MaxConcurrentRequests = 1,
            Models = new()
            {
                Full = new() { Model = "full", ReasoningEffort = tier == "Full" ? (ReasoningEffort)999 : null },
                Fast = new() { ReasoningEffort = tier == "Fast" ? (ReasoningEffort)999 : null },
            },
        };
        var results = new List<ValidationResult>();

        Assert.False(Validator.TryValidateObject(options, new ValidationContext(options), results, true));
        Assert.Contains(results, result => result.ErrorMessage!.Contains("ReasoningEffort"));
    }

    [Fact]
    public void Grouped_options_still_require_a_full_model_for_direct_callers()
    {
        var options = new ChatProviderOptions
        {
            Provider = ChatProviderKind.OpenAi, MaxConcurrentRequests = 1,
            Models = new() { Fast = new() { Model = "fast" } },
        };
        var results = new List<ValidationResult>();

        Assert.False(Validator.TryValidateObject(options, new ValidationContext(options), results, true));
        Assert.Contains(results, result => result.MemberNames.Contains("Models:Full:Model"));
    }

    [Fact]
    public void Grouped_prefix_mismatch_fails_data_annotation_validation()
    {
        var options = new ChatProviderOptions
        {
            Provider = ChatProviderKind.OpenAi, MaxConcurrentRequests = 1,
            Models = new()
            {
                Full = new() { Model = "openai:full" },
                Fast = new() { Model = "openai-codex:fast" },
            },
        };
        var results = new List<ValidationResult>();

        Assert.False(Validator.TryValidateObject(options, new ValidationContext(options), results, true));
        Assert.Contains(results, result => result.ErrorMessage!.Contains("prefix"));
    }

    [Fact]
    public void ModelName_uses_resolved_model()
    {
        var factory = new ChatClientFactory(new ChatProviderOptions {Provider = ChatProviderKind.OpenAi, Models = new() { Full = new() { Model = "openai:gpt-5" } }});
        Assert.Equal("gpt-5", factory.ModelName(ChatTier.Full));
    }

    [Fact]
    public void Unknown_provider_throws()
    {
        var factory = new ChatClientFactory(new ChatProviderOptions {Provider = (ChatProviderKind)99, Models = new() { Full = new() { Model = "m" } } });
        Assert.Throws<InvalidOperationException>(() => factory.Create(ChatTier.Full));
    }

    [Fact]
    public void Openai_without_api_key_throws()
    {
        var previous = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", null);
        try
        {
            var factory = new ChatClientFactory(new ChatProviderOptions {Provider = ChatProviderKind.OpenAi, Models = new() { Full = new() { Model = "gpt-5" } } });
            Assert.Throws<InvalidOperationException>(() => factory.Create(ChatTier.Full));
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", previous);
        }
    }

    [Fact]
    public void Openai_with_api_key_builds_client()
    {
        var previous = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-key");
        try
        {
            var factory = new ChatClientFactory(new ChatProviderOptions {Provider = ChatProviderKind.OpenAi, Models = new() { Full = new() { Model = "gpt-5" } } });
            Assert.NotNull(factory.Create(ChatTier.Full));
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", previous);
        }
    }

    [Fact]
    public void Codex_builds_client_without_io()
    {
        var factory = new ChatClientFactory(new ChatProviderOptions
        {
            Provider = ChatProviderKind.OpenAiCodex,
            Models = new() { Full = new() { Model = "openai-codex:gpt-5.6-luna" } },
            CredentialPath = Path.Combine(Path.GetTempPath(), "unused-auth.json"),
        });
        Assert.NotNull(factory.Create(ChatTier.Full));
        Assert.Equal("gpt-5.6-luna", factory.ModelName(ChatTier.Full));
    }

    [Fact]
    public void Create_returns_same_instance()
    {
        var previous = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-key");
        try
        {
            var factory = new ChatClientFactory(new ChatProviderOptions {Provider = ChatProviderKind.OpenAi, Models = new() { Full = new() { Model = "gpt-5" } } });
            var a = factory.Create(ChatTier.Full);
            var b = factory.Create(ChatTier.Full);
            Assert.Same(a, b);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", previous);
        }
    }

    [Fact]
    public void Codex_returns_same_instance()
    {
        var factory = new ChatClientFactory(new ChatProviderOptions
        {
            Provider = ChatProviderKind.OpenAiCodex,
            Models = new() { Full = new() { Model = "openai-codex:gpt-5.6-luna" } },
            CredentialPath = Path.Combine(Path.GetTempPath(), "unused-auth.json"),
        });
        var a = factory.Create(ChatTier.Full);
        var b = factory.Create(ChatTier.Full);
        Assert.Same(a, b);
    }

    [Fact]
    public void Dispose_before_create_does_not_throw()
    {
        var factory = new ChatClientFactory(new ChatProviderOptions {Provider = (ChatProviderKind)99, Models = new() { Full = new() { Model = "m" } } });
        factory.Dispose();
    }

    [Fact]
    public void Dispose_after_create_does_not_throw()
    {
        var factory = new ChatClientFactory(new ChatProviderOptions
        {
            Provider = ChatProviderKind.OpenAiCodex,
            Models = new() { Full = new() { Model = "openai-codex:gpt-5.6-luna" } },
            CredentialPath = Path.Combine(Path.GetTempPath(), "unused-auth.json"),
        });
        factory.Create(ChatTier.Full);
        factory.Dispose();
    }

    [Fact]
    public void Dispose_after_both_tiers_created_does_not_throw()
    {
        var previous = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-key");
        try
        {
            var factory = new ChatClientFactory(new ChatProviderOptions
            {
                Provider = ChatProviderKind.OpenAi, Models = new() { Full = new() { Model = "gpt-5" }, Fast = new() { Model = "gpt-5-mini" } },
            });
            factory.Create(ChatTier.Full);
            factory.Create(ChatTier.Fast);
            factory.Dispose();
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", previous);
        }
    }

    [Fact]
    public void Fast_tier_aliases_full_when_followup_model_unset()
    {
        var previous = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-key");
        try
        {
            var factory = new ChatClientFactory(new ChatProviderOptions {Provider = ChatProviderKind.OpenAi, Models = new() { Full = new() { Model = "gpt-5" } } });

            Assert.Equal("gpt-5", factory.ModelName(ChatTier.Fast));
            Assert.Same(factory.Create(ChatTier.Full), factory.Create(ChatTier.Fast));
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", previous);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Fast_tier_aliases_full_when_fast_model_is_blank(string? fastModel)
    {
        var previous = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-key");
        try
        {
            var factory = new ChatClientFactory(new ChatProviderOptions
            {
                Provider = ChatProviderKind.OpenAi,
                Models = new() { Full = new() { Model = "gpt-5" }, Fast = new() { Model = fastModel } },
            });

            Assert.Equal("gpt-5", factory.ModelName(ChatTier.Fast));
            Assert.Same(factory.Create(ChatTier.Full), factory.Create(ChatTier.Fast));
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", previous);
        }
    }

    [Fact]
    public void Fast_tier_uses_distinct_client_and_model_when_followup_configured()
    {
        var previous = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-key");
        try
        {
            var factory = new ChatClientFactory(new ChatProviderOptions
            {
                Provider = ChatProviderKind.OpenAi, Models = new() { Full = new() { Model = "gpt-5" }, Fast = new() { Model = "gpt-5-mini" } },
            });

            Assert.Equal("gpt-5", factory.ModelName(ChatTier.Full));
            Assert.Equal("gpt-5-mini", factory.ModelName(ChatTier.Fast));
            Assert.NotSame(factory.Create(ChatTier.Full), factory.Create(ChatTier.Fast));
            Assert.Same(factory.Create(ChatTier.Fast), factory.Create(ChatTier.Fast)); // cached per tier
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", previous);
        }
    }

    [Fact]
    public void Mismatched_provider_prefixes_are_rejected()
    {
        var options = new ChatProviderOptions
        {
            Provider = ChatProviderKind.OpenAiCodex,
            Models = new() { Full = new() { Model = "openai-codex:gpt-5.6-luna" }, Fast = new() { Model = "openai:gpt-5-mini" } },
            MaxConcurrentRequests = 1,
        };

        var results = new List<ValidationResult>();
        var valid = Validator.TryValidateObject(
            options, new ValidationContext(options), results, validateAllProperties: true);

        Assert.False(valid);
        Assert.Contains(results, r => r.MemberNames.Contains("Models:Fast:Model"));
    }

    [Fact]
    public void Matching_provider_prefixes_validate()
    {
        var options = new ChatProviderOptions
        {
            Provider = ChatProviderKind.OpenAiCodex,
            Models = new() { Full = new() { Model = "openai-codex:gpt-5.6-luna" }, Fast = new() { Model = "openai-codex:gpt-5.6-luna-mini" } },
            MaxConcurrentRequests = 1,
        };

        var results = new List<ValidationResult>();
        var valid = Validator.TryValidateObject(
            options, new ValidationContext(options), results, validateAllProperties: true);

        Assert.True(valid);
        Assert.Empty(results);
    }

    [Fact]
    public void Default_credential_path_points_into_user_profile()
        => Assert.EndsWith(Path.Combine(".codex", "auth.json"), ChatProviderOptions.DefaultCredentialPath());

    [Fact]
    public void Codex_debug_flag_in_production_throws()
    {
        var debug = Environment.GetEnvironmentVariable(CodexHttpDebugHandler.EnvironmentVariable);
        var aspnet = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable(CodexHttpDebugHandler.EnvironmentVariable, "1");
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Production");
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", null);
            var factory = new ChatClientFactory(new ChatProviderOptions
            {
                Provider = ChatProviderKind.OpenAiCodex,
                Models = new() { Full = new() { Model = "openai-codex:gpt-5.6-luna" } },
                CredentialPath = Path.Combine(Path.GetTempPath(), "unused-auth.json"),
            });

            var ex = Assert.Throws<InvalidOperationException>(() => factory.Create(ChatTier.Full));

            Assert.Contains("refused in Production", ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(CodexHttpDebugHandler.EnvironmentVariable, debug);
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", aspnet);
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", dotnet);
        }
    }

    [Fact]
    public void Codex_debug_flag_honors_dotnet_production_when_aspnet_conflicts()
    {
        var debug = Environment.GetEnvironmentVariable(CodexHttpDebugHandler.EnvironmentVariable);
        var aspnet = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable(CodexHttpDebugHandler.EnvironmentVariable, "1");
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", "Production");
            var factory = new ChatClientFactory(new ChatProviderOptions
            {
                Provider = ChatProviderKind.OpenAiCodex,
                Models = new() { Full = new() { Model = "openai-codex:gpt-5.6-luna" } },
                CredentialPath = Path.Combine(Path.GetTempPath(), "unused-auth.json"),
            });

            var ex = Assert.Throws<InvalidOperationException>(() => factory.Create(ChatTier.Full));

            Assert.Contains("refused in Production", ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(CodexHttpDebugHandler.EnvironmentVariable, debug);
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", aspnet);
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", dotnet);
        }
    }

    [Fact]
    public void Codex_debug_flag_outside_production_attaches_handler()
    {
        var debug = Environment.GetEnvironmentVariable(CodexHttpDebugHandler.EnvironmentVariable);
        var aspnet = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable(CodexHttpDebugHandler.EnvironmentVariable, "1");
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", null);
            var factory = new ChatClientFactory(new ChatProviderOptions
            {
                Provider = ChatProviderKind.OpenAiCodex,
                Models = new() { Full = new() { Model = "openai-codex:gpt-5.6-luna" } },
                CredentialPath = Path.Combine(Path.GetTempPath(), "unused-auth.json"),
            });

            Assert.NotNull(factory.Create(ChatTier.Full));
        }
        finally
        {
            Environment.SetEnvironmentVariable(CodexHttpDebugHandler.EnvironmentVariable, debug);
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", aspnet);
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", dotnet);
        }
    }

    [Fact]
    public async Task Codex_nonstreaming_entry_aggregates_underlying_provider_stream_usage()
    {
        var directory = Path.Combine(Path.GetTempPath(), "reviewforge-profile-codex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var credentialPath = Path.Combine(directory, "auth.json");
            File.WriteAllText(credentialPath, JsonSerializer.Serialize(new { tokens = new {
                access_token = CodexCredentialTests.Jwt(DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds()),
                refresh_token = "private-refresh", account_id = "private-account" } }));
            var handler = new StreamingResponseHandler("""
                event: response.completed
                data: {"type":"response.completed","sequence_number":0,"response":{"id":"resp_1","object":"response","created_at":1760000000,"status":"completed","model":"gpt-5","output":[],"usage":{"input_tokens":8,"input_tokens_details":{"cached_tokens":3},"output_tokens":4,"output_tokens_details":{"reasoning_tokens":2},"total_tokens":12}}}

                """);
            using var factory = new ChatClientFactory(new ChatProviderOptions {
                Provider = ChatProviderKind.OpenAiCodex, Models = new() { Full = new() { Model = "gpt-5" } }, CredentialPath = credentialPath }, handler);
            var response = await factory.Create(ChatTier.Full).GetResponseAsync([new ChatMessage(ChatRole.User, "private-source")],
                new ChatOptions { ModelId = "gpt-5" }, TestContext.Current.CancellationToken);
            Assert.Equal(8, response.Usage!.InputTokenCount);
            Assert.Equal(4, response.Usage.OutputTokenCount);
            Assert.Equal(12, response.Usage.TotalTokenCount);
            Assert.Equal(3, response.Usage.CachedInputTokenCount);
            Assert.Equal(2, response.Usage.ReasoningTokenCount);
            Assert.Null(response.ConversationId);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData(ChatProviderKind.OpenAi, HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(ChatProviderKind.OpenAiCodex, HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(ChatProviderKind.OpenAi, HttpStatusCode.RequestTimeout, true)]
    [InlineData(ChatProviderKind.OpenAi, HttpStatusCode.TooManyRequests, true)]
    [InlineData(ChatProviderKind.OpenAi, HttpStatusCode.BadRequest, false)]
    public async Task Sdk_does_not_hide_transient_generation_retries_from_agent_budgets(ChatProviderKind provider, HttpStatusCode status, bool transient)
    {
        var previous = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-key");
        var directory = Path.Combine(Path.GetTempPath(), "reviewforge-retry-budget-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var credentialPath = Path.Combine(directory, "auth.json");
            File.WriteAllText(credentialPath, JsonSerializer.Serialize(new { tokens = new
            {
                access_token = CodexCredentialTests.Jwt(DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds()),
                refresh_token = "refresh", account_id = "account",
            } }));
            var handler = new CaptureRequestHandler(status);
            using var factory = new ChatClientFactory(new ChatProviderOptions
            {
                Provider = provider, Models = new() { Full = new() { Model = "gpt-5" } }, CredentialPath = credentialPath,
            }, handler);

            var error = await Assert.ThrowsAsync<ClientResultException>(() => factory.Create(ChatTier.Fast).GetResponseAsync(
                [new(ChatRole.User, "verify")], new() { ModelId = "gpt-5" }, TestContext.Current.CancellationToken));

            Assert.Single(handler.RequestBodies);
            Assert.Equal(transient, factory.IsTransientFailure(error));
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", previous);
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Codex_request_disables_storage_and_enables_streaming()
    {
        var directory = Path.Combine(Path.GetTempPath(), "reviewforge-chat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var credentialPath = Path.Combine(directory, "auth.json");
            File.WriteAllText(credentialPath, JsonSerializer.Serialize(new
            {
                tokens = new
                {
                    access_token = CodexCredentialTests.Jwt(DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds()),
                    refresh_token = "refresh",
                    account_id = "account",
                },
            }));
            var handler = new CaptureRequestHandler();
            using var factory = new ChatClientFactory(new ChatProviderOptions
            {
                Provider = ChatProviderKind.OpenAiCodex,
                Models = new() { Full = new() { Model = "openai-codex:gpt-5.6-luna", ReasoningEffort = ReasoningEffort.High } },
                CredentialPath = credentialPath,
            }, handler);

            var options = factory.CreateChatOptions(ChatTier.Full);
            options.RawRepresentationFactory = _ => new CreateResponseOptions
            {
                StoredOutputEnabled = true, StreamingEnabled = false,
            };
            var exception = await Assert.ThrowsAsync<ClientResultException>(() =>
                factory.Create(ChatTier.Full).GetResponseAsync([new ChatMessage(ChatRole.User, "review")], options, TestContext.Current.CancellationToken));

            Assert.Equal((int) HttpStatusCode.BadRequest, exception.Status);
            using var body = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
            Assert.False(body.RootElement.GetProperty("store").GetBoolean());
            Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
            Assert.Equal("gpt-5.6-luna", body.RootElement.GetProperty("model").GetString());
            Assert.Equal("high", body.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, "failed")]
    [InlineData(true, "failed")]
    [InlineData(false, "incomplete")]
    [InlineData(true, "incomplete")]
    public async Task Typed_provider_failure_status_does_not_require_profiling(bool streaming, string status)
    {
        var previous = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-key");
        try
        {
            var response = JsonSerializer.Serialize(new { id = "resp_1", @object = "response", created_at = 1760000000,
                status, model = "gpt-5", output = Array.Empty<object>(),
                error = status == "failed" ? new { code = "server_error", message = "private-provider-error" } : null,
                incomplete_details = status == "incomplete" ? new { reason = "max_output_tokens" } : null });
            var eventBody = "event: response." + status + "\ndata: {\"type\":\"response." + status + "\",\"sequence_number\":0,\"response\":" + response + "}";
            using HttpMessageHandler handler = streaming ? new StreamingResponseHandler(eventBody) : new JsonResponseHandler(response);
            using var factory = new ChatClientFactory(new ChatProviderOptions { Provider = ChatProviderKind.OpenAi, Models = new() { Full = new() { Model = "gpt-5" } } }, handler);
            var client = factory.Create(ChatTier.Full);
            if (streaming)
            {
                var updates = new List<ChatResponseUpdate>();
                await foreach (var update in client.GetStreamingResponseAsync([], cancellationToken: TestContext.Current.CancellationToken))
                    updates.Add(update);
                Assert.Contains(updates, update => update.ResponseId == "resp_1");
                Assert.All(updates, update => Assert.False(update.AdditionalProperties?.ContainsKey("reviewforge.profile.outcome") ?? false));
            }
            else
            {
                var result = await client.GetResponseAsync([], cancellationToken: TestContext.Current.CancellationToken);
                Assert.Equal("resp_1", result.ResponseId);
                Assert.False(result.AdditionalProperties?.ContainsKey("reviewforge.profile.outcome") ?? false);
            }

        }
        finally { Environment.SetEnvironmentVariable("OPENAI_API_KEY", previous); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Responses_factory_preserves_raw_options_and_rejects_remote_history(bool streaming)
    {
        var previous = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-key");
        try
        {
            using var handler = new CaptureRequestHandler(HttpStatusCode.BadRequest);
            using var factory = new ChatClientFactory(new ChatProviderOptions
            {
                Provider = ChatProviderKind.OpenAi,
                Models = new() { Full = new() { Model = "gpt-5" } },
            }, handler);
            var client = factory.Create(ChatTier.Full);
            async Task SendAsync(ChatOptions options)
            {
                if (streaming)
                {
                    await foreach (var _ in client.GetStreamingResponseAsync(
                                       [new(ChatRole.User, "continue")], options, TestContext.Current.CancellationToken)) { }
                }
                else
                {
                    await client.GetResponseAsync([new(ChatRole.User, "continue")], options,
                        TestContext.Current.CancellationToken);
                }
            }

            foreach (var id in new[] { "conv_session", "resp_previous" })
                await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(new() { ConversationId = id }));
            foreach (var raw in new CreateResponseOptions[]
                     {
                         new() { PreviousResponseId = "resp_previous" },
                         new() { ConversationOptions = new("conv_session") },
                     })
                await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(new() { RawRepresentationFactory = _ => raw }));
            Assert.Empty(handler.RequestBodies);

            IChatClient? rawOwner = null;
            await Assert.ThrowsAsync<ClientResultException>(() => SendAsync(new()
            {
                ModelId = "chat-model",
                Instructions = "chat instructions",
                RawRepresentationFactory = owner =>
                {
                    rawOwner = owner;
                    return new CreateResponseOptions
                    {
                        Model = "raw-model", Instructions = "raw instructions", StoredOutputEnabled = true,
                    };
                },
            }));

            Assert.NotNull(rawOwner!.GetService<ResponsesClient>());
            using var body = JsonDocument.Parse(Assert.Single(handler.RequestBodies));
            Assert.Equal("raw-model", body.RootElement.GetProperty("model").GetString());
            Assert.Equal($"raw instructions{Environment.NewLine}chat instructions",
                body.RootElement.GetProperty("instructions").GetString());
            Assert.False(body.RootElement.GetProperty("store").GetBoolean());
            Assert.False(body.RootElement.TryGetProperty("previous_response_id", out _));
            Assert.False(body.RootElement.TryGetProperty("conversation", out _));
        }
        finally { Environment.SetEnvironmentVariable("OPENAI_API_KEY", previous); }
    }

    [Fact]
    public async Task Responses_request_preserves_multimodal_user_content()
    {
        var previous = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-key");
        try
        {
            var handler = new JsonResponseHandler("""
                {"id":"resp_1","object":"response","created_at":1760000000,"status":"completed","model":"gpt-5","output":[],"usage":{"input_tokens":1,"output_tokens":1,"total_tokens":2}}
                """);
            using var factory = new ChatClientFactory(new ChatProviderOptions
            {
                Provider = ChatProviderKind.OpenAi,
                Models = new() { Full = new() { Model = "gpt-5" } },
            }, handler);
            var message = new ChatMessage(ChatRole.User, (string?)null);
            message.Contents.Add(new TextContent("describe this image"));
            message.Contents.Add(new UriContent(new Uri("https://example.test/image.png"), "image/png"));

            await factory.Create(ChatTier.Full).GetResponseAsync([message], new ChatOptions { ModelId = "gpt-5" }, TestContext.Current.CancellationToken);

            using var body = JsonDocument.Parse(handler.RequestBody!);
            var content = body.RootElement.GetProperty("input")[0].GetProperty("content");
            Assert.Equal("input_text", content[0].GetProperty("type").GetString());
            Assert.Equal("input_image", content[1].GetProperty("type").GetString());
            Assert.Equal("https://example.test/image.png", content[1].GetProperty("image_url").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", previous);
        }
    }

    [Fact]
    public async Task Responses_background_response_can_resume_streaming()
    {
        var previous = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-key");
        try
        {
            var handler = new SequencedResponseHandler(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"id":"resp_1","object":"response","created_at":1760000000,"status":"in_progress","background":true,"model":"gpt-5","output":[]}""",
                        null,
                        "application/json"),
                },
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        event: response.output_text.delta
                        data: {"type":"response.output_text.delta","sequence_number":8,"item_id":"msg_1","output_index":0,"content_index":0,"delta":"resumed"}

                        event: response.completed
                        data: {"type":"response.completed","sequence_number":9,"response":{"id":"resp_1","object":"response","created_at":1760000000,"status":"completed","model":"gpt-5","output":[],"usage":{"input_tokens":2,"output_tokens":1,"total_tokens":3}}}

                        """, null, "text/event-stream"),
                });
            using var factory = new ChatClientFactory(new ChatProviderOptions
            {
                Provider = ChatProviderKind.OpenAi,
                Models = new() { Full = new() { Model = "gpt-5" } },
            }, handler);
            var client = factory.Create(ChatTier.Full);

            var initial = await client.GetResponseAsync([], new ChatOptions { ModelId = "gpt-5", AllowBackgroundResponses = true }, TestContext.Current.CancellationToken);
            Assert.NotNull(initial.ContinuationToken);

            var updates = new List<ChatResponseUpdate>();
            await foreach (var update in client.GetStreamingResponseAsync([], new ChatOptions
                               {
                                   ModelId = "gpt-5",
                                   AllowBackgroundResponses = true,
                                   ContinuationToken = initial.ContinuationToken,
                               }, TestContext.Current.CancellationToken))
            {
                updates.Add(update);
            }

            Assert.EndsWith("/responses/resp_1", handler.RequestUris[1].AbsolutePath);
            Assert.Contains(updates.SelectMany(update => update.Contents), content =>
                content is TextContent { Text: "resumed" });
            Assert.Contains(updates, update => update.ResponseId == "resp_1");
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", previous);
        }
    }

    [Fact]
    public async Task Responses_streaming_maps_text_and_completed_function_calls()
    {
        var previous = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-key");
        try
        {
            var handler = new StreamingResponseHandler("""
                event: response.created
                data: {"type":"response.created","sequence_number":0,"response":{"id":"resp_1","object":"response","created_at":1760000000,"status":"in_progress","model":"gpt-5","output":[]}}

                event: response.output_item.added
                data: {"type":"response.output_item.added","sequence_number":1,"output_index":0,"item":{"id":"msg_1","type":"message","status":"in_progress","role":"assistant","content":[]}}

                event: response.output_text.delta
                data: {"type":"response.output_text.delta","sequence_number":2,"item_id":"msg_1","output_index":0,"content_index":0,"delta":"hello"}

                event: response.output_item.added
                data: {"type":"response.output_item.added","sequence_number":3,"output_index":1,"item":{"id":"fc_1","type":"function_call","status":"in_progress","call_id":"call_1","name":"echo","arguments":""}}

                event: response.function_call_arguments.delta
                data: {"type":"response.function_call_arguments.delta","sequence_number":4,"item_id":"fc_1","output_index":1,"delta":"{\"value\":\"ok\"}"}

                event: response.function_call_arguments.done
                data: {"type":"response.function_call_arguments.done","sequence_number":5,"item_id":"fc_1","output_index":1,"arguments":"{\"value\":\"ok\"}"}

                event: response.output_item.done
                data: {"type":"response.output_item.done","sequence_number":6,"output_index":1,"item":{"id":"fc_1","type":"function_call","status":"completed","call_id":"call_1","name":"echo","arguments":"{\"value\":\"ok\"}"}}

                event: response.completed
                data: {"type":"response.completed","sequence_number":7,"response":{"id":"resp_1","object":"response","created_at":1760000000,"status":"completed","model":"gpt-5","output":[{"id":"msg_1","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"hello","annotations":[]}]},{"id":"fc_1","type":"function_call","status":"completed","call_id":"call_1","name":"echo","arguments":"{\"value\":\"ok\"}"}],"usage":{"input_tokens":2,"output_tokens":3,"total_tokens":5}}}

                """);
            using var factory = new ChatClientFactory(new ChatProviderOptions
            {
                Provider = ChatProviderKind.OpenAi,
                Models = new() { Full = new() { Model = "gpt-5" } },
            }, handler);
            var options = new ChatOptions
            {
                ModelId = "gpt-5",
                Tools = [AIFunctionFactory.Create(Echo, "echo")],
            };
            var updates = new List<ChatResponseUpdate>();
            await foreach (var update in factory.Create(ChatTier.Full).GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "review")], options, TestContext.Current.CancellationToken))
            {
                updates.Add(update);
            }

            Assert.Contains(updates.SelectMany(update => update.Contents), content =>
                content is TextContent { Text: "hello" });
            var call = Assert.Single(updates.SelectMany(update => update.Contents).OfType<FunctionCallContent>());
            Assert.Equal("echo", call.Name);
            Assert.Equal("call_1", call.CallId);
            Assert.Equal(2, Assert.Single(updates.SelectMany(u => u.Contents).OfType<UsageContent>()).Details.InputTokenCount);
            using var body = JsonDocument.Parse(handler.RequestBody!);
            Assert.Equal("echo", body.RootElement.GetProperty("tools")[0].GetProperty("name").GetString());

            var response = updates.ToChatResponse();
            Assert.Null(response.ConversationId);
            var history = response.Messages.Append(new ChatMessage(ChatRole.Tool,
                [new FunctionResultContent(call.CallId, "ok")]));
            await foreach (var _ in factory.Create(ChatTier.Full).GetStreamingResponseAsync(
                               history, options, TestContext.Current.CancellationToken)) { }
            using var nextBody = JsonDocument.Parse(handler.RequestBody!);
            var input = nextBody.RootElement.GetProperty("input").EnumerateArray().ToArray();
            var replayedCall = Assert.Single(input, item => item.GetProperty("type").GetString() == "function_call" &&
                item.GetProperty("call_id").GetString() == "call_1");
            Assert.Equal("echo", replayedCall.GetProperty("name").GetString());
            using var arguments = JsonDocument.Parse(replayedCall.GetProperty("arguments").GetString()!);
            Assert.Equal("ok", arguments.RootElement.GetProperty("value").GetString());
            Assert.Contains(input, item => item.GetProperty("type").GetString() == "function_call_output" &&
                item.GetProperty("call_id").GetString() == "call_1" &&
                item.GetProperty("output").GetString() == "ok");
            Assert.False(nextBody.RootElement.GetProperty("store").GetBoolean());
            Assert.False(nextBody.RootElement.TryGetProperty("previous_response_id", out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", previous);
        }
    }

    private static string Echo(string value) => value;

    private sealed class StreamingResponseHandler(string responseBody) : HttpMessageHandler
    {
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                // SSE dispatch requires a blank line, including after the terminal event.
                Content = new StringContent(responseBody + "\n\n", null, "text/event-stream"),
            };
        }
    }

    private sealed class JsonResponseHandler(string responseBody) : HttpMessageHandler
    {
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, null, "application/json"),
            };
        }
    }

    private sealed class SequencedResponseHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private int _Index;

        public List<Uri> RequestUris { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri!);
            if (request.Content is not null)
            {
                _ = await request.Content.ReadAsStringAsync(cancellationToken);
            }

            return responses[_Index++];
        }
    }

    [Fact]
    public void Validate_with_blank_full_model_reports_required_model()
    {
        var options = new ChatProviderOptions {Provider = ChatProviderKind.OpenAi, Models = new() { Full = new() { Model = " " } } };

        Assert.Contains(options.Validate(new ValidationContext(options)),
            result => result.MemberNames.Contains("Models:Full:Model"));
    }

    private sealed class CaptureRequestHandler(HttpStatusCode status = HttpStatusCode.BadRequest) : HttpMessageHandler
    {
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(status)
            {
                Content = new StringContent("{}"),
            };
        }
    }
}
