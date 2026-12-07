using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.BackupManager.Configuration;
using Jellyfin.Plugin.BackupManager.Core;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.BackupManager.Api;

/// <summary>Request body to set or clear secrets. Null = unchanged, empty = clear.</summary>
public sealed record SecretsUpdate(
    string? EncryptionPassword,
    string? S3AccessKey,
    string? S3SecretKey,
    string? HealthToken = null,
    string? WebhookHeaders = null,
    string? WebhookSecret = null);

/// <summary>
/// Backup Manager API. Admin only (an admin API key works, for monitoring).
/// Secrets can be set here but are never returned.
/// </summary>
[ApiController]
[Route("BackupManager")]
[Authorize(Policy = "RequiresElevation")]
[Produces(MediaTypeNames.Application.Json)]
public class BackupManagerController : ControllerBase
{
    private readonly StateStore _state;
    private readonly SecretStore _secrets;
    private readonly BackupRetriever _retriever;
    private readonly IBackupCreator _creator;
    private readonly ITaskManager _taskManager;

    public BackupManagerController(StateStore state, SecretStore secrets, BackupRetriever retriever, IBackupCreator creator, ITaskManager taskManager)
    {
        _state = state;
        _secrets = secrets;
        _retriever = retriever;
        _creator = creator;
        _taskManager = taskManager;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Status of the last backup, for the dashboard and for monitoring. <c>status</c> is ok,
    /// late (no success for <c>maxAgeHours</c>, default from the settings) or failed. With
    /// <c>?failIfUnhealthy=true</c> answers 503 unless ok, so a plain HTTP monitor can alert.
    /// </summary>
    [HttpGet("Status")]
    public ActionResult<object> GetStatus([FromQuery] bool failIfUnhealthy = false, [FromQuery] int? maxAgeHours = null)
    {
        var state = _state.Load();
        var maxAge = TimeSpan.FromHours(Math.Max(1, maxAgeHours ?? Config.HealthMaxAgeHours));
        var (status, _) = HealthCheck.Evaluate(state, DateTimeOffset.UtcNow, maxAge);
        var healthy = status == HealthCheck.Ok;
        var body = new
        {
            healthy,
            status,
            maxAgeHours = maxAge.TotalHours,
            running = BackupRunner.IsRunning,
            lastRun = state.LastRun,
            lastSuccess = state.LastSuccess,
            hoursSinceLastSuccess = state.LastSuccess is null
                ? (double?)null
                : Math.Round((DateTimeOffset.UtcNow - state.LastSuccess.FinishedUtc).TotalHours, 1),
            secrets = SecretNames.EnvironmentVariables.Keys.ToDictionary(n => n, _secrets.SourceOf),
        };
        return failIfUnhealthy && !healthy ? StatusCode(StatusCodes.Status503ServiceUnavailable, body) : Ok(body);
    }

    /// <summary>
    /// Minimal health for monitors that should not hold an admin API key. Off unless enabled in
    /// the plugin settings (404 then). Requires the plugin's own health token in the
    /// <c>X-Backup-Health-Token</c> header when one is set. Answers only ok/late/failed and the
    /// time of the last success: 200 when ok, 503 otherwise.
    /// </summary>
    [HttpGet("Health")]
    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public ActionResult<object> GetHealth([FromHeader(Name = "X-Backup-Health-Token")] string? token)
    {
        var config = Config;
        if (!config.HealthEndpointEnabled)
        {
            return NotFound();
        }

        if (!HealthCheck.TokenAccepted(_secrets.Get(SecretNames.HealthToken), token))
        {
            return Unauthorized();
        }

        var maxAge = TimeSpan.FromHours(Math.Max(1, config.HealthMaxAgeHours));
        var (status, lastSuccess) = HealthCheck.Evaluate(_state.Load(), DateTimeOffset.UtcNow, maxAge);
        var body = new { status, lastSuccess };
        return status == HealthCheck.Ok ? Ok(body) : StatusCode(StatusCodes.Status503ServiceUnavailable, body);
    }

    /// <summary>Starts the backup task now (same as running it from Scheduled Tasks).</summary>
    [HttpPost("Run")]
    public ActionResult Run()
    {
        if (BackupRunner.IsRunning)
        {
            return Conflict(new { error = "A backup is already running." });
        }

        _taskManager.QueueScheduledTask<BackupTask>();
        return Accepted();
    }

    /// <summary>Checks that every enabled destination can be reached and listed.</summary>
    [HttpPost("Destinations/Test")]
    public async Task<ActionResult<object>> TestDestinations(CancellationToken cancellationToken)
    {
        var results = new List<object>();
        foreach (var id in EnabledIds(Config))
        {
            try
            {
                var destination = _retriever.Find(Config, id);
                try
                {
                    var list = await destination.ListAsync(cancellationToken).ConfigureAwait(false);
                    results.Add(new { id, success = true, name = destination.DisplayName, backups = list.Count, error = (string?)null });
                }
                finally
                {
                    (destination as IDisposable)?.Dispose();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                results.Add(new { id, success = false, name = id, backups = 0, error = ex.Message });
            }
        }

        return Ok(results);
    }

    /// <summary>Lists the backups this plugin wrote to a destination, newest first.</summary>
    [HttpGet("Destinations/{id}/Backups")]
    public async Task<ActionResult<IEnumerable<RemoteBackup>>> ListBackups([FromRoute, Required] string id, CancellationToken cancellationToken)
    {
        try
        {
            var destination = _retriever.Find(Config, id);
            try
            {
                var list = await destination.ListAsync(cancellationToken).ConfigureAwait(false);
                return Ok(list.OrderByDescending(b => b.CreatedUtc));
            }
            finally
            {
                (destination as IDisposable)?.Dispose();
            }
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Copies a backup from a destination into the server backup folder (decrypting it), so it
    /// shows up in Dashboard → Backups and can be restored with Jellyfin's own restore.
    /// </summary>
    [HttpPost("Destinations/{id}/Backups/{name}/Retrieve")]
    public async Task<ActionResult<object>> Retrieve([FromRoute, Required] string id, [FromRoute, Required] string name, CancellationToken cancellationToken)
    {
        try
        {
            var path = await _retriever.RetrieveAsync(Config, id, name, _creator.BackupFolder, cancellationToken).ConfigureAwait(false);
            return Ok(new { path, fileName = System.IO.Path.GetFileName(path) });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { error = ex.Message });
        }
    }

    /// <summary>Where each secret comes from ("environment", "stored", "missing"). Never the value.</summary>
    [HttpGet("Secrets")]
    public ActionResult<object> GetSecrets()
        => Ok(SecretNames.EnvironmentVariables.Keys.ToDictionary(n => n, _secrets.SourceOf));

    /// <summary>Sets or clears secrets. Null fields are left unchanged; empty strings clear.</summary>
    [HttpPost("Secrets")]
    public ActionResult SetSecrets([FromBody, Required] SecretsUpdate update)
    {
        if (!string.IsNullOrEmpty(update.EncryptionPassword)
            && SecretNames.CheckEncryptionPassword(update.EncryptionPassword) is { } weak)
        {
            return BadRequest(new { error = weak });
        }

        if (!string.IsNullOrEmpty(update.WebhookHeaders)
            && WebhookNotifier.ParseHeaders(update.WebhookHeaders).IgnoredLines is { Count: > 0 } bad)
        {
            return BadRequest(new { error = "Invalid webhook header on line " + string.Join(", ", bad) + ". Use one \"Name: value\" per line." });
        }

        _secrets.Update(new Dictionary<string, string?>
        {
            [SecretNames.EncryptionPassword] = update.EncryptionPassword,
            [SecretNames.S3AccessKey] = update.S3AccessKey,
            [SecretNames.S3SecretKey] = update.S3SecretKey,
            [SecretNames.HealthToken] = update.HealthToken,
            [SecretNames.WebhookHeaders] = update.WebhookHeaders,
            [SecretNames.WebhookSecret] = update.WebhookSecret,
        });
        return NoContent();
    }

    private static IEnumerable<string> EnabledIds(PluginConfiguration config)
    {
        if (config.LocalEnabled)
        {
            yield return "local";
        }

        if (config.S3Enabled)
        {
            yield return "s3";
        }
    }
}
