using Jellyfin.Plugin.BackupManager.Core;

namespace Jellyfin.Plugin.BackupManager.Tests;

public class HealthCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(26);

    private static BackupRun Run(DateTimeOffset finished, bool success)
        => new(finished.AddMinutes(-1), finished, success, "secret-name.zip", 1, false, success ? null : "s3: /private/path", []);

    [Fact]
    public void NeverRanIsFailed()
        => Assert.Equal((HealthCheck.Failed, (DateTimeOffset?)null), HealthCheck.Evaluate(new BackupState(), Now, MaxAge));

    [Fact]
    public void RecentSuccessIsOk()
    {
        var run = Run(Now.AddHours(-3), true);
        Assert.Equal((HealthCheck.Ok, (DateTimeOffset?)run.FinishedUtc), HealthCheck.Evaluate(new BackupState { LastRun = run, LastSuccess = run }, Now, MaxAge));
    }

    [Fact]
    public void OldSuccessIsLate()
    {
        var run = Run(Now.AddHours(-27), true);
        Assert.Equal(HealthCheck.Late, HealthCheck.Evaluate(new BackupState { LastRun = run, LastSuccess = run }, Now, MaxAge).Status);
    }

    [Fact]
    public void FailedLastRunIsFailedEvenWithARecentSuccess()
    {
        var ok = Run(Now.AddHours(-2), true);
        var failed = Run(Now.AddHours(-1), false);
        var (status, lastSuccess) = HealthCheck.Evaluate(new BackupState { LastRun = failed, LastSuccess = ok }, Now, MaxAge);
        Assert.Equal(HealthCheck.Failed, status);
        Assert.Equal(ok.FinishedUtc, lastSuccess);
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("", "anything", true)]
    [InlineData("s3cret", "s3cret", true)]
    [InlineData("s3cret", "S3CRET", false)]
    [InlineData("s3cret", null, false)]
    [InlineData("s3cret", "", false)]
    public void Token(string? configured, string? presented, bool accepted)
        => Assert.Equal(accepted, HealthCheck.TokenAccepted(configured, presented));
}
