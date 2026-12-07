# Backup Manager for Jellyfin

Completes Jellyfin's built-in backup (Dashboard → Backups). It does not replace it: every
archive is created by Jellyfin's own backup engine and restored with Jellyfin's own restore.
The plugin adds what is missing around it:

- **Schedule**: a scheduled task (Dashboard → Scheduled Tasks → Backup Manager), daily at 03:00 by default.
- **Content**: choose metadata, subtitles and trickplay; the database and configuration are always included.
- **Destinations**: a local folder or mounted NAS share, and S3-compatible storage
  (AWS S3, Backblaze B2, Cloudflare R2, MinIO, Wasabi…).
- **Retention (GFS)** on each destination: keep the newest backup of each of the last N days,
  weeks and months (default 7/4/6). The newest backup is never deleted. Files the plugin did
  not write are never touched. Retention only runs after the new copy is verified on the
  destination (it exists, with the right size); otherwise the run fails and nothing is deleted.
- **Encryption** (optional): copies are AES-256 zip files, readable with 7-Zip or `7z x`.
- **Status**: last run and last success in the plugin page and over the API (ok, late or
  failed), with an optional public health endpoint for monitors (no admin API key needed).
- **Heartbeat** (optional): pings Healthchecks.io, Uptime Kuma push or Cronitor URLs on start,
  success and failure, so a backup that never ran is noticed too.
- **Webhook** (optional): a JSON POST on failure and/or success, with extra headers and an
  optional HMAC-SHA256 signature.
- **Bring back**: copies a backup from a destination into the server backup folder
  (decrypted), so it shows up in Dashboard → Backups for the official restore.
- Server backup folder trimming: keeps only the last N archives the plugin created there.

No other plugin is needed.

A run with no destination enabled counts as **failed**: the archive then exists only on the
server, which is not a backup you can rely on.

## Requirements

Jellyfin 12.0 or newer (tested on 12.4.0).

## Install

1. Dashboard → Plugins → Repositories → add
   `https://raw.githubusercontent.com/GustavoGebhardt/jellyfin-plugin-backup/gh-pages/manifest.json`
2. Catalog → **Backup Manager** → Install, then restart Jellyfin.
3. Dashboard → Backup Manager: pick destinations, save, then **Test destinations** and **Back up now**.

Or download the zip from [Releases](https://github.com/GustavoGebhardt/jellyfin-plugin-backup/releases),
check it against the `.sha256` file, and unzip it into `plugins/Backup Manager_<version>/`
in Jellyfin's data folder (`/config/plugins/` in Docker), then restart.

## Secrets

The encryption password and S3 keys are **not** stored in the plugin configuration XML.
They are kept in `backup-manager/secrets.json` under Jellyfin's data path
(`/config/data/backup-manager/` in the official Docker image), file mode 600, are write-only in
the page and the API, and are never logged. Environment variables override the file, which is
handy in Docker:

| Secret | Environment variable |
| --- | --- |
| Encryption password | `JELLYFIN_BACKUP_ENCRYPTION_PASSWORD` |
| S3 access key | `JELLYFIN_BACKUP_S3_ACCESS_KEY` |
| S3 secret key | `JELLYFIN_BACKUP_S3_SECRET_KEY` |
| Health endpoint token (optional) | `JELLYFIN_BACKUP_HEALTH_TOKEN` |
| Webhook extra headers (optional, one `Name: value` per line) | `JELLYFIN_BACKUP_WEBHOOK_HEADERS` |
| Webhook signing secret (optional) | `JELLYFIN_BACKUP_WEBHOOK_SECRET` |

Keep the encryption password and the S3 keys outside the server too (a password manager):
without the password the encrypted copies cannot be opened, and the server may be what you lose.

### Encryption password

The AES zip format (WinZip AE-2, the one 7-Zip opens) derives the key with PBKDF2-SHA1 and
only 1000 iterations. That is fixed by the format, so **the strength is in the password**:
the plugin requires at least 16 characters; a passphrase of 5 or more random words is best.
A shorter password set through the environment variable makes the run fail with a clear error.

Notes:
- The webhook URL is stored in the plugin configuration; if it carries a token, only the
  host is ever logged.
- The archive Jellyfin writes in its own backup folder is not encrypted (that is Jellyfin's
  behaviour); encryption applies to the copies sent to destinations.
- Encrypting writes a temporary copy next to the archive, so the backup folder needs about the
  archive size free on top of what Jellyfin itself requires. The plugin checks this before
  encrypting and fails clearly when space is short. Temporary files left by a server that
  stopped mid-run are removed at the start of the next run.

## Restore

1. Dashboard → Backup Manager → *Backups on destinations* → **Bring back** on the backup you want.
2. Dashboard → Backups → restore it (Jellyfin restarts).

### On a new server

Jellyfin's backup does not contain plugins, plugin settings or this plugin's data folder
(`backup-manager/`). That is on purpose: the secrets never travel inside the backup. It also
means that on a new server you must:

1. Install Jellyfin and this plugin again.
2. Set the same destination and type the secrets again (S3 keys, encryption password) from
   where you kept them outside the server.
3. Follow the steps above. After the restore, Jellyfin's data comes back, but the plugin
   settings stay as you just set them.

Without a running plugin: download the file yourself, decrypt it if needed
(`7z x file.encrypted.zip`, gives the original `.zip`) and put it in Jellyfin's backup folder.

## API

All endpoints except `Health` need an administrator (session or API key from Dashboard → API Keys).

| Method | Path | What |
| --- | --- | --- |
| GET | `/BackupManager/Health` | Optional, off by default, no admin key. Only `{"status": "ok\|late\|failed", "lastSuccess": "..."}`: 200 when ok, 503 otherwise, 404 when off. |
| GET | `/BackupManager/Status` | Last run, last success, `status` (ok/late/failed), running, secret sources. `?maxAgeHours=N` overrides the "late" limit; `?failIfUnhealthy=true` answers 503 unless ok. |
| POST | `/BackupManager/Run` | Starts the backup task (202; 409 if one is running). |
| POST | `/BackupManager/Destinations/Test` | Connects to and lists every enabled destination. |
| GET | `/BackupManager/Destinations/{local\|s3}/Backups` | Backups on a destination, newest first. |
| POST | `/BackupManager/Destinations/{id}/Backups/{name}/Retrieve` | Brings a backup back to the server backup folder. |
| GET | `/BackupManager/Secrets` | Where each secret comes from: `environment`, `stored` or `missing`. |
| POST | `/BackupManager/Secrets` | Sets secrets: `{"EncryptionPassword": "...", "S3AccessKey": null, "S3SecretKey": ""}` (null keeps, empty clears). |

### Monitoring

In Jellyfin every API key is an administrator key, so a monitor (Uptime Kuma, curl…) should
not hold one. Turn on **Health endpoint for monitors** in the plugin page instead:

- `failed`: the last run failed, or there was never a success.
- `late`: the last success is older than the configured hours (default 26).
- `ok`: otherwise. Only `ok` answers 200.

It never returns file names, paths or error messages. Optionally set a health token (a
random string, not a Jellyfin key); the monitor then sends it in a header:

```sh
curl -fsS -H 'X-Backup-Health-Token: <health token>' https://jellyfin.example/BackupManager/Health
```

In Uptime Kuma: an HTTP monitor on that URL, with the header under *Headers* as
`{"X-Backup-Health-Token": "<health token>"}`. The token is only accepted in the header,
not in the URL, so it does not end up in proxy logs.

The full `GET /BackupManager/Status` (with `?failIfUnhealthy=true` for 503 unless ok)
stays admin only.

### Heartbeat

Push-style monitors alert when a ping does *not* arrive, which catches a task that never ran
(server off, schedule removed). Set any of the three URLs in the plugin page; each is called
with GET:

| Service | Start | Success | Failure |
| --- | --- | --- | --- |
| Healthchecks.io | `https://hc-ping.com/<uuid>/start` | `https://hc-ping.com/<uuid>` | `https://hc-ping.com/<uuid>/fail` |
| Uptime Kuma (Push) | — | `https://kuma.example/api/push/<token>?status=up&msg=OK` | `https://kuma.example/api/push/<token>?status=down&msg=failed` |
| Cronitor | `https://cronitor.link/p/<key>/<job>?state=run` | `…?state=complete` | `…?state=fail` |

With Uptime Kuma Push, leave the **start URL empty**: Kuma counts every push as a sign of
life, so a "start" ping would hide a backup that hung after starting. Use only the success
(`status=up`) and failure (`status=down`) URLs. Healthchecks.io and Cronitor treat "start"
as a separate state, so for them all three URLs are fine.

A failing heartbeat only logs a warning (host only, never the URL) and does not fail the backup.

### Webhook

Webhook body:

```json
{
  "event": "backup.failed",
  "server": "My Jellyfin",
  "success": false,
  "startedAt": "2026-12-07T06:00:00+00:00",
  "finishedAt": "2026-12-07T06:00:04+00:00",
  "durationSeconds": 4.1,
  "fileName": "jellyfin-backup-20261207T060000Z.encrypted.zip",
  "sizeBytes": 15329,
  "encrypted": true,
  "error": "s3: The specified bucket does not exist.",
  "destinations": [
    { "id": "local", "success": true, "error": null, "deleted": 1 },
    { "id": "s3", "success": false, "error": "The specified bucket does not exist.", "deleted": 0 }
  ]
}
```

Optional extra headers (for example `Authorization: Bearer …`) and a signing secret are
stored as secrets. With a signing secret, every request carries:

```
X-BackupManager-Timestamp: 1765090800
X-BackupManager-Signature: sha256=<hex HMAC-SHA256(secret, timestamp + "." + raw body)>
```

The receiver recomputes the HMAC over the raw body, compares in constant time and rejects old
timestamps (for example older than 5 minutes) to stop replays:

```python
import hmac, hashlib, time
def valid(secret: bytes, ts: str, body: bytes, signature: str) -> bool:
    if abs(time.time() - int(ts)) > 300:
        return False
    expected = "sha256=" + hmac.new(secret, ts.encode() + b"." + body, hashlib.sha256).hexdigest()
    return hmac.compare_digest(expected, signature)
```

## S3 tips

- Backblaze B2: endpoint `https://s3.<region>.backblazeb2.com`, region e.g. `us-west-004`.
- Cloudflare R2: endpoint `https://<account id>.r2.cloudflarestorage.com`, region `auto`.
- MinIO and most self-hosted services: keep *path-style addressing* on.
- AWS: leave the endpoint empty and set the region.
- The key only needs list, get (also used to verify each copy), put and delete on the bucket/prefix.

## Build

```sh
dotnet test -c Release                    # unit tests
bash scripts/package.sh 1.0.0.0 "notes"   # artifacts/backup-manager_1.0.0.0.zip
```

The S3 test runs against a real server when `BACKUP_TEST_S3_URL`, `BACKUP_TEST_S3_ACCESS_KEY`
and `BACKUP_TEST_S3_SECRET_KEY` are set (e.g. a local MinIO).

Releases: pushing a tag `vX.Y.Z` builds version `X.Y.Z.0`, publishes the zip on GitHub
Releases and adds it to `manifest.json` on the `gh-pages` branch.

## License

GPL-3.0. See [LICENSE](LICENSE).
