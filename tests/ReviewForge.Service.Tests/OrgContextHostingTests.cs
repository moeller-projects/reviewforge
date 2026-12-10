using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReviewForge.Core.OrgContext;
using ReviewForge.Core.Ports;
using ReviewForge.Service.OrgContext;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class OrgContextHostingTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "reviewforge-org-host-" + Guid.NewGuid().ToString("N"));
    private readonly FakeWorkspaceFs _Fs = new();
    private OrgManifestStore Store => new(_Fs, _Root);

    [Fact]
    public async Task Startup_checks_configured_executable_and_creates_tree_root()
    {
        var runner = new FakeProcessRunner { Result = new(0, "ripgrep", "", false) };
        var options = new OrgContextOptions { Enabled = true, RipgrepPath = "custom-rg", SearchTimeoutSeconds = 3 };
        var startup = new OrgContextStartupTask(runner, _Fs, _Root, options);
        await startup.StartAsync(TestContext.Current.CancellationToken);
        await startup.StopAsync(TestContext.Current.CancellationToken);
        var call = Assert.Single(runner.Calls);
        Assert.Equal(new[] { "custom-rg", "--version" }, call.Argv);
        Assert.Equal(TimeSpan.FromSeconds(3), call.Timeout);
        Assert.True(_Fs.DirectoryExists(Path.Combine(_Root, "org", "trees")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Startup_failure_is_clear_and_does_not_expose_process_output(bool timeout, bool missing)
    {
        var runner = new FakeProcessRunner
        {
            Result = new(9, "secret-output", "secret-error", timeout),
            ThrowOnRun = missing ? new Win32Exception("secret-path") : null
        };
        var startup = new OrgContextStartupTask(runner, _Fs, _Root, new OrgContextOptions { Enabled = true });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => startup.StartAsync(TestContext.Current.CancellationToken));
        Assert.Contains("OrgContext", error.Message);
        Assert.Contains("ripgrep", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", error.ToString());
        Assert.False(_Fs.DirectoryExists(Path.Combine(_Root, "org")));
    }

    [Fact]
    public async Task Startup_propagates_cancellation()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.Cancel();
        var startup = new OrgContextStartupTask(new FakeProcessRunner(), _Fs, _Root, new());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup.StartAsync(cts.Token));
    }

    [Fact]
    public async Task Worker_retries_failed_sync_and_stops_cleanly()
    {
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var worker = new OrgContextSyncWorker(async ct =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new IOException("sensitive detail");
            second.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }, TimeSpan.FromMilliseconds(10), NullLogger<OrgContextSyncWorker>.Instance);
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await second.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Worker_runs_immediately_and_repeats_successful_sync()
    {
        var repeated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var worker = new OrgContextSyncWorker(_ =>
        {
            if (Interlocked.Increment(ref calls) >= 2) repeated.TrySetResult();
            return Task.CompletedTask;
        }, TimeSpan.FromMilliseconds(10), NullLogger<OrgContextSyncWorker>.Instance);
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await repeated.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);
        Assert.True(calls >= 2);
    }

    [Fact]
    public async Task Worker_treats_unrelated_cancellation_as_failed_attempt()
    {
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var worker = new OrgContextSyncWorker(ct =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new OperationCanceledException();
            second.TrySetResult();
            return Task.Delay(Timeout.Infinite, ct);
        }, TimeSpan.FromMilliseconds(10), NullLogger<OrgContextSyncWorker>.Instance);
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await second.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Health_reports_missing_manifest_without_failing_readiness()
    {
        var result = await new OrgContextHealthCheck(Store).CheckHealthAsync(new(), TestContext.Current.CancellationToken);
        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal(0, result.Data["version"]);
        Assert.Null(result.Data["generatedAt"]);
        Assert.Null(result.Data["age"]);
        Assert.Equal(0, result.Data["synced"]);
        Assert.Equal(0, result.Data["stale"]);
    }

    [Fact]
    public async Task Health_reports_snapshot_age_and_state_counts()
    {
        var manifest = new OrgManifest(4, DateTimeOffset.UtcNow.AddDays(-2),
        [
            new("a", "p", "a", "main", "sha", DateTimeOffset.UtcNow, OrgSyncState.Synced, null),
            new("b", "p", "b", "main", "sha", DateTimeOffset.UtcNow, OrgSyncState.Stale, "fetch failed")
        ]);
        _Fs.CreateDirectory(Path.Combine(_Root, "org"));
        await _Fs.WriteAllTextAsync(Path.Combine(_Root, "org", "manifest.json"), JsonSerializer.Serialize(manifest), TestContext.Current.CancellationToken);
        var result = await new OrgContextHealthCheck(Store).CheckHealthAsync(new(), TestContext.Current.CancellationToken);
        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal(4, result.Data["version"]);
        Assert.Equal(manifest.GeneratedAt, result.Data["generatedAt"]);
        Assert.True(Assert.IsType<TimeSpan>(result.Data["age"]) >= TimeSpan.FromDays(2));
        Assert.Equal(1, result.Data["synced"]);
        Assert.Equal(1, result.Data["stale"]);
    }

    [Fact]
    public async Task Corrupt_manifest_is_explicit_but_does_not_fail_readiness()
    {
        _Fs.CreateDirectory(Path.Combine(_Root, "org"));
        await _Fs.WriteAllTextAsync(Path.Combine(_Root, "org", "manifest.json"), "secret-invalid-json", TestContext.Current.CancellationToken);
        var result = await new OrgContextHealthCheck(Store).CheckHealthAsync(new(), TestContext.Current.CancellationToken);
        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("unavailable", result.Description!);
        Assert.Equal(nameof(JsonException), result.Data["error"]);
        Assert.DoesNotContain("secret", result.Description!);
    }

    [Fact]
    public async Task Health_propagates_cancellation_even_when_manifest_is_missing()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new OrgContextHealthCheck(Store).CheckHealthAsync(new(), cts.Token));
    }

    [Fact]
    public void Disabled_registers_only_validated_options_not_org_activity()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReviewForge(new ConfigurationBuilder().Build());
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(OrgManifestStore));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IRepositoryCatalog));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IOrgCodeSearch));
        Assert.DoesNotContain(services, d => d.ImplementationType == typeof(OrgContextStartupTask) || d.ImplementationType == typeof(OrgContextSyncWorker));
        using var provider = services.BuildServiceProvider();
        Assert.False(provider.GetRequiredService<IOptions<OrgContextOptions>>().Value.Enabled);
    }

    [Fact]
    public void Disabled_still_validates_options()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReviewForge(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OrgContext:SyncConcurrency"] = "0"
        }).Build());
        using var provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OrgContextOptions>>().Value);
    }

    [Fact]
    public void Enabled_registers_org_ports_and_ordered_startup_before_worker()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReviewForge(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OrgContext:Enabled"] = "true"
        }).Build());
        Assert.Contains(services, d => d.ServiceType == typeof(IRepositoryCatalog));
        Assert.Contains(services, d => d.ServiceType == typeof(IOrgCodeSearch));
        Assert.Contains(services, d => d.ServiceType == typeof(OrgManifestStore));
        var hosted = services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
        var startupIndex = hosted.FindIndex(d => d.ImplementationType == typeof(OrgContextStartupTask));
        var workerIndex = hosted.FindIndex(d => d.ImplementationType == typeof(OrgContextSyncWorker));
        Assert.True(startupIndex >= 0);
        Assert.True(workerIndex > startupIndex);
    }

    public void Dispose()
    {
        if (Directory.Exists(_Root)) Directory.Delete(_Root, true);
    }
}
