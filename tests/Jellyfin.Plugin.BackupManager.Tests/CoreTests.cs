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
    }

    private sealed class FixedFactory(params (string, IBackupDestination?, string?)[] items) : IDestinationFactory
    {
        public IReadOnlyList<(string Id, IBackupDestination? Destination, string? Error)> Create(PluginConfiguration config) => items;
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.NotNull(request.Content!.Headers.ContentLength); // no chunked body
            Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static (BackupRunner Runner, FakeCreator Creator, StateStore State, CaptureHandler Hook, FakeTimeProvider Clock, SecretStore Secrets)
        Build(TempDir dir, IDestinationFactory factory)
    {
        Directory.CreateDirectory(dir.File("backups"));
        var creator = new FakeCreator(dir.File("backups"));
        var state = new StateStore(dir.File("data/state.json"));
        var secrets = new SecretStore(dir.File("data/secrets.json"), _ => null);
        var hook = new CaptureHandler();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero));
        var runner = new BackupRunner(creator, factory, secrets, state, new ZipAesEncryptor(), new WebhookNotifier(new HttpClient(hook)), NullLogger.Instance, clock);
        return (runner, creator, state, hook, clock, secrets);
    }

    [Fact]
    public async Task CopiesEncryptsAppliesRetentionAndTrimsLocalArchives()
    {
        using var dir = new TempDir();
        var nas = new LocalFolderDestination(dir.File("nas"));
        var t = Build(dir, new FixedFactory(("local", nas, null)));
        t.Secrets.Update(new Dictionary<string, string?> { [SecretNames.EncryptionPassword] = "pw" });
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
        t.Secrets.Update(new Dictionary<string, string?> { [SecretNames.EncryptionPassword] = "pw" });
        var config = new PluginConfiguration { EncryptCopies = true };
        var run = await t.Runner.RunAsync(config, null, CancellationToken.None);

        var retriever = new BackupRetriever(factory, t.Secrets, new ZipAesEncryptor());
        var restored = await retriever.RetrieveAsync(config, "local", run.FileName!, dir.File("restore"), CancellationToken.None);

        Assert.Equal("jellyfin-backup-20261201T030000Z.zip", Path.GetFileName(restored));
        Assert.Equal("backup 1", await File.ReadAllTextAsync(restored));
        Assert.Single(Directory.GetFiles(dir.File("restore")));
    }
}
