using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Jellyfin.Plugin.BackupManager.Core;

/// <summary>Result of one destination in a backup run.</summary>
public sealed record DestinationResult(string Id, string Name, bool Success, string? Error, int Deleted);

/// <summary>Result of one backup run, as shown in the dashboard and returned by the API.</summary>
public sealed record BackupRun(
    DateTimeOffset StartedUtc,
    DateTimeOffset FinishedUtc,
    bool Success,
    string? FileName,
    long SizeBytes,
    bool Encrypted,
    string? Error,
    IReadOnlyList<DestinationResult> Destinations)
{
    public double DurationSeconds => Math.Round((FinishedUtc - StartedUtc).TotalSeconds, 1);
}

/// <summary>Persistent state of the plugin: the last run, the last success and the local archives it created.</summary>
public sealed class BackupState
{
    public BackupRun? LastRun { get; set; }

    public BackupRun? LastSuccess { get; set; }

    /// <summary>Gets or sets the archives this plugin created in the server backup folder, oldest first.</summary>
    public List<string> LocalArchives { get; set; } = new();
}

/// <summary>Reads and writes <see cref="BackupState"/> as JSON in the plugin data folder.</summary>
public sealed class StateStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path;
    private readonly object _lock = new();

    public StateStore(string path) => _path = path;

    public BackupState Load()
    {
        lock (_lock)
        {
            if (!File.Exists(_path))
            {
                return new BackupState();
            }

            try
            {
                return JsonSerializer.Deserialize<BackupState>(File.ReadAllText(_path)) ?? new BackupState();
            }
            catch (JsonException)
            {
                return new BackupState();
            }
        }
    }

    public void Save(BackupState state)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state, Json));
            File.Move(temp, _path, overwrite: true);
        }
    }
}
