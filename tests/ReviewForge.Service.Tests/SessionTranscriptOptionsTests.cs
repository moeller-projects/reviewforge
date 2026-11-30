using System.ComponentModel.DataAnnotations;
using Xunit;

namespace ReviewForge.Service.Tests;

public class SessionTranscriptOptionsTests
{
    [Fact]
    public void Defaults_are_opt_in_and_bounded_and_invalid_values_are_rejected()
    {
        var options = new SessionTranscriptOptions();
        Assert.Null(options.CaptureLimits());
        Assert.Equal(7, options.RetentionDays);
        options.Enabled = true;
        Assert.Equal(new ReviewForge.Core.Transcripts.TranscriptLimits(), options.CaptureLimits());
        var results = new List<ValidationResult>();
        Assert.True(Validator.TryValidateObject(options, new(options), results, true));
        options.RetentionDays = 0;
        options.MaxMessages = 10_001;
        options.MaxRunBytes = 0;
        options.MaxContentBytes = 512 * 1024 + 1;
        Assert.False(Validator.TryValidateObject(options, new(options), results, true));
        Assert.Equal(4, results.Count);
        options = new SessionTranscriptOptions { CleanupBatchSize = 1001, CleanupIntervalMinutes = 0, MaxSessions = 101 };
        results.Clear();
        Assert.False(Validator.TryValidateObject(options, new(options), results, true));
        Assert.Equal(3, results.Count);
    }
}
