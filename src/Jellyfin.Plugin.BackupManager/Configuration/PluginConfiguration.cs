using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.BackupManager.Configuration;

/// <summary>
/// Plugin settings. Secrets (encryption password, S3 keys) are NOT stored here: see
/// <see cref="Core.SecretStore"/>.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    // What goes into the backup (the database is always included: restore needs it).

    public bool IncludeMetadata { get; set; } = true;

    public bool IncludeSubtitles { get; set; } = true;

    public bool IncludeTrickplay { get; set; }

    // Retention, applied to every destination.

    public int KeepDaily { get; set; } = 7;

    public int KeepWeekly { get; set; } = 4;

    public int KeepMonthly { get; set; } = 6;

    /// <summary>Gets or sets how many archives created by this plugin stay in the server backup folder.</summary>
    public int KeepLocalArchives { get; set; } = 3;

    // Encryption of the copies sent to destinations.

    public bool EncryptCopies { get; set; }

    // Local or mounted folder destination.

    public bool LocalEnabled { get; set; }

    public string LocalPath { get; set; } = string.Empty;

    // S3-compatible destination.

    public bool S3Enabled { get; set; }

    /// <summary>Gets or sets the endpoint; empty means AWS.</summary>
    public string S3ServiceUrl { get; set; } = string.Empty;

    public string S3Region { get; set; } = "us-east-1";

    public string S3Bucket { get; set; } = string.Empty;

    public string S3Prefix { get; set; } = "jellyfin";

    public bool S3ForcePathStyle { get; set; } = true;

    // Webhook.

    public string WebhookUrl { get; set; } = string.Empty;

    public bool WebhookOnSuccess { get; set; }

    public bool WebhookOnFailure { get; set; } = true;

    // Heartbeat (Healthchecks.io, Uptime Kuma push, Cronitor…): GET when a run starts, succeeds or fails.
    // A monitor that expects a ping per day then also catches a backup that never ran.

    public string HeartbeatStartUrl { get; set; } = string.Empty;

    public string HeartbeatSuccessUrl { get; set; } = string.Empty;

    public string HeartbeatFailureUrl { get; set; } = string.Empty;

    // Public health endpoint for monitors (off by default).

    /// <summary>Gets or sets a value indicating whether GET /BackupManager/Health answers without an admin key.</summary>
    public bool HealthEndpointEnabled { get; set; }

    /// <summary>Gets or sets how old the last success may be before the health check reports "late".</summary>
    public int HealthMaxAgeHours { get; set; } = 26;
}
