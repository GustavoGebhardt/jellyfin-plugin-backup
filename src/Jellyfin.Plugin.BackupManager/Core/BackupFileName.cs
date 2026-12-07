using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.BackupManager.Core;

/// <summary>
/// Names of the files this plugin writes to a destination:
/// <c>jellyfin-backup-20261207T030000Z.zip</c>, or <c>….encrypted.zip</c> when encrypted.
/// Retention only ever touches files that match this pattern.
/// </summary>
public static partial class BackupFileName
{
    private const string Prefix = "jellyfin-backup-";
    private const string StampFormat = "yyyyMMdd'T'HHmmss'Z'";

    /// <summary>Builds the destination file name for a backup taken at <paramref name="createdUtc"/>.</summary>
    public static string For(DateTimeOffset createdUtc, bool encrypted)
    {
        var stamp = createdUtc.UtcDateTime.ToString(StampFormat, CultureInfo.InvariantCulture);
        return Prefix + stamp + (encrypted ? ".encrypted.zip" : ".zip");
    }

    /// <summary>Parses a destination file name; returns false for anything this plugin did not write.</summary>
    public static bool TryParse(string fileName, out DateTimeOffset createdUtc, out bool encrypted)
    {
        createdUtc = default;
        encrypted = false;
        var match = NamePattern().Match(fileName);
        if (!match.Success)
        {
            return false;
        }

        if (!DateTime.TryParseExact(
                match.Groups["stamp"].Value,
                StampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var parsed))
        {
            return false;
        }

        createdUtc = new DateTimeOffset(parsed, TimeSpan.Zero);
        encrypted = match.Groups["enc"].Success;
        return true;
    }

    [GeneratedRegex(@"^jellyfin-backup-(?<stamp>\d{8}T\d{6}Z)(?<enc>\.encrypted)?\.zip$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
