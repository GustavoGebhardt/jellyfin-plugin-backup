using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.BackupManager.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.BackupManager.Core;

/// <summary>Builds the destinations enabled in the configuration, with secrets from <see cref="SecretStore"/>.</summary>
public sealed class DestinationFactory : IDestinationFactory
{
    private readonly SecretStore _secrets;
    private readonly ILogger _logger;

    public DestinationFactory(SecretStore secrets, ILogger<DestinationFactory>? logger = null)
    {
        _secrets = secrets;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    public IReadOnlyList<(string Id, IBackupDestination? Destination, string? Error)> Create(PluginConfiguration config)
    {
        var list = new List<(string, IBackupDestination?, string?)>();
        if (config.LocalEnabled)
        {
            list.Add(Build("local", () => new LocalFolderDestination(config.LocalPath, logger: _logger)));
        }

        if (config.S3Enabled)
        {
            list.Add(Build("s3", () => new S3Destination(new S3Settings(
                config.S3ServiceUrl.Trim(),
                config.S3Region.Trim(),
                config.S3Bucket.Trim(),
                config.S3Prefix.Trim(),
                config.S3ForcePathStyle,
                _secrets.Get(SecretNames.S3AccessKey) ?? string.Empty,
                _secrets.Get(SecretNames.S3SecretKey) ?? string.Empty))));
        }

        return list;
    }

    private static (string, IBackupDestination?, string?) Build(string id, Func<IBackupDestination> create)
    {
        try
        {
            return (id, create(), null);
        }
        catch (ArgumentException ex)
        {
            return (id, null, ex.Message);
        }
    }
}

/// <summary>
/// Brings a backup from a destination back into the server backup folder (decrypting it when
/// needed), where Jellyfin's own restore can use it.
/// </summary>
public sealed class BackupRetriever
{
    private readonly IDestinationFactory _destinations;
    private readonly SecretStore _secrets;
    private readonly IBackupEncryptor _encryptor;

    public BackupRetriever(IDestinationFactory destinations, SecretStore secrets, IBackupEncryptor encryptor)
    {
        _destinations = destinations;
        _secrets = secrets;
        _encryptor = encryptor;
    }

    /// <summary>Returns the path of the archive placed in <paramref name="backupFolder"/>.</summary>
    public async Task<string> RetrieveAsync(PluginConfiguration config, string destinationId, string name, string backupFolder, CancellationToken cancellationToken)
    {
        if (!BackupFileName.TryParse(name, out _, out var encrypted))
        {
            throw new ArgumentException("Not a backup written by this plugin: " + name, nameof(name));
        }

        var destination = Find(config, destinationId);
        try
        {
            Directory.CreateDirectory(backupFolder);
            var target = Path.Combine(backupFolder, name.Replace(".encrypted.zip", ".zip", StringComparison.Ordinal));
            var download = encrypted ? target + ".download" : target + ".partial";
            try
            {
                await destination.DownloadAsync(name, download, cancellationToken).ConfigureAwait(false);
                if (encrypted)
                {
                    var password = _secrets.Get(SecretNames.EncryptionPassword)
                        ?? throw new InvalidOperationException("This backup is encrypted and no encryption password is set.");
                    await _encryptor.DecryptAsync(download, target + ".partial", password, cancellationToken).ConfigureAwait(false);
                }

                File.Move(target + ".partial", target, overwrite: true);
                return target;
            }
            finally
            {
                File.Delete(target + ".download");
                File.Delete(target + ".partial");
            }
        }
        finally
        {
            (destination as IDisposable)?.Dispose();
        }
    }

    /// <summary>Returns the enabled destination with this id, or throws.</summary>
    public IBackupDestination Find(PluginConfiguration config, string destinationId)
    {
        foreach (var (id, destination, error) in _destinations.Create(config))
        {
            if (id == destinationId)
            {
                return destination ?? throw new InvalidOperationException(error);
            }

            (destination as IDisposable)?.Dispose();
        }

        throw new KeyNotFoundException("Destination not enabled: " + destinationId);
    }
}
