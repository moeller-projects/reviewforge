using System.Diagnostics.CodeAnalysis;
using LukasMoeller.Configuration.Toml;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Console;
using OpenTelemetry.Logs;
using ReviewForge.Core.Workspaces;
using ReviewForge.Core.Ports;
using ReviewForge.Service;

var builder = WebApplication.CreateBuilder(args);
// Unpublished runs need the build manifest for framework and Razor-library assets in
// Production/Staging too. Published output serves its physical wwwroot as usual.
builder.WebHost.UseStaticWebAssets();
builder.Configuration.AddTomlFile("config.toml", optional: true, reloadOnChange: true);
builder.Configuration.AddTomlFile(
    $"config.{builder.Environment.EnvironmentName}.toml",
    optional: true,
    reloadOnChange: true);
// Reapply higher-precedence providers after TOML; CreateBuilder registered them before this file.
builder.Configuration.AddEnvironmentVariables();
builder.Configuration.AddCommandLine(args);
builder.Logging.AddConsole(options => options.FormatterName = CompactConsoleFormatter.FormatterName);
builder.Logging.AddConsoleFormatter<CompactConsoleFormatter, ConsoleFormatterOptions>();
var otlpLogsEnabled = ServiceCollectionExtensions.ComputeOtlpStatus(builder.Configuration).LogsEnabled;
builder.Logging.AddOpenTelemetry(options =>
{
    options.IncludeFormattedMessage = true;
    options.IncludeScopes = true;
    options.ParseStateValues = true;
    if (otlpLogsEnabled)
        options.AddOtlpExporter();
});
builder.Services.AddHealthChecks()
    .AddCheck<StoreHealthCheck>("finding-store")
    .AddCheck<LivenessHealthCheck>(LivenessHealthCheck.Name);
builder.Services.AddReviewForge(builder.Configuration);
builder.Services.AddOpenApi(ApiDocsRegistration.Configure);
builder.Services.AddDashboard();

var app = builder.Build();

// Persistence constructors apply pending migrations; fail before workers or HTTP can start.
_ = app.Services.GetRequiredService<IFindingStore>();
_ = app.Services.GetRequiredService<IReviewQueue>();

// Startup recovery for run-scoped private checkouts: at process start no private checkout
// can be live (leases are process-lifetime), so everything under {root}/private is orphaned
// by construction. Runs before the hosted workers start.
{
    var pool = app.Services.GetRequiredService<RepoCheckoutPool>();
    var reaped = pool.ReapOrphanedPrivateCheckouts();
    if (reaped > 0)
    {
        app.Logger.LogInformation("startup recovery reaped {Count} orphaned private checkout(s)", reaped);
    }
}

var effectiveOtlpStatus = app.Services.GetRequiredService<OtlpStatus>();
app.Logger.LogInformation(
    "OTLP logs exporter enabled: {LogsEnabled}; endpoint: {LogsEndpoint}; " +
    "traces exporter enabled: {TracesEnabled}; endpoint: {TracesEndpoint}; " +
    "metrics exporter enabled: {MetricsEnabled}; endpoint: {MetricsEndpoint}",
    effectiveOtlpStatus.LogsEnabled,
    effectiveOtlpStatus.LogsEnabled ? effectiveOtlpStatus.EffectiveLogsEndpoint ?? "(SDK default)" : "(none)",
    effectiveOtlpStatus.TracesEnabled,
    effectiveOtlpStatus.TracesEnabled ? effectiveOtlpStatus.EffectiveTracesEndpoint ?? "(SDK default)" : "(none)",
    effectiveOtlpStatus.MetricsEnabled,
    effectiveOtlpStatus.MetricsEnabled ? effectiveOtlpStatus.EffectiveMetricsEndpoint ?? "(SDK default)" : "(none)");
app.Use(async (ctx, next) =>
{
    // Defense-in-depth for a JSON API that browsers can be pointed at.
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    // Match antiforgery's required headers so token responses need no warning-producing override.
    ctx.Response.Headers.CacheControl = "no-cache, no-store";
    ctx.Response.Headers.Pragma = "no-cache";
    await next();
});
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseAntiforgery();
app.MapHealthChecks("/health");
app.MapHealthChecks("/alive", new HealthCheckOptions
{
    Predicate = check => check.Name == LivenessHealthCheck.Name,
});
app.MapReviewForgeEndpoints();
app.MapDocsEndpoints();
app.MapDashboard();
app.Run();

// Exposed for WebApplicationFactory in tests; startup wiring itself is not unit-tested.
[ExcludeFromCodeCoverage]
public partial class Program;