using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.Reasoning;
using ReviewForge.Infrastructure.Filesystem;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class FileAgentTraceWriterTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "rf-trace-" + Guid.NewGuid().ToString("N"));

    private static AgentTrace Trace(string text = "hello 😀") => new(
        Guid.NewGuid(), Guid.NewGuid(), "Review", "ExecuteReasoning", "Full",
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "returned", false, 0, true,
        [new("user", [new("text", text)]),
         new("assistant", [new("tool-call", "{\"path\":\"a.cs\"}", "call-1", "ReadFile")]),
         new("tool", [new("tool-result", "source", "call-1")])]);

    private string Run(AgentTrace trace) => Path.Combine(_Root, trace.RunId.ToString("N"));
    private string JsonPath(AgentTrace trace) => Path.Combine(Run(trace), trace.PassId.ToString("N") + ".json");
    private string MarkdownPath(AgentTrace trace) => Path.ChangeExtension(JsonPath(trace), ".md");

    [Fact]
    public async Task ReadsNewestMatchingPassIncludingFailuresWithDeterministicTies()
    {
        var writer = new FileAgentTraceWriter(_Root);
        var first = Trace();
        var latest = first with { PassId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"),
            StartedAtUtc = first.StartedAtUtc.AddMinutes(1), EndedAtUtc = first.EndedAtUtc.AddMinutes(1), Outcome = "failed" };
        foreach (var value in new[] { latest, first, latest with { PassId = Guid.NewGuid(), Stage = "VerifyFindings" },
                     latest with { PassId = Guid.NewGuid(), RunKind = "Resolve" },
                     latest with { PassId = Guid.NewGuid(), RunId = Guid.NewGuid() },
                     latest with { PassId = Guid.Empty },
                     latest with { PassId = Guid.NewGuid(), EndedAtUtc = first.EndedAtUtc } })
            await writer.WriteAsync(value, TestContext.Current.CancellationToken);
        var result = await writer.ReadLatestAsync(first.RunId, AgentTraceStage.ExecuteReasoning,
            ReviewForge.Core.Domain.RunKind.Review, TestContext.Current.CancellationToken);
        Assert.Equal(latest.PassId, result!.PassId);
        Assert.Equal("failed", result.Outcome);
        Assert.Equal(first.Messages[0].Contents[0].Text, result.Messages[0].Contents[0].Text);
        Assert.Null(await writer.ReadLatestAsync(first.RunId, AgentTraceStage.ApplyFixes,
            ReviewForge.Core.Domain.RunKind.Review, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadIgnoresMissingExpiredMalformedAndUncorrelatedExports()
    {
        var writer = new FileAgentTraceWriter(_Root);
        var trace = Trace();
        Assert.Null(await writer.ReadLatestAsync(trace.RunId, AgentTraceStage.ExecuteReasoning,
            ReviewForge.Core.Domain.RunKind.Review, TestContext.Current.CancellationToken));
        await writer.WriteAsync(trace, TestContext.Current.CancellationToken);
        var original = await File.ReadAllTextAsync(JsonPath(trace), TestContext.Current.CancellationToken);
        foreach (var json in new[] { "null", "{}", "{", original.Replace("\"schemaVersion\":1", "\"schemaVersion\":2"),
                     original.Replace("retained-session-history", "raw-session"),
                     original.Replace(trace.PassId.ToString(), Guid.NewGuid().ToString()),
                     original.Replace("\"messages\":[", "\"messages\":null,\"ignored\":["),
                     original.Replace("\"profile\":\"Full\"", "\"profile\":null"),
                     original.Replace("\"role\":\"user\"", "\"role\":\"raw-sdk\""),
                     original.Replace("\"kind\":\"text\"", "\"kind\":\"raw-sdk\"") })
        {
            await File.WriteAllTextAsync(JsonPath(trace), json, TestContext.Current.CancellationToken);
            Assert.Null(await writer.ReadLatestAsync(trace.RunId, AgentTraceStage.ExecuteReasoning,
                ReviewForge.Core.Domain.RunKind.Review, TestContext.Current.CancellationToken));
        }
        await File.WriteAllTextAsync(JsonPath(trace), original, TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(JsonPath(trace), DateTime.UtcNow.AddDays(-4));
        Assert.Null(await writer.ReadLatestAsync(trace.RunId, AgentTraceStage.ExecuteReasoning,
            ReviewForge.Core.Domain.RunKind.Review, TestContext.Current.CancellationToken));
        Assert.True(File.Exists(JsonPath(trace)));
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("file")]
    [InlineData("bytes")]
    public async Task ReadLimitsRefusePartialSelection(string limit)
    {
        var writer = new FileAgentTraceWriter(_Root);
        var trace = Trace();
        await writer.WriteAsync(trace, TestContext.Current.CancellationToken);
        if (limit == "entries")
            for (var i = 0; i < 512; i++) await File.WriteAllTextAsync(Path.Combine(Run(trace), $"note-{i}"), "", TestContext.Current.CancellationToken);
        else
        {
            var size = limit == "file" ? 8 * 1024 * 1024 + 1 : 8 * 1024 * 1024;
            for (var i = 0; i < (limit == "file" ? 1 : 5); i++)
            {
                await using var stream = File.Create(Path.Combine(Run(trace), $"{Guid.NewGuid():N}.json"));
                stream.SetLength(size);
            }
        }
        await Assert.ThrowsAsync<IOException>(() => writer.ReadLatestAsync(trace.RunId, AgentTraceStage.ExecuteReasoning,
            ReviewForge.Core.Domain.RunKind.Review, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadRejectsLinkedRunDirectoryAndHonorsCancellation()
    {
        var writer = new FileAgentTraceWriter(_Root);
        var trace = Trace();
        await writer.WriteAsync(trace, TestContext.Current.CancellationToken);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.ReadLatestAsync(trace.RunId,
            AgentTraceStage.ExecuteReasoning, ReviewForge.Core.Domain.RunKind.Review, cancelled.Token));
        if (OperatingSystem.IsWindows()) return; // Windows link creation requires an operator privilege.
        var linkId = Guid.NewGuid();
        var link = Path.Combine(_Root, linkId.ToString("N"));
        Directory.CreateSymbolicLink(link, Run(trace));
        try
        {
            await Assert.ThrowsAsync<IOException>(() => writer.ReadLatestAsync(linkId, AgentTraceStage.ExecuteReasoning,
                ReviewForge.Core.Domain.RunKind.Review, TestContext.Current.CancellationToken));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public async Task WritesSameOrderedContentWithCoverageAndSafeGeneratedNames()
    {
        var trace = Trace();
        var writer = new FileAgentTraceWriter(_Root);
        await writer.InitializeAsync(TestContext.Current.CancellationToken);
        await writer.WriteAsync(trace, TestContext.Current.CancellationToken);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(JsonPath(trace), TestContext.Current.CancellationToken));
        var root = json.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("retained-session-history", root.GetProperty("historyCoverage").GetString());
        Assert.Equal("hello 😀", root.GetProperty("messages")[0].GetProperty("contents")[0].GetProperty("text").GetString());
        Assert.Equal("call-1", root.GetProperty("messages")[1].GetProperty("contents")[0].GetProperty("callId").GetString());
        var markdown = await File.ReadAllTextAsync(MarkdownPath(trace), TestContext.Current.CancellationToken);
        Assert.Contains("hello 😀", markdown);
        Assert.Contains("not exact requests", markdown);
        Assert.Contains("System instructions are not included", markdown);
        Assert.Contains("No hidden chain-of-thought", markdown);
        Assert.Contains("not proof of physical provider calls", markdown);
        Assert.DoesNotContain("Result unavailable", markdown);
        Assert.Equal(2, Directory.GetFiles(Run(trace)).Length);
    }

    [Fact]
    public async Task MarkdownNeverPromotesUntrustedStringsToStructure()
    {
        var trace = Trace("```\n<script>alert(1)</script>\n# forged\n```") with
        {
            Messages = [new("# forged role", [new("tool-call", "```\n<img src=x>\n```", "<id>", "\n# evil")])]
        };
        await new FileAgentTraceWriter(_Root).WriteAsync(trace, TestContext.Current.CancellationToken);
        var markdown = await File.ReadAllTextAsync(MarkdownPath(trace), TestContext.Current.CancellationToken);
        Assert.DoesNotContain("<img", markdown);
        Assert.DoesNotContain("<id>", markdown);
        Assert.DoesNotContain("## # forged", markdown);
        Assert.Contains("````", markdown);
        Assert.Contains("Result unavailable", markdown);
        Assert.Contains("&lt;img", markdown);
    }

    [Fact]
    public async Task CombinedByteLimitKeepsValidChronologicalPrefixAndOmissionMetadata()
    {
        var trace = Trace() with { Messages = Enumerable.Range(0, 100)
            .Select(i => new AgentTraceMessage("user", [new("text", i + new string('界', 100) + "😀")])).ToArray() };
        await new FileAgentTraceWriter(_Root, 4096, 8192).WriteAsync(trace, TestContext.Current.CancellationToken);
        Assert.True(new FileInfo(JsonPath(trace)).Length + new FileInfo(MarkdownPath(trace)).Length <= 4096);
        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(JsonPath(trace), TestContext.Current.CancellationToken));
        Assert.True(json.RootElement.GetProperty("truncated").GetBoolean());
        var messages = json.RootElement.GetProperty("messages");
        Assert.InRange(messages.GetArrayLength(), 1, 99);
        Assert.Equal(100 - messages.GetArrayLength(), json.RootElement.GetProperty("omittedContentCount").GetInt32());
        Assert.StartsWith("0", messages[0].GetProperty("contents")[0].GetProperty("text").GetString());
        Assert.DoesNotContain("�", await File.ReadAllTextAsync(MarkdownPath(trace), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CombinedBudgetChoosesMaximalPrefixAcrossContentsAndEmptyMessages()
    {
        var contents = Enumerable.Range(0, 40)
            .Select(i => new AgentTraceContent("text", i + new string('界', 40) + "😀")).ToArray();
        var trace = Trace() with
        {
            Truncated = true,
            OmittedContentCount = 7,
            Messages = [new("user", []), new("assistant", contents[..2]), new("tool", []), new("user", contents[2..])]
        };
        await new FileAgentTraceWriter(_Root, 4096, 8192).WriteAsync(trace, TestContext.Current.CancellationToken);
        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(JsonPath(trace), TestContext.Current.CancellationToken));
        var messages = json.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        var retained = messages.SelectMany(m => m.GetProperty("contents").EnumerateArray())
            .Select(p => p.GetProperty("text").GetString()).ToArray();
        Assert.InRange(retained.Length, 3, contents.Length - 1);
        Assert.Equal(contents.Take(retained.Length).Select(p => p.Text), retained);
        Assert.Equal(new[] { "assistant", "user" }, messages.Select(m => m.GetProperty("role").GetString()));
        Assert.True(json.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal(7 + contents.Length - retained.Length, json.RootElement.GetProperty("omittedContentCount").GetInt32());
        Assert.True(new FileInfo(JsonPath(trace)).Length + new FileInfo(MarkdownPath(trace)).Length <= 4096);

        // The next whole content cannot fit, with the same truncation and omission metadata.
        var next = trace with
        {
            PassId = Guid.NewGuid(),
            OmittedContentCount = 7 + contents.Length - retained.Length - 1,
            Messages = [new("assistant", contents[..2]), new("user", contents[2..(retained.Length + 1)])]
        };
        await new FileAgentTraceWriter(_Root).WriteAsync(next, TestContext.Current.CancellationToken);
        Assert.True(new FileInfo(JsonPath(next)).Length + new FileInfo(MarkdownPath(next)).Length > 4096);
    }

    [Fact]
    public async Task ToolIdsAndNamesAreFencedAndMatchingResultsSuppressOnlyTheirOwnAnnotation()
    {
        const string id = "`````\n<id>&";
        var trace = Trace() with
        {
            Messages = [new("assistant", [new("tool-call", "<script>&", id, "````\n<tool>"),
                new("tool-call", "missing", "other"), new("tool-call", "no id")]),
                new("tool", [new("tool-result", "result", id)])]
        };
        await new FileAgentTraceWriter(_Root).WriteAsync(trace, TestContext.Current.CancellationToken);
        var markdown = await File.ReadAllTextAsync(MarkdownPath(trace), TestContext.Current.CancellationToken);
        Assert.Contains("``````\nKind: tool-call\nCall ID: `````\n&lt;id&gt;&amp;", markdown);
        Assert.Contains("Tool name: ````\n&lt;tool&gt;", markdown);
        Assert.Contains("&lt;script&gt;&amp;", markdown);
        Assert.DoesNotContain("<id>", markdown);
        Assert.Equal(2, markdown.Split("Result unavailable.").Length - 1);
    }

    [Fact]
    public async Task OversizedFirstPartOmitsSuffixAndPreservesExistingOmissionMetadata()
    {
        var trace = Trace() with
        {
            OmittedContentCount = 7,
            Messages = [new("user", [new("text", new string('x', 1024 * 1024 + 1)), new("text", "must omit suffix")])]
        };
        await new FileAgentTraceWriter(_Root).WriteAsync(trace, TestContext.Current.CancellationToken);
        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(JsonPath(trace), TestContext.Current.CancellationToken));
        Assert.Empty(json.RootElement.GetProperty("messages").EnumerateArray());
        Assert.Equal(9, json.RootElement.GetProperty("omittedContentCount").GetInt32());
        Assert.True(json.RootElement.GetProperty("truncated").GetBoolean());
        Assert.DoesNotContain("must omit suffix", await File.ReadAllTextAsync(MarkdownPath(trace), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExcessiveProjectionTraversalIsRejectedBeforeWriting()
    {
        var writer = new FileAgentTraceWriter(_Root);
        var trace = Trace() with { Messages = Enumerable.Repeat(new AgentTraceMessage("user", []), 4097).ToArray() };
        await Assert.ThrowsAsync<IOException>(() => writer.WriteAsync(trace, TestContext.Current.CancellationToken));
        trace = Trace() with { Messages = [new("user", Enumerable.Repeat(new AgentTraceContent("text", "x"), 16385).ToArray())] };
        await Assert.ThrowsAsync<IOException>(() => writer.WriteAsync(trace, TestContext.Current.CancellationToken));
        trace = Trace() with { Profile = new string('x', 1025) };
        await Assert.ThrowsAsync<IOException>(() => writer.WriteAsync(trace, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(_Root, "*.json", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task TooSmallMetadataBudgetFailsWithoutArtifacts()
    {
        await Assert.ThrowsAsync<IOException>(() => new FileAgentTraceWriter(_Root, 10, 100).WriteAsync(Trace(), TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(_Root, "*.json", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DuplicatePassNeverOverwritesOrEvictsExistingArtifact()
    {
        var writer = new FileAgentTraceWriter(_Root);
        var trace = Trace();
        await writer.WriteAsync(trace, TestContext.Current.CancellationToken);
        var original = await File.ReadAllBytesAsync(JsonPath(trace), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<IOException>(() => writer.WriteAsync(trace with { Outcome = "failed" }, TestContext.Current.CancellationToken));
        Assert.Equal(original, await File.ReadAllBytesAsync(JsonPath(trace), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExpiredDuplicateIsRefusedBeforeRetentionCanDeleteEitherFile()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var writer = new FileAgentTraceWriter(_Root, timeProvider: clock);
        var trace = Trace();
        await writer.WriteAsync(trace, TestContext.Current.CancellationToken);
        var json = await File.ReadAllBytesAsync(JsonPath(trace), TestContext.Current.CancellationToken);
        var markdown = await File.ReadAllBytesAsync(MarkdownPath(trace), TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromDays(4));
        await Assert.ThrowsAsync<IOException>(() => writer.WriteAsync(trace, TestContext.Current.CancellationToken));
        Assert.Equal(json, await File.ReadAllBytesAsync(JsonPath(trace), TestContext.Current.CancellationToken));
        Assert.Equal(markdown, await File.ReadAllBytesAsync(MarkdownPath(trace), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task InvalidScanPreservesExpiredArtifactsAndStaleTempsBeforeAnyDeletion()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var writer = new FileAgentTraceWriter(_Root, timeProvider: clock);
        var trace = Trace();
        await writer.WriteAsync(trace, TestContext.Current.CancellationToken);
        var temp = Path.Combine(Run(trace), $".{Guid.NewGuid():N}.{Guid.NewGuid():N}.tmp");
        await File.WriteAllTextAsync(temp, "partial", TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromDays(4));
        Directory.CreateDirectory(Path.Combine(_Root, "unknown"));
        await Assert.ThrowsAsync<IOException>(() => writer.InitializeAsync(TestContext.Current.CancellationToken));
        Assert.True(File.Exists(JsonPath(trace)));
        Assert.True(File.Exists(MarkdownPath(trace)));
        Assert.True(File.Exists(temp));
    }

    [Fact]
    public async Task InitializeProbeFailurePropagatesCleansTempAndReleasesGate()
    {
        var failure = new IOException("simulated probe failure");
        var attempts = 0;
        var writer = new FileAgentTraceWriter(_Root, writeFile: async (path, bytes, token) =>
        {
            await File.WriteAllBytesAsync(path, bytes, token);
            if (++attempts == 1) throw failure;
        }, publishFile: null);
        Assert.Same(failure, await Record.ExceptionAsync(() => writer.InitializeAsync(TestContext.Current.CancellationToken)));
        Assert.Empty(Directory.GetFiles(_Root));
        await writer.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, attempts);
        Assert.Empty(Directory.GetFiles(_Root));
    }

    [Fact]
    public async Task ConcurrentDistinctPassesRemainIsolated()
    {
        var writer = new FileAgentTraceWriter(_Root);
        var runId = Guid.NewGuid();
        var traces = Enumerable.Range(0, 8).Select(i => Trace("unique-" + i) with { RunId = runId }).ToArray();
        await Task.WhenAll(traces.Select(t => writer.WriteAsync(t, TestContext.Current.CancellationToken)));
        foreach (var trace in traces)
            Assert.Contains(trace.Messages[0].Contents[0].Text, await File.ReadAllTextAsync(JsonPath(trace), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task QuotaEvictsOldestCompletePairButPreservesUnknownFiles()
    {
        var writer = new FileAgentTraceWriter(_Root, 4096, 6000);
        var first = Trace(new string('a', 500));
        await writer.WriteAsync(first, TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(JsonPath(first), DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(MarkdownPath(first), DateTime.UtcNow.AddHours(-2));
        var unknown = Path.Combine(_Root, "operator-note");
        await File.WriteAllBytesAsync(unknown, new byte[2500], TestContext.Current.CancellationToken);
        var second = Trace(new string('b', 500));
        await writer.WriteAsync(second, TestContext.Current.CancellationToken);
        Assert.False(File.Exists(JsonPath(first)));
        Assert.False(File.Exists(MarkdownPath(first)));
        Assert.True(File.Exists(JsonPath(second)));
        Assert.Equal(2500, new FileInfo(unknown).Length);
    }

    [Fact]
    public async Task QuotaDoesNotEvictOrphanJsonOrUnknownFiles()
    {
        var trace = Trace();
        var writer = new FileAgentTraceWriter(_Root, 4096, 4096);
        await writer.WriteAsync(trace, TestContext.Current.CancellationToken);
        File.Delete(MarkdownPath(trace));
        var unknown = Path.Combine(_Root, "unknown.bin");
        await File.WriteAllBytesAsync(unknown, new byte[3000], TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<IOException>(() => writer.WriteAsync(Trace(), TestContext.Current.CancellationToken));
        Assert.True(File.Exists(JsonPath(trace)));
        Assert.True(File.Exists(unknown));
    }

    [Fact]
    public async Task RetentionDeletesExpiredOwnedFilesNotUnknownFiles()
    {
        var trace = Trace();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var writer = new FileAgentTraceWriter(_Root, timeProvider: clock);
        await writer.WriteAsync(trace, TestContext.Current.CancellationToken);
        var unknown = Path.Combine(Run(trace), "keep.json");
        await File.WriteAllTextAsync(unknown, "private", TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromDays(4));
        await writer.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.False(File.Exists(JsonPath(trace)));
        Assert.True(File.Exists(unknown));
        File.Delete(unknown);
        await writer.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.False(Directory.Exists(Run(trace)));
    }

    [Fact]
    public async Task StartupRemovesOnlyRecognizedStaleTempsAndExportsPreserveActiveTemps()
    {
        Directory.CreateDirectory(_Root);
        var stale = Path.Combine(_Root, $".{Guid.NewGuid():N}.{Guid.NewGuid():N}.tmp");
        var active = Path.Combine(_Root, $".{Guid.NewGuid():N}.{Guid.NewGuid():N}.tmp");
        var unknown = Path.Combine(_Root, "operator.tmp");
        foreach (var path in new[] { stale, active, unknown }) await File.WriteAllTextAsync(path, "x", TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));
        var writer = new FileAgentTraceWriter(_Root);
        await writer.WriteAsync(Trace(), TestContext.Current.CancellationToken);
        Assert.True(File.Exists(stale));
        await writer.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(active));
        Assert.True(File.Exists(unknown));
    }

    [Fact]
    public async Task UnknownDirectoryOrUnreclaimableQuotaRefusesExportWithoutDeletingUnknowns()
    {
        Directory.CreateDirectory(Path.Combine(_Root, "unknown"));
        var writer = new FileAgentTraceWriter(_Root, 4096, 4096);
        await Assert.ThrowsAsync<IOException>(() => writer.WriteAsync(Trace(), TestContext.Current.CancellationToken));
        Directory.Delete(Path.Combine(_Root, "unknown"));
        var unknown = Path.Combine(_Root, "unknown.bin");
        await File.WriteAllBytesAsync(unknown, new byte[4096], TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<IOException>(() => writer.WriteAsync(Trace(), TestContext.Current.CancellationToken));
        Assert.Equal(4096, new FileInfo(unknown).Length);
    }

    [Fact]
    public async Task ScanIsBoundedAndDoesNotDeleteUnknownEntries()
    {
        Directory.CreateDirectory(_Root);
        for (var i = 0; i < 10001; i++) File.WriteAllText(Path.Combine(_Root, "unknown-" + i), "");
        await Assert.ThrowsAsync<IOException>(() => new FileAgentTraceWriter(_Root).InitializeAsync(TestContext.Current.CancellationToken));
        Assert.Equal(10001, Directory.GetFiles(_Root).Length);
    }

    [Fact]
    public async Task CancellationAndInvalidDirectoryFailuresPropagate()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancelled.Cancel();
        var writer = new FileAgentTraceWriter(_Root);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.WriteAsync(Trace(), cancelled.Token));
        Assert.False(Directory.Exists(_Root));
        await File.WriteAllTextAsync(_Root, "not a directory", TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<IOException>(() => writer.InitializeAsync(TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => new FileAgentTraceWriter("relative"));
        Assert.Throws<ArgumentException>(() => new FileAgentTraceWriter(Path.GetPathRoot(_Root)!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FileAgentTraceWriter(_Root, 0));
    }

    [Fact]
    public async Task RejectsLinkedRootAncestorAndCleanupTargetsWhenSymlinksAreSupported()
    {
        Directory.CreateDirectory(_Root);
        var outside = Path.Combine(_Root, "outside");
        Directory.CreateDirectory(outside);
        var link = Path.Combine(_Root, "link");
        try { Directory.CreateSymbolicLink(link, outside); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException) { return; }
        await Assert.ThrowsAsync<IOException>(() => new FileAgentTraceWriter(link).InitializeAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<IOException>(() => new FileAgentTraceWriter(Path.Combine(link, "child")).InitializeAsync(TestContext.Current.CancellationToken));
        Directory.Delete(link);
        Directory.Delete(outside);
        var trace = Trace();
        await new FileAgentTraceWriter(_Root).WriteAsync(trace, TestContext.Current.CancellationToken);
        var target = Path.Combine(_Root, "preserve");
        await File.WriteAllTextAsync(target, "private", TestContext.Current.CancellationToken);
        File.Delete(JsonPath(trace));
        File.CreateSymbolicLink(JsonPath(trace), target);
        await Assert.ThrowsAsync<IOException>(() => new FileAgentTraceWriter(_Root).InitializeAsync(TestContext.Current.CancellationToken));
        Assert.Equal("private", await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));
        File.Delete(JsonPath(trace));
    }

    [Fact]
    public async Task NewlyCreatedUnixDirectoriesAndFilesArePrivate()
    {
        if (OperatingSystem.IsWindows()) return;
        var trace = Trace();
        await new FileAgentTraceWriter(_Root).WriteAsync(trace, TestContext.Current.CancellationToken);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_Root));
        Assert.Equal(File.GetUnixFileMode(_Root), File.GetUnixFileMode(Run(trace)));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(JsonPath(trace)));
        Assert.Equal(File.GetUnixFileMode(JsonPath(trace)), File.GetUnixFileMode(MarkdownPath(trace)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicationFailurePreservesOnlyAlreadyPublishedJsonAndCleansTemps(bool failSecond)
    {
        var failure = new IOException("simulated publication failure");
        var published = 0;
        var writer = new FileAgentTraceWriter(_Root, writeFile: null, publishFile: (source, target) =>
        {
            if (++published == (failSecond ? 2 : 1)) throw failure;
            File.Move(source, target, overwrite: false);
        });
        var trace = Trace();
        Assert.Same(failure, await Record.ExceptionAsync(() => writer.WriteAsync(trace, TestContext.Current.CancellationToken)));
        Assert.Equal(failSecond, File.Exists(JsonPath(trace)));
        Assert.False(File.Exists(MarkdownPath(trace)));
        Assert.Empty(Directory.GetFiles(Run(trace), "*.tmp"));
    }

    [Fact]
    public async Task PartialWriteFailureCleansTemporaryFilesAndPublishesNothing()
    {
        var failure = new IOException("simulated full disk");
        var writer = new FileAgentTraceWriter(_Root, writeFile: async (path, _, token) =>
        {
            await File.WriteAllTextAsync(path, "partial", token);
            throw failure;
        }, publishFile: null);
        var trace = Trace();
        Assert.Same(failure, await Record.ExceptionAsync(() => writer.WriteAsync(trace, TestContext.Current.CancellationToken)));
        Assert.Empty(Directory.GetFiles(Run(trace)));
    }

    [Fact]
    public async Task ExistingDedicatedUnixDirectoryIsMadePrivateBeforeExport()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_Root);
        File.SetUnixFileMode(_Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead);
        await new FileAgentTraceWriter(_Root).InitializeAsync(TestContext.Current.CancellationToken);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_Root));
    }

    public void Dispose()
    {
        if (Directory.Exists(_Root)) Directory.Delete(_Root, true);
        else if (File.Exists(_Root)) File.Delete(_Root);
    }
}
