using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.BackupManager.Core;

/// <summary>
/// Posts a small JSON document about a backup run to a user-provided URL, optionally with extra
/// headers and an HMAC-SHA256 signature, and pings heartbeat URLs (Healthchecks.io, Uptime Kuma
/// push, Cronitor…).
/// </summary>
public sealed class WebhookNotifier
{
    public const string TimestampHeader = "X-BackupManager-Timestamp";
    public const string SignatureHeader = "X-BackupManager-Signature";

    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type", "Content-Length", "Host", "Transfer-Encoding", TimestampHeader, SignatureHeader,
    };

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

    /// <summary>
    /// Parses extra headers, one "Name: value" per line. Returns the valid headers and the line
    /// numbers that were ignored (bad syntax or a header the plugin sets itself). Values are
    /// never part of the result for ignored lines, so they can be logged safely.
    /// </summary>
    public static (IReadOnlyList<KeyValuePair<string, string>> Headers, IReadOnlyList<int> IgnoredLines) ParseHeaders(string? text)
    {
        var headers = new List<KeyValuePair<string, string>>();
        var ignored = new List<int>();
        var lines = (text ?? string.Empty).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            var name = colon > 0 ? line[..colon].Trim() : string.Empty;
            var value = colon > 0 ? line[(colon + 1)..].Trim() : string.Empty;
            if (name.Length == 0 || !name.All(IsTokenChar) || ReservedHeaders.Contains(name) || value.Any(char.IsControl))
            {
                ignored.Add(i + 1);
                continue;
            }

            headers.Add(new(name, value));
        }

        return (headers, ignored);
    }

    /// <summary>Signature of a body: "sha256=" + hex(HMAC-SHA256(secret, timestamp + "." + body)).</summary>
    public static string Sign(string secret, string timestamp, byte[] body)
    {
        var prefix = Encoding.UTF8.GetBytes(timestamp + ".");
        var data = new byte[prefix.Length + body.Length];
        prefix.CopyTo(data, 0);
        body.CopyTo(data, prefix.Length);
        return "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), data));
    }

    /// <summary>Sends the payload; throws when the endpoint does not answer 2xx.</summary>
    public async Task SendAsync(
        Uri url,
        BackupRun run,
        string serverName,
        IReadOnlyList<KeyValuePair<string, string>>? headers,
        string? signingSecret,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var body = JsonSerializer.SerializeToUtf8Bytes(Payload(run, serverName));
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        // Buffered body with Content-Length: many simple receivers do not read chunked requests.
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        foreach (var (name, value) in headers ?? [])
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        if (!string.IsNullOrEmpty(signingSecret))
        {
            var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            request.Headers.Add(TimestampHeader, timestamp);
            request.Headers.Add(SignatureHeader, Sign(signingSecret, timestamp, body));
        }

        using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Calls a heartbeat URL with GET; throws when it does not answer 2xx.</summary>
    public async Task PingAsync(Uri url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    // RFC 9110 token characters.
    private static bool IsTokenChar(char c)
        => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c, StringComparison.Ordinal);
}
