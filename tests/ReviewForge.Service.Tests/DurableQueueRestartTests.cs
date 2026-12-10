using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using Xunit;

namespace ReviewForge.Service.Tests;

/// <summary>Durable SQLite queue behavior across host restarts: a
/// queued run survives, status reads through the queue row on a fresh tracker, the run
/// completes on a new host, and finalized status reads through the store afterwards.
/// Sequential hosts share one store/queue database file.</summary>
[Collection("ReviewForge service host")]
public sealed class DurableQueueRestartTests : IAsyncLifetime
{
    private readonly string _SharedDir = Path.Combine(Path.GetTempPath(), "rf-restart-" + Guid.NewGuid().ToString("N"));

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_SharedDir);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_SharedDir))
        {
            Directory.Delete(_SharedDir, recursive: true);
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Startup_applies_migrations_before_serving_even_without_workers()
    {
        await using var host = new RestartFactory(_SharedDir, withoutWorkers: true);
        var response = await host.CreateClient().GetAsync("/alive", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_SharedDir, "restart.db")};Pooling=False");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM __EFMigrationsHistory";
        Assert.True(Convert.ToInt32(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken)) > 0);
    }

    [Fact]
    public async Task Startup_rejects_unversioned_owned_tables_instead_of_resetting_them()
    {
        using (var connection = new SqliteConnection($"Data Source={Path.Combine(_SharedDir, "restart.db")};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE Runs (Id TEXT PRIMARY KEY); INSERT INTO Runs VALUES ('preserve')";
            command.ExecuteNonQuery();
        }
        await using var host = new RestartFactory(_SharedDir, withoutWorkers: true);

        Assert.Throws<SqliteException>(() => host.CreateClient());
    }

    [Fact]
    public async Task Claimed_run_is_visible_as_awaiting_reclamation_before_shell_creation()
    {
        Guid runId;
        await using (var host1 = new RestartFactory(_SharedDir, withoutWorkers: true))
        {
            var submit = await host1.CreateClient().PostAsJsonAsync(
                "/reviews", new SubmitReviewRequest("o", "p", "repo", 5));
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
            runId = (await submit.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken))!.RunId;

            await foreach (var request in host1.Services.GetRequiredService<IReviewQueue>()
                               .ReadAllAsync(TestContext.Current.CancellationToken))
            {
                Assert.Equal(runId, request.Request.RunId);
                break; // leave a durable claim before a run shell exists
            }
        }

        await using var host2 = new RestartFactory(_SharedDir, withoutWorkers: true);
        var response = await host2.CreateClient().GetAsync($"/reviews/{runId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var status = (await response.Content.ReadFromJsonAsync<RunStatus>(cancellationToken: TestContext.Current.CancellationToken))!;
        Assert.Equal(RunState.Queued, status.State);
        Assert.Contains("reclamation", status.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Queued_run_survives_restart_and_status_reads_through_queue_and_store()
    {
        Guid runId;
        await using (var host1 = new RestartFactory(_SharedDir, withoutWorkers: true))
        {
            var submit = await host1.CreateClient().PostAsJsonAsync(
                "/reviews", new SubmitReviewRequest("o", "p", "repo", 5));
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
            runId = (await submit.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken))!.RunId;
        } // host1 disposed — the run was never started and never acked

        await using (var host2 = new RestartFactory(_SharedDir, withoutWorkers: true))
        {
            var status = await host2.CreateClient().GetFromJsonAsync<RunStatus>($"/reviews/{runId}", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(RunState.Queued, status!.State); // queue read-through on a fresh tracker
        }

        await using (var host3 = new RestartFactory(_SharedDir, withoutWorkers: false))
        {
            var client = host3.CreateClient();
            RunStatus? status = null;
            for (var i = 0; i < 400 && status?.State != RunState.Completed && status?.State != RunState.Failed; i++)
            {
                // 404 is a legitimate in-flight window: the worker's claim removed the
                // queue row and BeginRunStage has not yet persisted the run shell. Linux
                // CI never lands in it; Windows timing does.
                var response = await client.GetAsync($"/reviews/{runId}", TestContext.Current.CancellationToken);
                status = response.IsSuccessStatusCode
                    ? await response.Content.ReadFromJsonAsync<RunStatus>(cancellationToken: TestContext.Current.CancellationToken) : null;
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            Assert.Equal(RunState.Completed, status!.State); // the queued run completed on a new host
        }

        await using (var host4 = new RestartFactory(_SharedDir, withoutWorkers: true))
        {
            var status = await host4.CreateClient().GetFromJsonAsync<RunStatus>($"/reviews/{runId}", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(RunState.Completed, status!.State); // store read-through after tracker loss
        }
    }

    /// <summary>Host wired for restart scenarios: durable SQLite queue + real SQLite store on a
    /// shared database file; the fake ports (PR source, git, chat) stay in-memory per host.</summary>
    private sealed class RestartFactory : ReviewForgeFactory
    {
        private readonly string _SharedDir;

        public RestartFactory(string sharedDir, bool withoutWorkers)
        {
            _SharedDir = sharedDir;
            Environment.SetEnvironmentVariable("Workspace__WorkDir", sharedDir);
            Environment.SetEnvironmentVariable(
                "Persistence__StoreConnectionString",
                $"Data Source={Path.Combine(sharedDir, "restart.db")};Pooling=False");
            if (withoutWorkers)
            {
                WithoutWorkers();
            }
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            var connectionString = $"Data Source={Path.Combine(_SharedDir, "restart.db")};Pooling=False";
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IFindingStore>();
                services.RemoveAll<IPersistenceInitializer>();
                services.RemoveAll<IReviewQueue>();
                services.AddSingleton<IPersistenceInitializer>(new SqliteDatabaseInitializer(connectionString));
                services.AddSingleton<IFindingStore>(_ => new SqliteFindingStore(connectionString));
                services.AddSingleton<IReviewQueue>(_ => new SqliteReviewQueue(connectionString));
            });
        }

    }
}
