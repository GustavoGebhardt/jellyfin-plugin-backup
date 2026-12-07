using System;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.BackupManager.Core;

/// <summary>Minimal backup health, safe to expose to a monitor: no names, paths or errors.</summary>
public static class HealthCheck
{
    public const string Ok = "ok";
    public const string Late = "late";
    public const string Failed = "failed";

    /// <summary>
    /// "failed" when the last run failed or there was never a success; "late" when the last
    /// success is older than <paramref name="maxAge"/>; otherwise "ok".
    /// </summary>
    public static (string Status, DateTimeOffset? LastSuccess) Evaluate(BackupState state, DateTimeOffset now, TimeSpan maxAge)
    {
        var lastSuccess = state.LastSuccess?.FinishedUtc;
        if (lastSuccess is null || state.LastRun?.Success == false)
        {
            return (Failed, lastSuccess);
        }

        return (now - lastSuccess.Value > maxAge ? Late : Ok, lastSuccess);
    }

    /// <summary>True when no token is configured, or the presented token matches (constant time).</summary>
    public static bool TokenAccepted(string? configured, string? presented)
    {
        if (string.IsNullOrEmpty(configured))
        {
            return true;
        }

        return presented is not null
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(configured), Encoding.UTF8.GetBytes(presented));
    }
}
