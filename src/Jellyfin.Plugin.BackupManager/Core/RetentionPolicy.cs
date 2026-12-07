using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Jellyfin.Plugin.BackupManager.Core;

/// <summary>
/// Grandfather-father-son retention: keep the newest backup of each of the last
/// <see cref="Daily"/> days, <see cref="Weekly"/> ISO weeks and <see cref="Monthly"/> months
/// that have backups. The newest backup is always kept. All zero = keep everything.
/// </summary>
public sealed record RetentionPolicy(int Daily, int Weekly, int Monthly)
{
    /// <summary>Gets a value indicating whether the policy deletes anything at all.</summary>
    public bool IsEnabled => Daily > 0 || Weekly > 0 || Monthly > 0;

    /// <summary>Returns the backups to delete, given every backup present on a destination.</summary>
    /// <typeparam name="T">Item type.</typeparam>
    /// <param name="backups">All backups on the destination.</param>
    /// <param name="createdUtc">Reads the creation time of a backup.</param>
    public IReadOnlyList<T> SelectForDeletion<T>(IEnumerable<T> backups, Func<T, DateTimeOffset> createdUtc)
    {
        var ordered = backups.OrderByDescending(createdUtc).ToList();
        if (!IsEnabled || ordered.Count <= 1)
        {
            return Array.Empty<T>();
        }

        var keep = new HashSet<T> { ordered[0] };

        KeepNewestPerBucket(ordered, createdUtc, Daily, d => d.UtcDateTime.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), keep);
        KeepNewestPerBucket(ordered, createdUtc, Weekly, d => IsoWeek(d.UtcDateTime), keep);
        KeepNewestPerBucket(ordered, createdUtc, Monthly, d => d.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture), keep);

        return ordered.Where(b => !keep.Contains(b)).ToList();
    }

    private static void KeepNewestPerBucket<T>(
        List<T> newestFirst,
        Func<T, DateTimeOffset> createdUtc,
        int buckets,
        Func<DateTimeOffset, string> bucketOf,
        HashSet<T> keep)
    {
        if (buckets <= 0)
        {
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var backup in newestFirst)
        {
            if (seen.Count >= buckets && !seen.Contains(bucketOf(createdUtc(backup))))
            {
                break;
            }

            if (seen.Add(bucketOf(createdUtc(backup))))
            {
                keep.Add(backup);
            }
        }
    }

    private static string IsoWeek(DateTime utc)
        => string.Create(CultureInfo.InvariantCulture, $"{ISOWeek.GetYear(utc)}-W{ISOWeek.GetWeekOfYear(utc):00}");
}
