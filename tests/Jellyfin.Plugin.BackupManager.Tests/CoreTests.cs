using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.BackupManager.Configuration;
using Jellyfin.Plugin.BackupManager.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Jellyfin.Plugin.BackupManager.Tests;

public sealed class TempDir : IDisposable
{
    public TempDir() => Directory.CreateDirectory(Path);

    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jbm-" + Guid.NewGuid().ToString("N"));

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose() => Directory.Delete(Path, true);
}

public class BackupFileNameTests
{
    [Fact]
    public void RoundTripsPlainAndEncryptedNames()
    {
        var at = new DateTimeOffset(2026, 12, 7, 3, 0, 5, TimeSpan.FromHours(-3));
        Assert.Equal("jellyfin-backup-20261207T060005Z.zip", BackupFileName.For(at, false));
        Assert.Equal("jellyfin-backup-20261207T060005Z.encrypted.zip", BackupFileName.For(at, true));

        Assert.True(BackupFileName.TryParse("jellyfin-backup-20261207T060005Z.encrypted.zip", out var parsed, out var enc));
        Assert.Equal(at, parsed);
        Assert.True(enc);
    }

    [Theory]
    [InlineData("jellyfin-backup-20261207T060005Z.zip.partial")]
    [InlineData("jellyfin-backup-2026-12-07.zip")]
    [InlineData("other.zip")]
    [InlineData("../jellyfin-backup-20261207T060005Z.zip")]
    [InlineData("jellyfin-backup-20261399T060005Z.zip")]
    public void IgnoresFilesItDidNotWrite(string name)
        => Assert.False(BackupFileName.TryParse(name, out _, out _));
}

public class RetentionPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 3, 0, 0, TimeSpan.Zero);

    private static List<DateTimeOffset> Daily(int days, int perDay = 1)
        => Enumerable.Range(0, days).SelectMany(d => Enumerable.Range(0, perDay).Select(h => Now.AddDays(-d).AddHours(-h))).ToList();

    [Fact]
    public void KeepsNewestPerDayWeekAndMonth()
    {
        var backups = Daily(400);
        var deleted = new RetentionPolicy(7, 4, 6).SelectForDeletion(backups, d => d).ToHashSet();
        var kept = backups.Where(b => !deleted.Contains(b)).OrderByDescending(b => b).ToList();

        // the last 7 days
        Assert.All(Enumerable.Range(0, 7), d => Assert.Contains(Now.AddDays(-d), kept));
        // 7 days + up to 4 weekly + up to 6 monthly, with overlaps
        Assert.InRange(kept.Count, 7, 17);
        // oldest kept is about 6 months back, nothing from a year ago
        Assert.True(kept[^1] > Now.AddMonths(-7));
        Assert.True(kept[^1] < Now.AddMonths(-4));
    }

    [Fact]
    public void KeepsOnlyTheNewestOfSeveralBackupsInADay()
    {
        var backups = Daily(2, perDay: 3);
        var deleted = new RetentionPolicy(2, 0, 0).SelectForDeletion(backups, d => d);
        Assert.Equal(4, deleted.Count);
        Assert.DoesNotContain(Now, deleted);
        Assert.DoesNotContain(Now.AddDays(-1), deleted);
    }

    [Fact]
    public void AllZeroKeepsEverythingAndNewestIsAlwaysKept()
    {
        var backups = Daily(30);
        Assert.Empty(new RetentionPolicy(0, 0, 0).SelectForDeletion(backups, d => d));
        Assert.DoesNotContain(Now, new RetentionPolicy(0, 0, 1).SelectForDeletion(backups, d => d));
    }
}

public class ZipAesEncryptorTests
{
    [Fact]
    public async Task EncryptsAndDecryptsAndRejectsWrongPassword()
    {
        using var dir = new TempDir();
        var original = dir.File("jellyfin-backup.zip");
        var bytes = new byte[300_000];
        Random.Shared.NextBytes(bytes);
        await File.WriteAllBytesAsync(original, bytes);

        var encryptor = new ZipAesEncryptor();
        await encryptor.EncryptAsync(original, dir.File("enc.zip"), "correct horse", CancellationToken.None);
        var encrypted = await File.ReadAllBytesAsync(dir.File("enc.zip"));
        Assert.False(encrypted.AsSpan().IndexOf(bytes.AsSpan(0, 64)) >= 0, "content must not appear in clear");

        await encryptor.DecryptAsync(dir.File("enc.zip"), dir.File("out.zip"), "correct horse", CancellationToken.None);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(dir.File("out.zip")));

        await Assert.ThrowsAnyAsync<Exception>(() =>
            encryptor.DecryptAsync(dir.File("enc.zip"), dir.File("bad.zip"), "wrong", CancellationToken.None));
    }
}

public class LocalFolderDestinationTests
{
    [Fact]
    public async Task ListsOnlyItsOwnFilesAndRefusesOtherNames()
    {
        using var dir = new TempDir();
        await File.WriteAllTextAsync(dir.File("notes.txt"), "x");
        await File.WriteAllTextAsync(dir.File("source.bin"), "data");
        var destination = new LocalFolderDestination(dir.Path + "/nas");

        await destination.UploadAsync(dir.File("source.bin"), "jellyfin-backup-20261207T030000Z.zip", CancellationToken.None);
        await File.WriteAllTextAsync(dir.Path + "/nas/family-photo.zip", "keep me");

        var list = await destination.ListAsync(CancellationToken.None);
        Assert.Single(list);
        Assert.Equal(4, list[0].SizeBytes);

        await Assert.ThrowsAsync<ArgumentException>(() => destination.DeleteAsync("family-photo.zip", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => destination.DeleteAsync("../notes.txt", CancellationToken.None));
        Assert.True(File.Exists(dir.Path + "/nas/family-photo.zip"));
    }

    [Fact]
    public void RequiresAnAbsolutePath()
        => Assert.Throws<ArgumentException>(() => new LocalFolderDestination("relative/path"));
}

public class SecretStoreTests
{
    [Fact]
    public void StoresPrivatelyAndEnvironmentWins()
    {
        using var dir = new TempDir();
        var env = new Dictionary<string, string?>();
        var store = new SecretStore(dir.File("secrets.json"), n => env.GetValueOrDefault(n));

        store.Update(new Dictionary<string, string?> { [SecretNames.S3SecretKey] = "abc", ["Unknown"] = "ignored" });
        Assert.Equal("abc", store.Get(SecretNames.S3SecretKey));
        Assert.Equal("stored", store.SourceOf(SecretNames.S3SecretKey));
        Assert.DoesNotContain("ignored", File.ReadAllText(dir.File("secrets.json")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(dir.File("secrets.json")));
        }

        env["JELLYFIN_BACKUP_S3_SECRET_KEY"] = "from-env";
        Assert.Equal("from-env", store.Get(SecretNames.S3SecretKey));
        Assert.Equal("environment", store.SourceOf(SecretNames.S3SecretKey));

        store.Update(new Dictionary<string, string?> { [SecretNames.S3SecretKey] = null }); // unchanged
        env.Clear();
        Assert.Equal("abc", store.Get(SecretNames.S3SecretKey));
        store.Update(new Dictionary<string, string?> { [SecretNames.S3SecretKey] = string.Empty }); // cleared
        Assert.Null(store.Get(SecretNames.S3SecretKey));
    }
}

public class BackupRunnerTests
{
    private const string Password = "correct horse battery staple";

    private sealed class FakeCreator(string folder) : IBackupCreator
    {
        public int Count { get; private set; }

        public string BackupFolder => folder;

        public string ServerName => "test-server";

        public BackupContent? Last { get; private set; }

        public async Task<string> CreateAsync(BackupContent content, CancellationToken cancellationToken)
        {
            Last = content;
            var path = Path.Combine(folder, $"jellyfin-native-{++Count}.zip");
            await File.WriteAllTextAsync(path, "backup " + Count, cancellationToken);
            return path;
        }
    }

    private sealed class FailingDestination : IBackupDestination
    {
        public string Id => "s3";

        public string DisplayName => "broken";

        public Task UploadAsync(string localPath, string name, CancellationToken cancellationToken) => throw new IOException("bucket unreachable");

        public Task<IReadOnlyList<RemoteBackup>> ListAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DownloadAsync(string name, string localPath, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<long?> GetSizeAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>A folder whose uploads silently lose data (a truncating NAS or proxy).</summary>
    private sealed class TruncatingDestination(LocalFolderDestination inner) : IBackupDestination
    {
        public string Id => "local";

        public string DisplayName => "truncating";

        public async Task UploadAsync(string localPath, string name, CancellationToken cancellationToken)
        {
            var bytes = await File.ReadAllBytesAsync(localPath, cancellationToken);
            var half = Path.GetTempFileName();
            await File.WriteAllBytesAsync(half, bytes[..(bytes.Length / 2)], cancellationToken);
            await inner.UploadAsync(half, name, cancellationToken);
            File.Delete(half);
        }

        public Task<IReadOnlyList<RemoteBackup>> ListAsync(CancellationToken cancellationToken) => inner.ListAsync(cancellationToken);

        public Task DownloadAsync(string name, string localPath, CancellationToken cancellationToken) => inner.DownloadAsync(name, localPath, cancellationToken);

        public Task DeleteAsync(string name, CancellationToken cancellationToken) => inner.DeleteAsync(name, cancellationToken);

        public Task<long?> GetSizeAsync(string name, CancellationToken cancellationToken) => inner.GetSizeAsync(name, cancellationToken);
    }

    private sealed class FixedFactory(params (string, IBackupDestination?, string?)[] items) : IDestinationFactory
    {
        public IReadOnlyList<(string Id, IBackupDestination? Destination, string? Error)> Create(PluginConfiguration config) => items;
    }

    public sealed class CaptureHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();

        public List<HttpRequestMessage> Posts { get; } = new();

        public List<string> Pings { get; } = new();

        public HttpStatusCode PingStatus { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                Pings.Add(request.RequestUri!.ToString());
                return new HttpResponseMessage(PingStatus);
            }

            Assert.NotNull(request.Content!.Headers.ContentLength); // no chunked body
            Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            Posts.Add(request);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static (BackupRunner Runner, FakeCreator Creator, StateStore State, CaptureHandler Hook, FakeTimeProvider Clock, SecretStore Secrets)
        Build(TempDir dir, IDestinationFactory factory, Func<string, long?>? freeSpace = null)
    {
        Directory.CreateDirectory(dir.File("backups"));
        var creator = new FakeCreator(dir.File("backups"));
        var state = new StateStore(dir.File("data/state.json"));
        var secrets = new SecretStore(dir.File("data/secrets.json"), _ => null);
        var hook = new CaptureHandler();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero));
        var runner = new BackupRunner(creator, factory, secrets, state, new ZipAesEncryptor(), new WebhookNotifier(new HttpClient(hook)), NullLogger.Instance, clock, freeSpace);
        return (runner, creator, state, hook, clock, secrets);
    }

    [Fact]
    public async Task CopiesEncryptsAppliesRetentionAndTrimsLocalArchives()
    {
        using var dir = new TempDir();
        var nas = new LocalFolderDestination(dir.File("nas"));
        var t = Build(dir, new FixedFactory(("local", nas, null)));
        t.Secrets.Update(new Dictionary<string, string?> { [SecretNames.EncryptionPassword] = Password });
        var config = new PluginConfiguration { EncryptCopies = true, KeepDaily = 3, KeepWeekly = 0, KeepMonthly = 0, KeepLocalArchives = 2, IncludeTrickplay = true };

        BackupRun? last = null;
        for (var day = 0; day < 5; day++)
        {
            last = await t.Runner.RunAsync(config, null, CancellationToken.None);
            t.Clock.Advance(TimeSpan.FromDays(1));
        }

        Assert.True(last!.Success, last.Error);
        Assert.True(last.Encrypted);
        Assert.Equal(new BackupContent(true, true, true), t.Creator.Last);
        var remote = await nas.ListAsync(CancellationToken.None);
        Assert.Equal(3, remote.Count);
        Assert.All(remote, r => Assert.True(r.Encrypted));
        Assert.Equal(2, Directory.GetFiles(dir.File("backups"), "jellyfin-native-*.zip").Length);
        Assert.Empty(Directory.GetFiles(dir.File("backups"), "*.tmp"));

        var state = t.State.Load();
        Assert.NotNull(state.LastRun);
        Assert.Equal(last, state.LastRun with { Destinations = last.Destinations });
        Assert.Equal(state.LastRun.FileName, state.LastSuccess!.FileName);
        Assert.Empty(t.Hook.Bodies); // success webhook is off by default
    }

    [Fact]
    public async Task OneFailingDestinationFailsTheRunButOthersStillGetTheBackup()
    {
        using var dir = new TempDir();
        var nas = new LocalFolderDestination(dir.File("nas"));
        var t = Build(dir, new FixedFactory(("local", nas, null), ("s3", new FailingDestination(), null)));
        var config = new PluginConfiguration { WebhookUrl = "https://hooks.example/backup?token=SECRET", WebhookOnFailure = true };

        var run = await t.Runner.RunAsync(config, null, CancellationToken.None);

        Assert.False(run.Success);
        Assert.Contains("bucket unreachable", run.Error);
        Assert.Single(await nas.ListAsync(CancellationToken.None));
        Assert.Null(t.State.Load().LastSuccess);

        var body = Assert.Single(t.Hook.Bodies);
        using var json = JsonDocument.Parse(body);
        Assert.Equal("backup.failed", json.RootElement.GetProperty("event").GetString());
        Assert.Equal("test-server", json.RootElement.GetProperty("server").GetString());
        Assert.Equal(2, json.RootElement.GetProperty("destinations").GetArrayLength());
    }

    [Fact]
    public async Task EncryptionWithoutPasswordFailsClearly()
    {
        using var dir = new TempDir();
        var t = Build(dir, new FixedFactory(("local", new LocalFolderDestination(dir.File("nas")), null)));
        var run = await t.Runner.RunAsync(new PluginConfiguration { EncryptCopies = true }, null, CancellationToken.None);
        Assert.False(run.Success);
        Assert.Contains("no encryption password", run.Error);
        Assert.False(Directory.Exists(dir.File("nas")) && Directory.EnumerateFiles(dir.File("nas")).Any());
    }

    [Fact]
    public async Task NoDestinationIsAFailureNotASuccess()
    {
        using var dir = new TempDir();
        var t = Build(dir, new FixedFactory());
        var run = await t.Runner.RunAsync(new PluginConfiguration { WebhookUrl = "https://hooks.example/x" }, null, CancellationToken.None);
        Assert.False(run.Success);
        Assert.Contains("No destination", run.Error);
        Assert.Null(t.State.Load().LastSuccess);
        Assert.Single(Directory.GetFiles(dir.File("backups"), "jellyfin-native-*.zip")); // still kept locally
        Assert.Single(t.Hook.Bodies); // failure webhook is on by default
    }

    [Fact]
    public async Task UnverifiedCopyFailsAndRetentionDeletesNothing()
    {
        using var dir = new TempDir();
        var nas = new LocalFolderDestination(dir.File("nas"));
        var config = new PluginConfiguration { KeepDaily = 1, KeepWeekly = 0, KeepMonthly = 0 };
        var good = Build(dir, new FixedFactory(("local", nas, null)));
        Assert.True((await good.Runner.RunAsync(config, null, CancellationToken.None)).Success);
        good.Clock.Advance(TimeSpan.FromDays(1));
        Assert.True((await good.Runner.RunAsync(config, null, CancellationToken.None)).Success);
        var before = (await nas.ListAsync(CancellationToken.None)).Select(b => b.Name).ToList();
        Assert.Single(before); // retention works when the copy is verified

        using var dir2 = new TempDir();
        var bad = Build(dir2, new FixedFactory(("local", new TruncatingDestination(nas), null)));
        bad.Clock.Advance(TimeSpan.FromDays(5));
        var run = await bad.Runner.RunAsync(config, null, CancellationToken.None);

        Assert.False(run.Success);
        Assert.Contains("could not be verified", run.Error);
        Assert.Contains("old backups were not deleted", run.Error);
        var after = (await nas.ListAsync(CancellationToken.None)).Select(b => b.Name).ToList();
        Assert.Equal(before, after); // old verified backup kept, broken new copy removed
    }

    [Fact]
    public async Task ShortEncryptionPasswordFailsBeforeAnyCopy()
    {
        using var dir = new TempDir();
        var t = Build(dir, new FixedFactory(("local", new LocalFolderDestination(dir.File("nas")), null)));
        t.Secrets.Update(new Dictionary<string, string?> { [SecretNames.EncryptionPassword] = "short-pw" });
        var run = await t.Runner.RunAsync(new PluginConfiguration { EncryptCopies = true }, null, CancellationToken.None);
        Assert.False(run.Success);
        Assert.Contains("at least 16 characters", run.Error);
        Assert.False(Directory.Exists(dir.File("nas")) && Directory.EnumerateFiles(dir.File("nas")).Any());
    }

    [Fact]
    public async Task NotEnoughSpaceToEncryptFailsWithoutWritingTheTempFile()
    {
        using var dir = new TempDir();
        var t = Build(dir, new FixedFactory(("local", new LocalFolderDestination(dir.File("nas")), null)), _ => 10 * 1024 * 1024);
        t.Secrets.Update(new Dictionary<string, string?> { [SecretNames.EncryptionPassword] = Password });
        var run = await t.Runner.RunAsync(new PluginConfiguration { EncryptCopies = true }, null, CancellationToken.None);
        Assert.False(run.Success);
        Assert.Contains("Not enough free space", run.Error);
        Assert.Empty(Directory.GetFiles(dir.File("backups"), "*.tmp"));
    }

    [Fact]
    public async Task LeftoverTempFilesAreRemovedAtTheStartOfARun()
    {
        using var dir = new TempDir();
        var t = Build(dir, new FixedFactory(("local", new LocalFolderDestination(dir.File("nas")), null)));
        var tmp = dir.File("backups/jellyfin-backup-20261130T030000Z.encrypted.zip.tmp");
        var oldDownload = dir.File("backups/jellyfin-backup-20261129T030000Z.zip.download");
        var newDownload = dir.File("backups/jellyfin-backup-20261130T030000Z.zip.download");
        var foreign = dir.File("backups/someone-else.tmp");
        foreach (var f in new[] { tmp, oldDownload, newDownload, foreign })
        {
            await File.WriteAllTextAsync(f, "x");
        }

        File.SetLastWriteTimeUtc(oldDownload, t.Clock.GetUtcNow().UtcDateTime.AddDays(-1));
        File.SetLastWriteTimeUtc(newDownload, t.Clock.GetUtcNow().UtcDateTime);

        await t.Runner.RunAsync(new PluginConfiguration { LocalEnabled = true }, null, CancellationToken.None);

        Assert.False(File.Exists(tmp));
        Assert.False(File.Exists(oldDownload));
        Assert.True(File.Exists(newDownload)); // may belong to a "Bring back" in progress
        Assert.True(File.Exists(foreign)); // not ours
    }

    [Fact]
    public async Task HeartbeatPingsStartAndResultAndNeverFailsTheBackup()
    {
        using var dir = new TempDir();
        var nas = new LocalFolderDestination(dir.File("nas"));
        var config = new PluginConfiguration
        {
            HeartbeatStartUrl = "https://hc.example/abc/start",
            HeartbeatSuccessUrl = "https://hc.example/abc",
            HeartbeatFailureUrl = "https://hc.example/abc/fail",
        };

        var ok = Build(dir, new FixedFactory(("local", nas, null)));
        Assert.True((await ok.Runner.RunAsync(config, null, CancellationToken.None)).Success);
        Assert.Equal(["https://hc.example/abc/start", "https://hc.example/abc"], ok.Hook.Pings);

        using var dir2 = new TempDir();
        var failing = Build(dir2, new FixedFactory(("s3", new FailingDestination(), null)));
        failing.Hook.PingStatus = HttpStatusCode.InternalServerError; // monitor down: only a warning
        Assert.False((await failing.Runner.RunAsync(config, null, CancellationToken.None)).Success);
        Assert.Equal(["https://hc.example/abc/start", "https://hc.example/abc/fail"], failing.Hook.Pings);
    }

    [Fact]
    public async Task WebhookCarriesExtraHeadersAndAValidSignature()
    {
        using var dir = new TempDir();
        var t = Build(dir, new FixedFactory(("s3", new FailingDestination(), null)));
        t.Secrets.Update(new Dictionary<string, string?>
        {
            [SecretNames.WebhookHeaders] = "Authorization: Bearer abc\nX-Team: ops",
            [SecretNames.WebhookSecret] = "hook-secret",
        });

        await t.Runner.RunAsync(new PluginConfiguration { WebhookUrl = "https://hooks.example/backup" }, null, CancellationToken.None);

        var request = Assert.Single(t.Hook.Posts);
        Assert.Equal("Bearer abc", request.Headers.GetValues("Authorization").Single());
        Assert.Equal("ops", request.Headers.GetValues("X-Team").Single());
        var ts = request.Headers.GetValues(WebhookNotifier.TimestampHeader).Single();
        Assert.Equal(t.Clock.GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), ts);

        // Independent HMAC over the exact bytes received.
        var body = System.Text.Encoding.UTF8.GetBytes(Assert.Single(t.Hook.Bodies));
        using var hmac = new System.Security.Cryptography.HMACSHA256(System.Text.Encoding.UTF8.GetBytes("hook-secret"));
        var expected = "sha256=" + Convert.ToHexStringLower(hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(ts + ".").Concat(body).ToArray()));
        Assert.Equal(expected, request.Headers.GetValues(WebhookNotifier.SignatureHeader).Single());
    }

    [Fact]
    public async Task MisconfiguredDestinationIsReportedNotThrown()
    {
        using var dir = new TempDir();
        var t = Build(dir, new FixedFactory(("s3", null, "The S3 destination needs a bucket.")));
        var run = await t.Runner.RunAsync(new PluginConfiguration(), null, CancellationToken.None);
        Assert.False(run.Success);
        Assert.Contains("needs a bucket", run.Error);
    }

    [Fact]
    public async Task RetrieverBringsAnEncryptedBackupBackDecrypted()
    {
        using var dir = new TempDir();
        var nas = new LocalFolderDestination(dir.File("nas"));
        var factory = new FixedFactory(("local", nas, null));
        var t = Build(dir, factory);
        t.Secrets.Update(new Dictionary<string, string?> { [SecretNames.EncryptionPassword] = Password });
        var config = new PluginConfiguration { EncryptCopies = true };
        var run = await t.Runner.RunAsync(config, null, CancellationToken.None);

        var retriever = new BackupRetriever(factory, t.Secrets, new ZipAesEncryptor());
        var restored = await retriever.RetrieveAsync(config, "local", run.FileName!, dir.File("restore"), CancellationToken.None);

        Assert.Equal("jellyfin-backup-20261201T030000Z.zip", Path.GetFileName(restored));
        Assert.Equal("backup 1", await File.ReadAllTextAsync(restored));
        Assert.Single(Directory.GetFiles(dir.File("restore")));
    }
}

public class WebhookHeaderTests
{
    [Fact]
    public void ParsesValidLinesAndReportsBadOnesWithoutValues()
    {
        var (headers, ignored) = WebhookNotifier.ParseHeaders(
            "Authorization: Bearer x:y\r\n\nX-Ok:1\nno colon here\nContent-Type: text/plain\nBad Name: v\nX-Backupmanager-Signature: forged\n: empty");
        Assert.Equal([new("Authorization", "Bearer x:y"), new KeyValuePair<string, string>("X-Ok", "1")], headers);
        Assert.Equal([4, 5, 6, 7, 8], ignored);
    }

    [Fact]
    public void SignatureMatchesTheDocumentedFormat()
        => Assert.Equal(
            // printf '1765090800.{}' | openssl dgst -sha256 -hmac secret
            "sha256=" + Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData("secret"u8.ToArray(), "1765090800.{}"u8.ToArray())),
            WebhookNotifier.Sign("secret", "1765090800", "{}"u8.ToArray()));
}

public class VerificationAndCleanupTests
{
    [Fact]
    public async Task LocalSizeAndOldPartialsOnly()
    {
        using var dir = new TempDir();
        var nas = new LocalFolderDestination(dir.File("nas"));
        Directory.CreateDirectory(dir.File("nas"));
        var oldPartial = dir.File("nas/jellyfin-backup-20261101T030000Z.zip.partial");
        var freshPartial = dir.File("nas/jellyfin-backup-20261102T030000Z.zip.partial");
        var foreign = dir.File("nas/photos.zip.partial");
        foreach (var f in new[] { oldPartial, freshPartial, foreign })
        {
            await File.WriteAllTextAsync(f, "x");
            File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-2));
        }

        File.SetLastWriteTimeUtc(freshPartial, DateTime.UtcNow);
        await File.WriteAllTextAsync(dir.File("src"), "12345");
        const string name = "jellyfin-backup-20261207T030000Z.zip";

        Assert.Null(await nas.GetSizeAsync(name, CancellationToken.None));
        await nas.UploadAsync(dir.File("src"), name, CancellationToken.None);
        Assert.Equal(5, await nas.GetSizeAsync(name, CancellationToken.None));

        Assert.False(File.Exists(oldPartial));
        Assert.True(File.Exists(freshPartial)); // another server may be writing it
        Assert.True(File.Exists(foreign));
    }

    [Fact]
    public void ReadsRealFreeSpaceOfANestedFolder()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(dir.File("a/b"));
        Assert.InRange(BackupRunner.FreeSpace(dir.File("a/b")) ?? -1, 1, long.MaxValue);
    }

    [Theory]
    [InlineData("short", false)]
    [InlineData("fifteen chars!!", false)]
    [InlineData("sixteen chars!!!", true)]
    public void EncryptionPasswordMinimum(string password, bool accepted)
        => Assert.Equal(accepted, SecretNames.CheckEncryptionPassword(password) is null);
}

public class LocalFolderDurabilityTests
{
    private const string Name = "jellyfin-backup-20261207T030000Z.zip";

    /// <summary>Behaves like an NFS soft mount whose write-back times out: fsync fails.</summary>
    private sealed class FailingFlushStream(string path) : FileStream(path, FileMode.Create)
    {
        public override void Flush(bool flushToDisk)
        {
            if (flushToDisk)
            {
                throw new IOException("Input/output error");
            }

            base.Flush(flushToDisk);
        }
    }

    /// <summary>Loses the tail of the data on close, without any error (what Rack saw on NFS).</summary>
    private sealed class TruncatingStream(string path) : FileStream(path, FileMode.Create)
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                SetLength(Length / 2);
            }

            base.Dispose(disposing);
        }
    }

    private static Task NoWait(TimeSpan delay, CancellationToken token) => Task.CompletedTask;

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }

    [Fact]
    public async Task ShortSizeAfterRenameFailsWithStepAndAttemptsAndLeavesNoFile()
    {
        var (dir, source) = await Source();
        using var _ = dir;
        var waits = new List<TimeSpan>();
        var log = new ListLogger();
        // The share reports fewer bytes for the final name, every time (a real truncation).
        var nas = new LocalFolderDestination(
            dir.File("nas"),
            logger: log,
            delay: (d, _) => { waits.Add(d); return Task.CompletedTask; },
            readSize: p => p.EndsWith(".partial", StringComparison.Ordinal) ? new FileInfo(p).Length : new FileInfo(p).Length - 1000);

        var ex = await Assert.ThrowsAsync<IOException>(() => nas.UploadAsync(source, Name, CancellationToken.None));

        Assert.Contains("attempt 1 of 2 [size after rename]: size 261144 of 262144 bytes (read 6 times over 67 s", ex.Message);
        Assert.Contains("attempt 2 of 2 [size after rename]", ex.Message);
        Assert.Equal(2 * LocalFolderDestination.SettleDelays.Count, waits.Count);
        Assert.Empty(Directory.EnumerateFiles(dir.File("nas"))); // nothing under the final name
        Assert.Equal(2, log.Lines.Count(l => l.Contains("[size after rename]", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ASizeThatCatchesUpIsAcceptedOnlyWhenItMatchesExactly()
    {
        var (dir, source) = await Source();
        using var _ = dir;
        var log = new ListLogger();
        var reads = 0;
        // Attribute cache lag: the first two fresh reads after the rename are short, then exact.
        var nas = new LocalFolderDestination(
            dir.File("nas"),
            logger: log,
            delay: NoWait,
            readSize: p => !p.EndsWith(".partial", StringComparison.Ordinal) && ++reads <= 2 ? 4096 : new FileInfo(p).Length);

        await nas.UploadAsync(source, Name, CancellationToken.None);

        Assert.Equal(3, reads);
        Assert.Equal(new FileInfo(source).Length, new FileInfo(dir.File("nas/" + Name)).Length);
        Assert.Contains(log.Lines, l => l.Contains("was 4096, 4096 and reached the expected 262144 bytes after 7 s", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FreshSizeReadWorksOnARealFile()
    {
        var (dir, source) = await Source();
        using var _ = dir;
        var nas = new LocalFolderDestination(dir.File("nas"), delay: (_, _) => throw new InvalidOperationException("must not wait"));
        await nas.UploadAsync(source, Name, CancellationToken.None);
        Assert.Equal(new FileInfo(source).Length, await nas.GetSizeAsync(Name, CancellationToken.None));
    }

    private static async Task<(TempDir Dir, string Source)> Source()
    {
        var dir = new TempDir();
        var bytes = new byte[256 * 1024];
        Random.Shared.NextBytes(bytes);
        await File.WriteAllBytesAsync(dir.File("src.zip"), bytes);
        return (dir, dir.File("src.zip"));
    }

    [Fact]
    public async Task FsyncFailureFailsAfterOneRetryAndLeavesNoFile()
    {
        var (dir, source) = await Source();
        using var _ = dir;
        var opened = 0;
        var nas = new LocalFolderDestination(dir.File("nas"), p => { opened++; return new FailingFlushStream(p); });

        var ex = await Assert.ThrowsAsync<IOException>(() => nas.UploadAsync(source, Name, CancellationToken.None));

        Assert.Equal(LocalFolderDestination.Attempts, opened);
        Assert.Contains("attempt 1 of 2 [fsync]: Input/output error", ex.Message);
        Assert.Contains("attempt 2 of 2 [fsync]: Input/output error", ex.Message);
        Assert.Empty(Directory.EnumerateFiles(dir.File("nas")));
    }

    [Fact]
    public async Task SilentTruncationIsCaughtBeforeTheRename()
    {
        var (dir, source) = await Source();
        using var _ = dir;
        var nas = new LocalFolderDestination(dir.File("nas"), p => new TruncatingStream(p), delay: NoWait);

        var ex = await Assert.ThrowsAsync<IOException>(() => nas.UploadAsync(source, Name, CancellationToken.None));

        Assert.Contains("attempt 2 of 2 [size before rename]: size 131072 of 262144 bytes", ex.Message);
        Assert.Empty(Directory.EnumerateFiles(dir.File("nas")));
    }

    [Fact]
    public async Task ATransientFailureIsRetriedOnce()
    {
        var (dir, source) = await Source();
        using var _ = dir;
        var opened = 0;
        var nas = new LocalFolderDestination(dir.File("nas"), p => ++opened == 1 ? new FailingFlushStream(p) : File.Create(p));

        await nas.UploadAsync(source, Name, CancellationToken.None);

        Assert.Equal(2, opened);
        Assert.Equal(new FileInfo(source).Length, await nas.GetSizeAsync(Name, CancellationToken.None));
        Assert.Equal(await File.ReadAllBytesAsync(source), await File.ReadAllBytesAsync(dir.File("nas/" + Name)));
        Assert.Single(Directory.EnumerateFiles(dir.File("nas")));
    }
}
