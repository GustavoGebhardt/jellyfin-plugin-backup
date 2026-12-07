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
  not write are never touched.
- **Encryption** (optional): copies are AES-256 zip files, readable with 7-Zip or `7z x`.
- **Status**: last run and last success in the plugin page and over the API, with a
  optional public health endpoint for monitors (no admin API key needed).
- **Webhook** (optional): a JSON POST on failure and/or success.
- **Bring back**: copies a backup from a destination into the server backup folder
  (decrypted), so it shows up in Dashboard → Backups for the official restore.
- Server backup folder trimming: keeps only the last N archives the plugin created there.

No other plugin is needed.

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

Keep a copy of the encryption password somewhere else: without it the copies cannot be restored.

Notes:
- The webhook URL is stored in the plugin configuration; if it carries a token, only the
  host is ever logged.
- The archive Jellyfin writes in its own backup folder is not encrypted (that is Jellyfin's
  behaviour); encryption applies to the copies sent to destinations.

## Restore

1. Dashboard → Backup Manager → *Backups on destinations* → **Bring back** on the backup you want.
2. Dashboard → Backups → restore it (Jellyfin restarts).

On a new server: install Jellyfin and this plugin, set the same destination and secrets,
then follow the steps above. Without a running plugin, download the file yourself, decrypt
it if needed (`7z x file.encrypted.zip`, gives the original `.zip`) and put it in Jellyfin's
backup folder.

## API

All endpoints except `Health` need an administrator (session or API key from Dashboard → API Keys).

| Method | Path | What |
| --- | --- | --- |
| GET | `/BackupManager/Health` | Optional, off by default, no admin key. Only `{"status": "ok\|late\|failed", "lastSuccess": "..."}`: 200 when ok, 503 otherwise, 404 when off. |
| GET | `/BackupManager/Status` | Last run, last success, running, secret sources. Add `?failIfUnhealthy=true` to get 503 when the last run failed or none exists. |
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

The full `GET /BackupManager/Status` (with `?failIfUnhealthy=true` for 503 on failure)
stays admin only.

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

## S3 tips

- Backblaze B2: endpoint `https://s3.<region>.backblazeb2.com`, region e.g. `us-west-004`.
- Cloudflare R2: endpoint `https://<account id>.r2.cloudflarestorage.com`, region `auto`.
- MinIO and most self-hosted services: keep *path-style addressing* on.
- AWS: leave the endpoint empty and set the region.
- The key only needs list, get, put and delete on the bucket/prefix.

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
