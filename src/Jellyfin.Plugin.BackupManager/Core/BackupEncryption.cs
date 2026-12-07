using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ICSharpCode.SharpZipLib.Zip;

namespace Jellyfin.Plugin.BackupManager.Core;

/// <summary>
/// Encrypts a backup before it leaves the server. Other formats (age, GPG…) can be added
/// by implementing this interface.
/// </summary>
public interface IBackupEncryptor
{
    /// <summary>Writes an encrypted copy of <paramref name="sourcePath"/> to <paramref name="targetPath"/>.</summary>
    Task EncryptAsync(string sourcePath, string targetPath, string password, CancellationToken cancellationToken);

    /// <summary>Restores the original backup from an encrypted copy.</summary>
    Task DecryptAsync(string encryptedPath, string targetPath, string password, CancellationToken cancellationToken);
}

/// <summary>
/// Standard AES-256 encrypted zip (WinZip AE-2) holding the original Jellyfin backup as its only
/// entry. Any 7-Zip can open it with the password, even without Jellyfin.
/// </summary>
public sealed class ZipAesEncryptor : IBackupEncryptor
{
    /// <inheritdoc />
    public async Task EncryptAsync(string sourcePath, string targetPath, string password, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        await using var output = File.Create(targetPath);
        await using var zip = new ZipOutputStream(output) { Password = password };
        zip.SetLevel(1); // the inner zip is already compressed
        var entry = new ZipEntry(Path.GetFileName(sourcePath))
        {
            AESKeySize = 256,
            DateTime = File.GetLastWriteTimeUtc(sourcePath),
            Size = new FileInfo(sourcePath).Length,
        };
        zip.PutNextEntry(entry);
        await using (var input = File.OpenRead(sourcePath))
        {
            await input.CopyToAsync(zip, cancellationToken).ConfigureAwait(false);
        }

        zip.CloseEntry();
        zip.Finish();
    }

    /// <inheritdoc />
    public async Task DecryptAsync(string encryptedPath, string targetPath, string password, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        using var zip = new ZipFile(encryptedPath) { Password = password };
        if (zip.Count != 1)
        {
            throw new InvalidDataException("Encrypted backup must contain exactly one file.");
        }

        var entry = zip[0];
        if (!entry.IsFile)
        {
            throw new InvalidDataException("Encrypted backup does not contain a file.");
        }

        try
        {
            await using var input = zip.GetInputStream(entry);
            await using var output = File.Create(targetPath);
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        }
        catch (ZipException ex)
        {
            File.Delete(targetPath);
            throw new InvalidDataException("Could not decrypt the backup: wrong password or damaged file.", ex);
        }
    }
}
