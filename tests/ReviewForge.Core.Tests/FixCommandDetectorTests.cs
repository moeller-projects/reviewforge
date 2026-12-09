using ReviewForge.Core.Domain;
using Xunit;

namespace ReviewForge.Core.Tests;

public class FixCommandDetectorTests
{
    private const string CreatorId = "creator-1";
    private const string CreatorName = "PR Author";
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-09-20T00:00:00Z");

    private static ThreadComment Author(string text, int minutes) =>
        new(CreatorId, CreatorName, IsBot: false, text, T0.AddMinutes(minutes));

    private static ThreadComment Other(string text, int minutes) =>
        new("someone-else", "Reviewer", IsBot: false, text, T0.AddMinutes(minutes));

    private static ThreadComment Bot(string text, int minutes) =>
        new("bot-1", "reviewforge bot", IsBot: true, text, T0.AddMinutes(minutes));

    private static ReviewThread Thread(
        int id,
        IReadOnlyList<ThreadComment> comments,
        ReviewThreadStatus status = ReviewThreadStatus.Active,
        ThreadAnchor? anchor = null)
        => new(id, null, status, comments, anchor ?? new ThreadAnchor("src/A.cs", 3, 3));

    [Fact]
    public void Author_command_is_detected_with_anchor_instruction_and_quote()
    {
        var threads = new[]
        {
            Thread(7,
                [Other("this is wrong", 1), Author("  /FIXIT please use the constant", 2)]),
        };
        var commands = ResolveCommandDetector.ScanFixCommands(threads, CreatorId, watermark: null);
        var command = Assert.Single(commands);
        Assert.Equal(7, command.ThreadId);
        Assert.Equal("src/A.cs", command.Anchor.FilePath);
        Assert.Equal(3, command.Anchor.StartLine);
        Assert.Equal("please use the constant", command.Instruction);
        Assert.Equal("this is wrong", command.QuotedComment);
    }

    [Fact]
    public void Bare_command_has_null_instruction()
    {
        var commands = ResolveCommandDetector.ScanFixCommands(
            [Thread(7, [Author("/fixit", 1)])], CreatorId, watermark: null);
        var command = Assert.Single(commands);
        Assert.Null(command.Instruction);
    }

    [Theory]
    [InlineData("/rf fixity")]
    [InlineData("/fixity")]
    [InlineData("/fixit-now")]
    [InlineData("/resolve")]
    public void Prefix_requires_a_fix_token_boundary(string text)
    {
        Assert.Empty(ResolveCommandDetector.ScanFixCommands(
            [Thread(7, [Author(text, 1)])], CreatorId, watermark: null));
    }

    [Fact]
    public void Fix_and_resolve_keep_distinct_last_comment_and_status_rules()
    {
        var fix = Thread(7, [Author("/fixit", 1), Bot("ack", 2)]);
        var resolve = Thread(8, [Author("/resolve", 1), Bot("ack", 2)], ReviewThreadStatus.Pending);
        Assert.Empty(ResolveCommandDetector.ScanFixCommands([fix, resolve], CreatorId, null));
        Assert.Equal(8, Assert.Single(ResolveCommandDetector.Scan([fix, resolve], CreatorId, null)).ThreadId);
        Assert.Empty(ResolveCommandDetector.Scan([fix with { Comments = [Author("/fixit", 1)] }], CreatorId, null));
        Assert.Empty(ResolveCommandDetector.ScanFixCommands(
            [fix with { Status = ReviewThreadStatus.Pending, Comments = [Author("/fixit", 1)] }], CreatorId, null));
    }

    [Fact]
    public void Fix_watermark_is_exclusive_and_creator_must_be_nonempty()
    {
        Assert.Empty(ResolveCommandDetector.ScanFixCommands([Thread(7, [Author("/fixit", 1)])], CreatorId, T0.AddMinutes(1)));
        Assert.Empty(ResolveCommandDetector.ScanFixCommands([Thread(7,
            [new ThreadComment("", CreatorName, false, "/fixit", T0)])], "", null));
    }

    [Fact]
    public void Instruction_is_bounded_at_detection()
    {
        var instruction = new string('x', ResolveCommandDetector.MaxFixInstructionChars + 50);
        var command = Assert.Single(ResolveCommandDetector.ScanFixCommands(
            [Thread(7, [Author($"/fixit {instruction}", 1)])],
            CreatorId, watermark: null));
        Assert.Equal(instruction[..ResolveCommandDetector.MaxFixInstructionChars], command.Instruction);
    }

    [Fact]
    public void Command_with_same_display_name_but_different_author_id_is_ignored()
    {
        var commands = ResolveCommandDetector.ScanFixCommands(
            [Thread(7, [new ThreadComment("someone-else", CreatorName, false, "/fixit", T0.AddMinutes(1))])],
            CreatorId, watermark: null);
        Assert.Empty(commands);
    }

    [Fact]
    public void System_event_does_not_trigger_fix_command()
    {
        var system = new ThreadComment(CreatorId, CreatorName, ThreadCommentOrigin.System,
            "/fixit please", T0.AddMinutes(1));
        Assert.Empty(ResolveCommandDetector.ScanFixCommands([Thread(8, [system])], CreatorId, watermark: null));

        var systemAfterCommand = Thread(9,
        [
            Author("/fixit preserve human request", 1),
            new ThreadComment(CreatorId, CreatorName, ThreadCommentOrigin.System, "voted -5", T0.AddMinutes(2)),
        ]);
        Assert.Equal("preserve human request",
            Assert.Single(ResolveCommandDetector.ScanFixCommands([systemAfterCommand], CreatorId, watermark: null)).Instruction);
    }

    [Fact]
    public void Non_author_command_is_ignored()
    {
        var commands = ResolveCommandDetector.ScanFixCommands(
            [Thread(7, [Other("/fixit", 1)])], CreatorId, watermark: null);
        Assert.Empty(commands);
    }

    [Fact]
    public void Non_command_last_comment_is_ignored()
    {
        var commands = ResolveCommandDetector.ScanFixCommands(
            [Thread(7, [Author("looks fine", 1)])], CreatorId, watermark: null);
        Assert.Empty(commands);
    }

    [Fact]
    public void Fixed_and_closed_threads_are_ignored()
    {
        foreach (var status in new[] {ReviewThreadStatus.Fixed, ReviewThreadStatus.Closed})
        {
            var commands = ResolveCommandDetector.ScanFixCommands(
                [Thread(7, [Author("/fixit", 1)], status)], CreatorId, watermark: null);
            Assert.Empty(commands);
        }
    }

    [Fact]
    public void Bot_last_comment_makes_the_thread_ineligible()
    {
        var commands = ResolveCommandDetector.ScanFixCommands(
            [Thread(7, [Author("/fixit", 1), Bot("working on it", 2)])],
            CreatorId, watermark: null);
        Assert.Empty(commands);
    }

    [Fact]
    public void Command_older_than_watermark_is_ignored()
    {
        var commands = ResolveCommandDetector.ScanFixCommands(
            [Thread(7, [Author("/fixit", 1)])], CreatorId, T0.AddMinutes(5));
        Assert.Empty(commands);
    }

    [Fact]
    public void Command_newer_than_watermark_is_detected()
    {
        var commands = ResolveCommandDetector.ScanFixCommands(
            [Thread(7, [Author("/fixit", 10)])], CreatorId, T0.AddMinutes(5));
        Assert.Single(commands);
    }

    [Fact]
    public void Thread_without_anchor_is_ignored()
    {
        var thread = new ReviewThread(7, null, ReviewThreadStatus.Active,
            [Author("/fixit", 1)], Anchor: null);
        var commands = ResolveCommandDetector.ScanFixCommands([thread], CreatorId, watermark: null);
        Assert.Empty(commands);
    }

    [Fact]
    public void Command_on_our_own_bot_thread_skips_bot_text_and_quotes_the_human_comment()
    {
        var thread = new ReviewThread(9, "dedupe-key", ReviewThreadStatus.Active,
            [Bot("### finding body text", 1), Author("please address this", 2), Author("/fixit", 3)],
            new ThreadAnchor("src/B.cs", 8, 8));
        var commands = ResolveCommandDetector.ScanFixCommands([thread], CreatorId, watermark: null);
        var command = Assert.Single(commands);
        Assert.Equal(9, command.ThreadId);
        Assert.Equal("please address this", command.QuotedComment);
    }

    [Fact]
    public void Command_on_pure_bot_thread_quotes_nothing()
    {
        var thread = new ReviewThread(9, "dedupe-key", ReviewThreadStatus.Active,
            [Bot("### finding body text", 1), Author("/fixit", 2)],
            new ThreadAnchor("src/B.cs", 8, 8));
        var command = Assert.Single(ResolveCommandDetector.ScanFixCommands([thread], CreatorId, watermark: null));
        Assert.Equal(string.Empty, command.QuotedComment);
    }

    [Fact]
    public void Quoted_comment_skips_earlier_commands_and_is_bounded()
    {
        var longText = new string('x', ResolveCommandDetector.MaxFixQuotedCommentChars + 50);
        var threads = new[]
        {
            Thread(7, [Other(longText, 1), Author("/fixit", 2), Author("/fixit again", 3)]),
        };
        var command = Assert.Single(ResolveCommandDetector.ScanFixCommands(threads, CreatorId, watermark: null));
        Assert.Equal(longText[..ResolveCommandDetector.MaxFixQuotedCommentChars] + "…", command.QuotedComment);
    }

    [Fact]
    public void Thread_with_no_comments_is_ignored()
    {
        var commands = ResolveCommandDetector.ScanFixCommands(
            [Thread(7, [])], CreatorId, watermark: null);
        Assert.Empty(commands);
    }
}