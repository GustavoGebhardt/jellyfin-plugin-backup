using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;

namespace Jellyfin.Plugin.BackupManager.Core;

/// <summary>A backup file stored on a destination.</summary>
public sealed record RemoteBackup(string Name, DateTimeOffset CreatedUtc, long SizeBytes, bool Encrypted);

/// <summary>
/// Somewhere backups are copied to. A new kind of destination (SFTP, WebDAV…) only needs
/// to implement this interface and be added to <see cref="DestinationFactory"/>.
/// </summary>
public interface IBackupDestination
{
    /// <summary>Gets the stable id used by the API ("local", "s3").</summary>
    string Id { get; }

    /// <summary>Gets a human-readable description, without secrets.</summary>
    string DisplayName { get; }

    /// <summary>Copies a local file to the destination under <paramref name="name"/>.</summary>
    Task UploadAsync(string localPath, string name, CancellationToken cancellationToken);

    /// <summary>Lists backups written by this plugin, ignoring any other file.</summary>
    Task<IReadOnlyList<RemoteBackup>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Copies a backup from the destination to <paramref name="localPath"/>.</summary>
    Task DownloadAsync(string name, string localPath, CancellationToken cancellationToken);

    /// <summary>Deletes one backup.</summary>
    Task DeleteAsync(string name, CancellationToken cancellationToken);

    /// <summary>Returns the size of a stored backup, or null when it does not exist (used to verify a copy).</summary>
    Task<long?> GetSizeAsync(string name, CancellationToken cancellationToken);
}

/// <summary>A local or mounted folder (for example a NAS share).</summary>
public sealed class LocalFolderDestination : IBackupDestination
{
    private readonly string _folder;
    private readonly Func<string, FileStream> _create;

    /// <param name="folder">Absolute folder path.</param>
    /// <param name="create">Opens the partial file for writing (tests inject failing streams).</param>
    public LocalFolderDestination(string folder, Func<string, FileStream>? create = null)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathRooted(folder))
        {
            throw new ArgumentException("The local destination needs an absolute folder path.", nameof(folder));
        }

        _folder = folder;
        _create = create ?? File.Create;
    }

    public string Id => "local";

    public string DisplayName => "Folder " + _folder;

    /// <summary>Partial copies older than this are leftovers of an interrupted run and are removed.</summary>
    public static TimeSpan OrphanAge { get; } = TimeSpan.FromHours(6);

    /// <summary>Gets how many times a copy is attempted before the destination counts as failed.</summary>
    public static int Attempts { get; } = 2;

    /// <summary>
    /// Copies to "name.partial", forces it to disk (fsync), checks its size and only then renames
    /// it. On network shares (NFS, SMB) data is written back on close and a write-back error at
    /// close is not reported by .NET, so without fsync a copy can end up silently truncated.
    /// One failed attempt is retried; a failed attempt never leaves a final file behind.
    /// </summary>
    public async Task UploadAsync(string localPath, string name, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_folder);
        RemoveOrphans();
        var target = SafePath(name);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await CopyOnceAsync(localPath, target, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (IOException) when (attempt < Attempts && !cancellationToken.IsCancellationRequested)
            {
                // Try once more: slow NAS shares time out now and then.
            }
        }
    }

    private async Task CopyOnceAsync(string localPath, string target, CancellationToken cancellationToken)
    {
        var partial = target + ".partial";
        try
        {
            var expected = new FileInfo(localPath).Length;
            await using (var input = File.OpenRead(localPath))
            await using (var output = _create(partial))
            {
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true); // surfaces write-back errors that close() would hide
            }

            var written = new FileInfo(partial).Length;
            if (written != expected)
            {
                throw new IOException($"The copy in the folder is incomplete ({written} of {expected} bytes).");
            }

            File.Move(partial, target, overwrite: true);
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Left for the orphan cleanup of a later run.
        }
        catch (UnauthorizedAccessException)
        {
            // Same.
        }
    }

    public Task<IReadOnlyList<RemoteBackup>> ListAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_folder))
        {
            return Task.FromResult<IReadOnlyList<RemoteBackup>>(Array.Empty<RemoteBackup>());
        }

        IReadOnlyList<RemoteBackup> list = new DirectoryInfo(_folder)
            .EnumerateFiles("jellyfin-backup-*.zip")
            .Select(f => BackupFileName.TryParse(f.Name, out var created, out var enc)
                ? new RemoteBackup(f.Name, created, f.Length, enc)
                : null)
            .OfType<RemoteBackup>()
            .ToList();
        return Task.FromResult(list);
    }

    public async Task DownloadAsync(string name, string localPath, CancellationToken cancellationToken)
    {
        await using var input = File.OpenRead(SafePath(name));
        await using var output = File.Create(localPath);
        await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
    }

    public Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        File.Delete(SafePath(name));
        return Task.CompletedTask;
    }

    public Task<long?> GetSizeAsync(string name, CancellationToken cancellationToken)
    {
        var file = new FileInfo(SafePath(name));
        return Task.FromResult(file.Exists ? file.Length : (long?)null);
    }

    /// <summary>
    /// Removes partial copies this plugin left behind when the server stopped mid-copy. Only names
    /// of this plugin, and only old ones: another server may be writing to a shared folder.
    /// </summary>
    private void RemoveOrphans()
    {
        var limit = DateTime.UtcNow - OrphanAge;
        foreach (var file in new DirectoryInfo(_folder).EnumerateFiles("jellyfin-backup-*.zip.partial"))
        {
            if (BackupFileName.TryParse(file.Name[..^".partial".Length], out _, out _) && file.LastWriteTimeUtc < limit)
            {
                file.Delete();
            }
        }
    }

    private string SafePath(string name)
    {
        if (!BackupFileName.TryParse(name, out _, out _))
        {
            throw new ArgumentException("Not a backup written by this plugin: " + name, nameof(name));
        }

        return Path.Combine(_folder, name);
    }
}

/// <summary>Settings of an S3-compatible bucket (AWS, Backblaze B2, Cloudflare R2, MinIO…).</summary>
public sealed record S3Settings(
    string ServiceUrl,
    string Region,
    string Bucket,
    string Prefix,
    bool ForcePathStyle,
    string AccessKey,
    string SecretKey);

/// <summary>An S3-compatible bucket.</summary>
public sealed class S3Destination : IBackupDestination, IDisposable
{
    private readonly S3Settings _settings;
    private readonly AmazonS3Client _client;
    private readonly string _prefix;

    public S3Destination(S3Settings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.Bucket))
        {
            throw new ArgumentException("The S3 destination needs a bucket.", nameof(settings));
        }

        if (string.IsNullOrEmpty(settings.AccessKey) || string.IsNullOrEmpty(settings.SecretKey))
        {
            throw new ArgumentException("The S3 destination needs an access key and a secret key.", nameof(settings));
        }

        _settings = settings;
        _prefix = string.IsNullOrWhiteSpace(settings.Prefix) ? string.Empty : settings.Prefix.Trim('/') + "/";
        var config = new AmazonS3Config
        {
            ForcePathStyle = settings.ForcePathStyle,
            // Many S3-compatible services reject the newer default checksums.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        if (!string.IsNullOrWhiteSpace(settings.ServiceUrl))
        {
            config.ServiceURL = settings.ServiceUrl;
            config.AuthenticationRegion = string.IsNullOrWhiteSpace(settings.Region) ? "us-east-1" : settings.Region;
        }
        else
        {
            config.RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(
                string.IsNullOrWhiteSpace(settings.Region) ? "us-east-1" : settings.Region);
        }

        _client = new AmazonS3Client(new BasicAWSCredentials(settings.AccessKey, settings.SecretKey), config);
    }

    public string Id => "s3";

    public string DisplayName
        => $"S3 {(string.IsNullOrWhiteSpace(_settings.ServiceUrl) ? "AWS" : _settings.ServiceUrl)} / {_settings.Bucket}/{_prefix}";

    public async Task UploadAsync(string localPath, string name, CancellationToken cancellationToken)
    {
        using var transfer = new TransferUtility(_client);
        await transfer.UploadAsync(
            new TransferUtilityUploadRequest
            {
                BucketName = _settings.Bucket,
                Key = Key(name),
                FilePath = localPath,
                ContentType = "application/zip",
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemoteBackup>> ListAsync(CancellationToken cancellationToken)
    {
        var result = new List<RemoteBackup>();
        var request = new ListObjectsV2Request { BucketName = _settings.Bucket, Prefix = _prefix };
        ListObjectsV2Response response;
        do
        {
            response = await _client.ListObjectsV2Async(request, cancellationToken).ConfigureAwait(false);
            foreach (var obj in response.S3Objects ?? new List<S3Object>())
            {
                var name = obj.Key[_prefix.Length..];
                if (!name.Contains('/', StringComparison.Ordinal)
                    && BackupFileName.TryParse(name, out var created, out var enc))
                {
                    result.Add(new RemoteBackup(name, created, obj.Size ?? 0, enc));
                }
            }

            request.ContinuationToken = response.NextContinuationToken;
        }
        while (response.IsTruncated == true);

        return result;
    }

    public async Task DownloadAsync(string name, string localPath, CancellationToken cancellationToken)
    {
        using var transfer = new TransferUtility(_client);
        await transfer.DownloadAsync(
            new TransferUtilityDownloadRequest { BucketName = _settings.Bucket, Key = Key(name), FilePath = localPath },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        var response = await _client.DeleteObjectAsync(_settings.Bucket, Key(name), cancellationToken).ConfigureAwait(false);
        if (response.HttpStatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.OK))
        {
            throw new IOException($"S3 refused to delete {name}: {response.HttpStatusCode}.");
        }
    }

    public async Task<long?> GetSizeAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            var head = await _client.GetObjectMetadataAsync(_settings.Bucket, Key(name), cancellationToken).ConfigureAwait(false);
            return head.ContentLength;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public void Dispose() => _client.Dispose();

    private string Key(string name)
    {
        if (!BackupFileName.TryParse(name, out _, out _))
        {
            throw new ArgumentException("Not a backup written by this plugin: " + name, nameof(name));
        }

        return _prefix + name;
    }
}
