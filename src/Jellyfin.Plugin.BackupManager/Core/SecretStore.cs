using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Jellyfin.Plugin.BackupManager.Core;

/// <summary>Names of the secrets this plugin uses.</summary>
public static class SecretNames
{
    public const string EncryptionPassword = "EncryptionPassword";
    public const string S3AccessKey = "S3AccessKey";
    public const string S3SecretKey = "S3SecretKey";
    public const string HealthToken = "HealthToken";
    public const string WebhookHeaders = "WebhookHeaders";
    public const string WebhookSecret = "WebhookSecret";

    /// <summary>
    /// Minimum length of the encryption password. The AES zip format derives its key with
    /// PBKDF2-SHA1 and only 1000 iterations, so the strength has to come from the password.
    /// </summary>
    public const int MinEncryptionPasswordLength = 16;

    /// <summary>Gets every known secret and the environment variable that overrides it.</summary>
    public static IReadOnlyDictionary<string, string> EnvironmentVariables { get; } = new Dictionary<string, string>
    {
        [EncryptionPassword] = "JELLYFIN_BACKUP_ENCRYPTION_PASSWORD",
        [S3AccessKey] = "JELLYFIN_BACKUP_S3_ACCESS_KEY",
        [S3SecretKey] = "JELLYFIN_BACKUP_S3_SECRET_KEY",
        [HealthToken] = "JELLYFIN_BACKUP_HEALTH_TOKEN",
        [WebhookHeaders] = "JELLYFIN_BACKUP_WEBHOOK_HEADERS",
        [WebhookSecret] = "JELLYFIN_BACKUP_WEBHOOK_SECRET",
    };

    /// <summary>Returns an error message when the password is too weak, otherwise null.</summary>
    public static string? CheckEncryptionPassword(string password)
        => password.Length < MinEncryptionPasswordLength
            ? $"The encryption password must have at least {MinEncryptionPasswordLength} characters (a passphrase of several words is best)."
            : null;
}

/// <summary>
/// Secrets are kept out of the plugin configuration (which the Jellyfin API returns to admins)
/// in their own file, readable only by the server user. The API can set them but never returns
/// them. An environment variable, when set, wins over the file (handy with Docker secrets).
/// </summary>
public sealed class SecretStore
{
    private readonly string _path;
    private readonly Func<string, string?> _environment;
    private readonly object _lock = new();

    public SecretStore(string path, Func<string, string?>? environment = null)
    {
        _path = path;
        _environment = environment ?? Environment.GetEnvironmentVariable;
    }

    /// <summary>Gets a secret, or null when it is not set.</summary>
    public string? Get(string name)
    {
        if (SecretNames.EnvironmentVariables.TryGetValue(name, out var variable))
        {
            var fromEnv = _environment(variable);
            if (!string.IsNullOrEmpty(fromEnv))
            {
                return fromEnv;
            }
        }

        lock (_lock)
        {
            return Read().TryGetValue(name, out var value) && !string.IsNullOrEmpty(value) ? value : null;
        }
    }

    /// <summary>Gets where a secret comes from: "environment", "stored" or "missing".</summary>
    public string SourceOf(string name)
    {
        if (SecretNames.EnvironmentVariables.TryGetValue(name, out var variable)
            && !string.IsNullOrEmpty(_environment(variable)))
        {
            return "environment";
        }

        lock (_lock)
        {
            return Read().TryGetValue(name, out var value) && !string.IsNullOrEmpty(value) ? "stored" : "missing";
        }
    }

    /// <summary>Sets (non-empty value) or clears (empty value) secrets; null values are left unchanged.</summary>
    public void Update(IReadOnlyDictionary<string, string?> changes)
    {
        lock (_lock)
        {
            var secrets = Read();
            foreach (var (name, value) in changes)
            {
                if (!SecretNames.EnvironmentVariables.ContainsKey(name) || value is null)
                {
                    continue;
                }

                if (value.Length == 0)
                {
                    secrets.Remove(name);
                }
                else
                {
                    secrets[name] = value;
                }
            }

            Write(secrets);
        }
    }

    private Dictionary<string, string> Read()
    {
        if (!File.Exists(_path))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_path))
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private void Write(Dictionary<string, string> secrets)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temp, options))
        {
            JsonSerializer.Serialize(stream, secrets);
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(temp, _path, overwrite: true);
    }
}
