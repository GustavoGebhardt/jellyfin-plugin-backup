using System;
using System.Collections.Generic;
using Jellyfin.Plugin.BackupManager.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.BackupManager;

/// <summary>Backup Manager: schedules Jellyfin's built-in backup and copies it to other places.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public static readonly Guid PluginId = Guid.Parse("959379ff-76e0-4e5b-ac0c-ec7f81a6c609");

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Backup Manager";

    public override Guid Id => PluginId;

    public override string Description => "Scheduled Jellyfin backups with retention, encryption and copies to a folder, NAS or S3.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = "BackupManager",
                DisplayName = "Backup Manager",
                EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
                EnableInMainMenu = true,
                MenuIcon = "backup",
            },
        ];
    }
}
