using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.BackupManager.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.BackupManager.Core;

/// <summary>What the backup contains (mirrors Jellyfin's BackupOptionsDto).</summary>
public sealed record BackupContent(bool Metadata, bool Subtitles, bool Trickplay);

/// <summary>Creates a backup with the server's own backup engine and returns the archive path.</summary>
public interface IBackupCreator
{
    /// <summary>Gets the server backup folder.</summary>
    string BackupFolder { get; }

    /// <summary>Gets the server name, for notifications.</summary>
    string ServerName { get; }

    Task<string> CreateAsync(BackupContent content, CancellationToken cancellationToken);
}

/// <summary>Builds the destinations enabled in the configuration.</summary>
public interface IDestinationFactory
{
    /// <summary>Returns the enabled destinations; a destination that cannot be built is returned as an error.</summary>
    IReadOnlyList<(string Id, IBackupDestination? Destination, string? Error)> Create(PluginConfiguration config);
}

/// <summary>
/// One backup run: create (server engine) → optionally encrypt → copy to each destination →
/// retention on each destination → trim local archives → record status → webhook.
/// A failing destination does not stop the others; the run then counts as failed.
/// </summary>
public sealed class BackupRunner
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly IBackupCreator _creator;
    private readonly IDestinationFactory _destinations;
    private readonly SecretStore _secrets;
    private readonly StateStore _state;
    private readonly IBackupEncryptor _encryptor;
    private readonly WebhookNotifier _webhook;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;

    public BackupRunner(
        IBackupCreator creator,
        IDestinationFactory destinations,
        SecretStore secrets,
        StateStore state,
        IBackupEncryptor encryptor,
        WebhookNotifier webhook,
        ILogger logger,
        TimeProvider? clock = null)
    {
        _creator = creator;
        _destinations = destinations;
        _secrets = secrets;
        _state = state;
        _encryptor = encryptor;
        _webhook = webhook;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Gets a value indicating whether a backup is running now.</summary>
    public static bool IsRunning => Gate.CurrentCount == 0;

    public async Task<BackupRun> RunAsync(PluginConfiguration config, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (!await Gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("A backup is already running.");
        }

        try
        {
            var run = await RunCoreAsync(config, progress, cancellationToken).ConfigureAwait(false);
            var state = _state.Load();
            state.LastRun = run;
            if (run.Success)
            {
                state.LastSuccess = run;
            }

            _state.Save(state);
            await NotifyAsync(config, run, cancellationToken).ConfigureAwait(false);
            return run;
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<BackupRun> RunCoreAsync(PluginConfiguration config, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var started = _clock.GetUtcNow();
        var results = new List<DestinationResult>();
        string? archive = null;
        string? upload = null;
        string? fileName = null;
        long size = 0;
        var encrypt = config.EncryptCopies;
        try
        {
            progress?.Report(5);
            archive = await _creator.CreateAsync(
                new BackupContent(config.IncludeMetadata, config.IncludeSubtitles, config.IncludeTrickplay),
                cancellationToken).ConfigureAwait(false);
            size = new FileInfo(archive).Length;
            RememberLocalArchive(archive, config.KeepLocalArchives);
            _logger.LogInformation("Backup created: {Archive} ({Size} bytes)", Path.GetFileName(archive), size);
            progress?.Report(40);

            var destinations = _destinations.Create(config);
            fileName = BackupFileName.For(started, encrypt);
            if (destinations.Count == 0)
            {
                return Finish(started, true, fileName, size, encrypt, null, results);
            }

            upload = archive;
            if (encrypt)
            {
                var password = _secrets.Get(SecretNames.EncryptionPassword)
                    ?? throw new InvalidOperationException("Encryption is on but no encryption password is set.");
                upload = Path.Combine(_creator.BackupFolder, fileName + ".tmp");
                await _encryptor.EncryptAsync(archive, upload, password, cancellationToken).ConfigureAwait(false);
            }

            progress?.Report(55);
            var step = 40.0 / destinations.Count;
            var done = 0;
            foreach (var (id, destination, error) in destinations)
            {
                results.Add(await CopyAsync(id, destination, error, upload, fileName, config, cancellationToken).ConfigureAwait(false));
                progress?.Report(55 + (step * ++done));
            }

            var failed = results.Where(r => !r.Success).ToList();
            var summary = failed.Count == 0 ? null : string.Join("; ", failed.Select(r => $"{r.Id}: {r.Error}"));
            return Finish(started, failed.Count == 0, fileName, size, encrypt, summary, results);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Backup failed");
            return Finish(started, false, fileName, size, encrypt, ex.Message, results);
        }
        finally
        {
            if (upload is not null && upload != archive)
            {
                TryDelete(upload);
            }

            progress?.Report(100);
        }
    }

    private async Task<DestinationResult> CopyAsync(
        string id,
        IBackupDestination? destination,
        string? buildError,
        string upload,
        string fileName,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        if (destination is null)
        {
            return new DestinationResult(id, id, false, buildError, 0);
        }

        try
        {
            await destination.UploadAsync(upload, fileName, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Backup copied to {Destination}", destination.DisplayName);

            var policy = new RetentionPolicy(config.KeepDaily, config.KeepWeekly, config.KeepMonthly);
            var existing = await destination.ListAsync(cancellationToken).ConfigureAwait(false);
            var toDelete = policy.SelectForDeletion(existing, b => b.CreatedUtc)
                .Where(b => b.Name != fileName) // never delete what was just written
                .ToList();
            foreach (var old in toDelete)
            {
                await destination.DeleteAsync(old.Name, cancellationToken).ConfigureAwait(false);
            }

            if (toDelete.Count > 0)
            {
                _logger.LogInformation("Retention removed {Count} old backups from {Destination}", toDelete.Count, destination.DisplayName);
            }

            return new DestinationResult(id, destination.DisplayName, true, null, toDelete.Count);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Copy to {Destination} failed", destination.DisplayName);
            return new DestinationResult(id, destination.DisplayName, false, ex.Message, 0);
        }
        finally
        {
            (destination as IDisposable)?.Dispose();
        }
    }

    private void RememberLocalArchive(string archive, int keep)
    {
        var state = _state.Load();
        state.LocalArchives.Remove(archive);
        state.LocalArchives.Add(archive);
        if (keep > 0)
        {
            while (state.LocalArchives.Count > keep)
            {
                TryDelete(state.LocalArchives[0]);
                state.LocalArchives.RemoveAt(0);
            }
        }

        _state.Save(state);
    }

    private async Task NotifyAsync(PluginConfiguration config, BackupRun run, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(config.WebhookUrl)
            || !(run.Success ? config.WebhookOnSuccess : config.WebhookOnFailure)
            || !Uri.TryCreate(config.WebhookUrl, UriKind.Absolute, out var url))
        {
            return;
        }

        try
        {
            await _webhook.SendAsync(url, run, _creator.ServerName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The URL may carry a token: log only the host.
            _logger.LogWarning("Webhook to {Host} failed: {Message}", url.Host, ex.Message);
        }
    }

    private BackupRun Finish(DateTimeOffset started, bool success, string? fileName, long size, bool encrypted, string? error, List<DestinationResult> results)
        => new(started, _clock.GetUtcNow(), success, fileName, size, encrypted, error, results);

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException ex)
        {
            _logger.LogWarning("Could not delete {File}: {Message}", Path.GetFileName(path), ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning("Could not delete {File}: {Message}", Path.GetFileName(path), ex.Message);
        }
    }
}
