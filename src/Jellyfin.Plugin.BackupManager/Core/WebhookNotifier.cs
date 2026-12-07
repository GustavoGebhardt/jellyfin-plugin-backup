using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.BackupManager.Core;

/// <summary>Posts a small JSON document about a backup run to a user-provided URL.</summary>
public sealed class WebhookNotifier
{
    private readonly HttpClient _http;

    public WebhookNotifier(HttpClient http) => _http = http;

    /// <summary>Builds the payload sent for <paramref name="run"/>. Contains no secrets.</summary>
    public static object Payload(BackupRun run, string serverName) => new
    {
        @event = run.Success ? "backup.succeeded" : "backup.failed",
        server = serverName,
        success = run.Success,
        startedAt = run.StartedUtc,
        finishedAt = run.FinishedUtc,
        durationSeconds = run.DurationSeconds,
        fileName = run.FileName,
        sizeBytes = run.SizeBytes,
        encrypted = run.Encrypted,
        error = run.Error,
        destinations = run.Destinations.Select(d => new { id = d.Id, success = d.Success, error = d.Error, deleted = d.Deleted }),
    };

    /// <summary>Sends the payload; throws when the endpoint does not answer 2xx.</summary>
    public async Task SendAsync(Uri url, BackupRun run, string serverName, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        // Buffered body with Content-Length: many simple receivers do not read chunked requests.
        using var content = new StringContent(JsonSerializer.Serialize(Payload(run, serverName)), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(url, content, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }
}
