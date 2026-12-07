namespace ReviewForge.Service.Components.Dashboard;

public sealed record DashboardCommand(string Id, string Label, string? Key = null)
{
    public static readonly IReadOnlyList<DashboardCommand> NewReviews =
    [new("new-review", "New review", "n"), new("new-draft", "New draft review"), new("new-normal", "New normal review")];

    public static readonly IReadOnlyList<DashboardCommand> Findings =
    [new("next", "Next finding", "j"), new("previous", "Previous finding", "k"),
     new("first", "First finding"), new("last", "Last finding"), new("inspect", "Open finding details"),
     new("approve", "Approve finding", "a"), new("reject", "Reject with reason", "r"),
     new("defer", "Defer finding", "d"), new("reset", "Reset to pending"),
     new("batch-approve", "Approve matching pending findings"), new("batch-reject", "Reject matching pending findings"),
     new("publish", "Post approved findings to Azure DevOps"), new("search", "Search loaded findings", "/"),
     .. NewReviews, new("commands", "Commands and keyboard help", "?")];

    public static string Keys(IReadOnlyList<DashboardCommand> commands) => System.Text.Json.JsonSerializer.Serialize(
        commands.Where(c => c.Key is not null).ToDictionary(c => c.Key!, c => c.Id));
}
