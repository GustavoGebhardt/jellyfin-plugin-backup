using Amazon.S3;
using Amazon.S3.Model;
using Jellyfin.Plugin.BackupManager.Core;

namespace Jellyfin.Plugin.BackupManager.Tests;

/// <summary>
/// Runs against a real S3-compatible server when BACKUP_TEST_S3_URL, BACKUP_TEST_S3_ACCESS_KEY and
/// BACKUP_TEST_S3_SECRET_KEY are set (for example a local MinIO); otherwise does nothing.
/// </summary>
public class S3DestinationTests
{
    [Fact]
    public async Task UploadListDownloadDeleteAgainstARealServer()
    {
        var url = Environment.GetEnvironmentVariable("BACKUP_TEST_S3_URL");
        var key = Environment.GetEnvironmentVariable("BACKUP_TEST_S3_ACCESS_KEY");
        var secret = Environment.GetEnvironmentVariable("BACKUP_TEST_S3_SECRET_KEY");
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(key) || string.IsNullOrEmpty(secret))
        {
            return;
        }

        var bucket = "jbm-test-" + Guid.NewGuid().ToString("N")[..8];
        using (var admin = new AmazonS3Client(key, secret, new AmazonS3Config { ServiceURL = url, ForcePathStyle = true, AuthenticationRegion = "us-east-1" }))
        {
            await admin.PutBucketAsync(bucket);
            await admin.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = "jellyfin/unrelated.zip", ContentBody = "keep" });
        }

        using var dir = new TempDir();
        var bytes = new byte[12 * 1024 * 1024]; // above the multipart threshold
        Random.Shared.NextBytes(bytes);
        await File.WriteAllBytesAsync(dir.File("in.zip"), bytes);

        using var destination = new S3Destination(new S3Settings(url, "us-east-1", bucket, "/jellyfin/", true, key, secret));
        var name = BackupFileName.For(DateTimeOffset.UtcNow, encrypted: true);
        await destination.UploadAsync(dir.File("in.zip"), name, CancellationToken.None);

        var list = await destination.ListAsync(CancellationToken.None);
        var item = Assert.Single(list);
        Assert.Equal(name, item.Name);
        Assert.True(item.Encrypted);
        Assert.Equal(bytes.Length, item.SizeBytes);

        Assert.Equal(bytes.Length, await destination.GetSizeAsync(name, CancellationToken.None));
        Assert.Null(await destination.GetSizeAsync(BackupFileName.For(DateTimeOffset.UtcNow.AddDays(-1), false), CancellationToken.None));

        await destination.DownloadAsync(name, dir.File("out.zip"), CancellationToken.None);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(dir.File("out.zip")));

        await destination.DeleteAsync(name, CancellationToken.None);
        Assert.Empty(await destination.ListAsync(CancellationToken.None));
    }
}
