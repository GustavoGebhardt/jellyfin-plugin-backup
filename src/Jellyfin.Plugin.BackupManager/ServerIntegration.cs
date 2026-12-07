using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.BackupManager.Configuration;
using Jellyfin.Plugin.BackupManager.Core;
using Jellyfin.Server.Implementations.SystemBackupService;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.SystemBackupService;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.BackupManager;

/// <summary>Registers the plugin services in Jellyfin's container.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton(sp => new SecretStore(Path.Combine(DataFolder(sp), "secrets.json")));
        serviceCollection.AddSingleton(sp => new StateStore(Path.Combine(DataFolder(sp), "state.json")));
        serviceCollection.AddSingleton<IBackupEncryptor, ZipAesEncryptor>();
        serviceCollection.AddSingleton<IDestinationFactory, DestinationFactory>();
        serviceCollection.AddSingleton<IBackupCreator, JellyfinBackupCreator>();
        serviceCollection.AddSingleton(sp => new WebhookNotifier(sp.GetRequiredService<IHttpClientFactory>().CreateClient("BackupManager")));
        serviceCollection.AddSingleton(sp => new BackupRunner(
            sp.GetRequiredService<IBackupCreator>(),
            sp.GetRequiredService<IDestinationFactory>(),
            sp.GetRequiredService<SecretStore>(),
            sp.GetRequiredService<StateStore>(),
            sp.GetRequiredService<IBackupEncryptor>(),
            sp.GetRequiredService<WebhookNotifier>(),
            sp.GetRequiredService<ILogger<BackupRunner>>()));
        serviceCollection.AddSingleton<BackupRetriever>();
    }

    /// <summary>Plugin state and secrets live in &lt;data&gt;/backup-manager, outside the plugin configuration.</summary>
    private static string DataFolder(IServiceProvider sp)
        => Path.Combine(sp.GetRequiredService<IApplicationPaths>().DataPath, "backup-manager");
}

/// <summary>Creates backups with Jellyfin's own backup engine.</summary>
public sealed class JellyfinBackupCreator : IBackupCreator
{
    private readonly IBackupService _backupService;
    private readonly IApplicationPaths _paths;
    private readonly IServerApplicationHost _host;

    public JellyfinBackupCreator(IBackupService backupService, IApplicationPaths paths, IServerApplicationHost host)
    {
        _backupService = backupService;
        _paths = paths;
        _host = host;
    }

    public string BackupFolder => _paths.BackupPath;

    public string ServerName => _host.FriendlyName;

    public async Task<string> CreateAsync(BackupContent content, CancellationToken cancellationToken)
    {
        var manifest = await _backupService.CreateBackupAsync(new BackupOptionsDto
        {
            Database = true,
            Metadata = content.Metadata,
            Subtitles = content.Subtitles,
            Trickplay = content.Trickplay,
        }).ConfigureAwait(false);
        var path = Path.IsPathRooted(manifest.Path) ? manifest.Path : Path.Combine(_paths.BackupPath, manifest.Path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Jellyfin reported a backup that does not exist.", path);
        }

        return path;
    }
}

/// <summary>The scheduled task shown in Dashboard → Scheduled Tasks.</summary>
public class BackupTask : IScheduledTask
{
    private readonly BackupRunner _runner;

    public BackupTask(BackupRunner runner) => _runner = runner;

    public string Name => "Backup and copy";

    public string Key => "BackupManagerRun";

    public string Description => "Creates a Jellyfin backup and copies it to the destinations configured in Backup Manager.";

    public string Category => "Backup Manager";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var run = await _runner.RunAsync(config, progress, cancellationToken).ConfigureAwait(false);
        if (!run.Success)
        {
            // Marks the task as failed in the dashboard; details are in the plugin status.
            throw new InvalidOperationException("Backup failed: " + run.Error);
        }
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(3).Ticks,
        };
    }
}
