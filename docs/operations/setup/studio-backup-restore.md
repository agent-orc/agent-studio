# Studio website backup and restore

The API of the networked website stack in `deploy/compose/monolith-networked` backs the whole installation up on a schedule, encrypts every archive, verifies the newest one by restoring it into an empty staging host, and copies each archive to a target outside the host (AGT-3574). This page covers what a backup holds, the keys the owner escrows, turning the off-host copy on, watching the state, and the restore onto a new host. The [Studio website](./studio-website.md) page covers installing the stack.

An older, host-level backup with a systemd timer and age encryption (AGT-3365) is still available as an optional second copy; it is described [at the end of this page](#host-level-backup-with-the-systemd-timer).

## What a backup holds

| Data | In the archive | Comes back from |
|---|---|---|
| Workspace (`/data/workspace`): cards, `.metadata` (registries, batch gate and engine state, management audit), the workspace Git repository, `.security` (users and IAM, sessions, API tokens, runner credentials) and the sealed secret store | Yes, as source `workspace`; Git repositories are staged with Git under the repository gate before their files enter the archive | The archive |
| Data home (`/data/home`): CLI logins, SSH keys and known hosts, `.local/share` (batch gate store and leases, gate cache, model routing, prompt overrides, project settings) | Yes, as source `home`, without package caches (`node_modules`, `.cache`, `.npm`, `.nuget`) and `cache` folders | The archive |
| Task storage under `/data/projects` outside checkouts, and registered task storage inside a checkout | Yes, as source `projects` | The archive |
| All local Git refs of each project checkout, including `task/*`, `runner/*`, unpushed integration branches, and `refs/agent-studio/*` | Yes, as a Git bundle per checkout | The archive; refs are fetched after cloning the remote, including when the remote no longer has a result or salvage ref |
| Project checkout working trees and uncommitted files | No; the manifest records each checkout's `origin` URL without credentials and its branch | The project remote and bundled refs; uncommitted files are accepted loss |
| Task worktree directories | No | Recreated from their bundled branches when needed |
| Host certificate state (`/data/host-certificates`) | Yes, as source `host-certificates` | The archive |
| Stack configuration: `.env`, Caddyfiles, `backup-target/` credentials | Yes, as source `stack`, without the `keys/` and `restored-stack/` directories | The archive, into `restored-stack/` for comparison |
| Caddy data (`caddy-data`: certificates and ACME account) and the origin-pull CA (`origin-pull`) | Yes, as sources `caddy-data` and `origin-pull` | The archive |
| Operations Server state (`$STUDIO_DATA_DIR/operations/`): principals, tokens, server history, host and operator revocations, agent spool | Yes, as source `operations` | The archive, followed by offline credential fencing and remote agent re-enrolment |
| Quality Studio `/srv/agent-studio/quality/data` and `/srv/agent-studio/quality/registry` | Yes, as optional sources `quality-data` and `quality-registry` when present | The archive restores both directories, including repository registrations and previous review records. The Studio workspace source restores project to repository mappings. |
| Backend file logs (`/app/logs/backend` in the API container) | No | Accepted loss; new logs start when the API starts |
| Secret store key (`STUDIO_SECRETS_KEY_FILE`) | Never; the manifest records only its fingerprint | The owner's escrowed copy |
| Backup key (`keys/backup/backup.key`) | Never | The owner's escrowed copy |
| Host CA private and public keys (`STUDIO_HOST_CA_DIR`) | No | The owner's escrowed copy, installed with `restore-backup.sh --host-ca` |
| `api-tmp`, `caddy-config`, `frontend-data`, `frontend-config` | No | Recreated at start |
| Control plane lock (`workspace/.security/control-plane.lock`) | No; the running API holds it exclusively | Recreated at start |

Batch gate, review package, gate ledger, and gate capacity state under `home/.local/share/agentstudio/instances/` uses the installation id in `workspace/.batch-state-installation-id`. The API creates the id on first start and moves state from the former path-derived instance folder. On restore to different paths, it updates absolute paths inside the identified instance's JSON evidence records before opening the stores. If another instance folder still holds batch manifests, startup logs `batch-state-unmatched-instance` with both paths so an older archive or an incomplete restore cannot silently appear empty.

With the archive, the backup and secret store keys, the escrowed host CA and the Git remotes, a new host comes back to the state of the backup. The Operations Server source is mandatory: a missing principal file, local token, server database, or unreadable Operations file fails the backup. A Quality Studio installation also needs its image and access to the repository checkouts at the configured repository root. Check that both Quality sources are present in the archive content list before relying on them. Recover excluded services and review security changes made since the backup using the steps below. URL passwords and tokens are removed from recorded `origin` URLs. A file whose content is the secret store key or the backup key, or whose name ends in `.kek`, is left out of every source whatever its path; the archive's content list counts such files.

### Credential content list

The encrypted archive ends with `studio-backup/contents.json`. Its `credentialFiles` map counts files in each class below, including zero counts; one file may count in two classes. In the Operations panel, each archive's **Files** count opens its authenticated content list. The management route is `GET /api/v1/management/backups/{id}/contents` and requires the same permissions as the backup overview. Run `--studio-backup inspect` with the backup key to read the counts offline without restoring. The count is based on known paths, so an operator must also inspect newly added credential locations before treating the list as exhaustive. Local archives and the backup key are on the same host by default; configure an off-host target and escrow the key separately.

| Credential class in `credentialFiles` | Archive members | Key needed to read values |
|---|---|---|
| `access-state-hashes-and-sessions` | `workspace/.security/access-state.json`, its last good copies `access-state.good-*.json`, a damaged file kept after a start with a copy (`access-state.json.damaged-*`, not checked for sealed seeds) and IAM migration snapshots: password, recovery code, session, API token and runner credential hashes, plus IAM state | Backup key |
| `totp-seeds-sealed` | Encrypted TOTP seeds in access state and IAM migration snapshots; existing plaintext seeds are sealed at startup after upgrade | Backup key plus secret store key |
| `secret-store-values-sealed` | `workspace/.security/secrets/items/*/*.sealed.json` secret values | Backup key plus secret store key |
| `stack-environment` | `stack/.env`, including deployment and backup target settings | Backup key |
| `backup-target-credentials` | `stack/backup-target/*`: rclone OAuth configuration, SFTP private key and pinned host keys, or S3 access key pair | Backup key |
| `operations-authority` | Operations principals, local tokens, server database and revocations | Backup key |
| `home-ssh-keys` | `home/.ssh/*`: private keys and SSH configuration | Backup key |
| `provider-cli-and-git-logins` | Provider CLI login files, Git credentials and cloud or Kubernetes credentials under `home/` | Backup key |
| `github-app-git-credentials` | Short-lived GitHub App git credential file under `home/` | Backup key |
| `caddy-tls-and-acme` | `caddy-data/*`: TLS private keys, certificates and ACME account key | Backup key |
| `host-certificates` | `host-certificates/*`: host certificate state | Backup key |
| `origin-pull-ca` | `origin-pull/*`: origin-pull CA material | Backup key |

Backup creation refuses an access-state file or IAM migration snapshot that still contains a plaintext TOTP seed. Repair the secret store key and let the access store finish its startup migration before retrying.

The `workspace/.security` directory also contains passkey public keys and audit records. Git bundles and task storage may hold credentials placed there by users; those contents are protected by the backup key alone. The backup key, secret store key and host CA private key are excluded as described above.

Archives created before this change may still hold plaintext TOTP seeds and have no credential counts. Keep those archives under the old exposure assumption until they expire; rotate enrolled authenticators if an old archive and its backup key may have been disclosed.

## Schedule, retention and verification

The API's `BackupHostedService` checks once a minute, five minutes after start:

- **Backup** every 6 hours (`Backup__IntervalHours`, `.env` `STUDIO_BACKUP_INTERVAL_HOURS`). A failed run is retried after 30 minutes.
- **Retention** after every backup: keep the newest 12 local archives by default (`Backup__RetentionCount`, `STUDIO_BACKUP_RETENTION`). If the newest still-present archive with a recorded successful restore verification falls outside that count, keep it as one extra local fallback. Once a newer archive passes verification, the next retention run can remove the former fallback if it falls outside the requested count. Retention at the off-host target is configured there, because the host has no right to delete there.
- **Off-host copy** of every archive and its `.sha256` file before creation completes when a target is configured. A failed copy is reported as failed and retried after 15 minutes, doubling up to six hours.
- **Restore verification** of the newest good backup once a day (`Backup__VerifyIntervalHours`), and at once when the last verification failed and a newer backup exists. It checks the archive against the checksum recorded at creation, decrypts it, restores every source into an empty staging host below the backup directory with the real restore code, checks every file against the SHA-256 list in the archive, runs `git fsck --connectivity-only` on restored repositories, and deletes the staging host again.

A **Verified** result proves four things: the archive matches its recorded checksum, the backup key on this host opens and authenticates it, every restored file matches its hash, and restored repositories pass the Git connectivity check. It does not prove that the project checkouts can be cloned from their origins (the staging restore skips the clone), and it does not check the owner's escrowed copies of the backup key and the secret store key. The Operations page lists both halves under **What the last verification shows**; the [periodic owner check](#periodic-owner-check-of-the-escrowed-keys) covers the escrowed copies.

Local archives live in `$STUDIO_DATA_DIR/backups` (`Backup__Directory`) as `studio-backup-<UTC time>-<id>.tar.gz.sbk` with a `.sha256` file and a non-secret `.json` record (size, hash, key fingerprints, consistency figures, verification and copy state). The backup directory must lie outside every source; the API refuses to back up otherwise.
Default machine-local state folders use distinct archive source names. A folder that resolves to a source already listed is skipped, and duplicate configured source names are rejected.

### Consistency

A backup never archives a half-written state:

- While the stores are read, the API holds ordinary HTTP mutations (cards, access, secrets, settings). Requests in flight finish first; new ones wait up to 60 seconds (`Backup__MaxRequestHoldSeconds`) and then get `503 backup-in-progress`. The management API, telemetry intake, runner lease and evidence writes and SignalR negotiation are not held; runner writes keep their deadlines and go through the per-file rules below. The hold ends after the read or after 120 seconds (`Backup__MaxWriteHoldSeconds`), whichever comes first; compression and encryption run during the read, the upload after it.
- SQLite databases (board summaries, telemetry, chat index) are copied with the SQLite online backup API, a transactionally consistent snapshot that folds the WAL in.
- JSON stores are replaced by atomic rename; each file is read through one handle and read again when its size or modification time changed during the read.
- Append-only journals (`.jsonl`, `.ndjson`, `.log`) are cut after their last complete line.

Background writers inside the API (runner loops, CLI logs) are not stopped; their files go through the same per-file rules. A file that changed on all five attempts is archived from its last complete read and listed as unsettled in the archive's content list and on the Operations page.

A file or directory that exists but cannot be opened for reading, for example because another process holds an exclusive lock on it, is left out; the backup goes on. The archive's content list names it with the reason, the API logs `backup-files-unreadable`, and the Operations page shows a warning while the newest good backup has such files. A failure to write the archive itself (backup directory not writable, disk full) fails the run with `backup-io-failed` and the path; `Create backup` then answers `409` with that reason instead of `500`.

## Keys

### Which keys a restore needs

| Restore | Key copies to retrieve |
|---|---|
| Scheduled Studio archive | The backup key matching manifest `keyId` to open the archive. The secret store key matching `secretKeyId` to open sealed versions and authenticator seeds in the restored workspace. |
| Optional host-level age archive | The age identity that opens the archive and the secret store key matching its manifest. |
| [Task Server full backup](task-server.md#full-backup-sets) | The attempt wrapping key matching `attemptWrappingKeyFingerprint` in `inventory.json` when the set contains encrypted attempt roots. Task Server full sets use their own backup format. |
| Task Server SQLite-only backup | No attempt roots travel in this backup. Keep the existing root store and its matching wrapping key if the restored authority still needs them. |

Keep key copies apart from their archives. Retain the matching copies for older
archives that are still in your recovery window. A replacement protects new
archives and the current store. If an old key may have leaked, rotate the
credentials protected by that key and review any copies made before rotation.

### Confirm an off-host copy

On the machine that holds the copy, run the matching command below against
that copy. The output is a 16-character hexadecimal fingerprint. Enter it
under **Workspace settings → Credentials → Off-host copy fingerprint**, then
choose **Confirm copy**. Credentials lists the configured file path or
environment variable name, the active key fingerprint, the recorded creation
or replacement time, and the last Owner confirmation for that generation.
Existing keys without a recorded creation or replacement time show **Unknown**.
A missing key or unconfirmed copy appears in the Credentials attention count
and the installation attention list.

```sh
dotnet OrchestratorApi.dll --root-key fingerprint secret-store "$OFF_HOST_KEY_COPY"
dotnet task-server.dll root-key fingerprint "$OFF_HOST_KEY_COPY"
dotnet OrchestratorApi.dll --root-key fingerprint backup "$OFF_HOST_KEY_COPY"
```

The Owner page reads
`GET /api/v1/management/credential-inventory`. Its three
`installation_root_key` items carry a `rootKey` object with `id`, `source`,
`fingerprint`, `generationAt`, and `escrowConfirmedAt`. Times and the
fingerprint can be null. The ids are `secret-store`, `attempt-wrapping`, and
`backup`. State is `missing` if the configured key is unavailable,
`unconfirmed` if the current fingerprint has no matching Owner receipt, and
`ok` after confirmation. The Task Server inventory supplies its key metadata
in the optional `attemptWrappingKey` field. Older servers leave that row
unavailable until upgraded. Studio stores the Owner receipt in its security
state and ties it to the active fingerprint and recorded generation time.

The page sends `PUT /api/v1/management/credential-inventory/root-keys/{id}/escrow`
with `{"fingerprint":"<fingerprint from the copy>"}`. Studio matches a
case-insensitive 16-character hexadecimal fingerprint to the live key for
that id and returns `204` after recording the UTC confirmation time. A
malformed, unknown or mismatched fingerprint returns `400`. A failure to
read the authority or save the confirmation returns `503`. The usual Owner
role and request protection apply. Submit only the fingerprint. The
confirmation records the Owner's attestation that the copy is off-host.
The scheduled Studio backup manifest records the matching confirmation dates
as `backupKeyEscrowConfirmedAt` and `secretKeyEscrowConfirmedAt` when available.

### Rotate the secret store key

1. Stop Studio and any tooling that writes its workspace. Use the same
   installation configuration as Studio, including `TaskRepository`,
   `Secrets:KeyFile`, and its key environment variable if applicable. Run the
   commands from the same configuration directory and as the service account.
   With containers, use an offline invocation of the same image and mounts.
2. Generate a fresh, owner-only file outside the workspace and every backup
   source. Set `NEXT_KEY_FILE` to its path. Keep the existing key configured.
   Retain both protected files until the rotation completes.

   ```sh
   (umask 077 && set -C && openssl rand -base64 32 > "$NEXT_KEY_FILE")
   NEXT_FINGERPRINT=$(dotnet OrchestratorApi.dll --root-key fingerprint secret-store "$NEXT_KEY_FILE")
   dotnet OrchestratorApi.dll --root-key prepare "$NEXT_KEY_FILE" "$NEXT_FINGERPRINT"
   ```

3. After `prepare` confirms verification, configure Studio to read the
   replacement. For a file, point `Secrets:KeyFile` or its container mount
   at the replacement. For an environment source, update the configured
   variable through your protected deployment configuration. Give the
   offline command that same updated configuration.

   ```sh
   dotnet OrchestratorApi.dll --root-key finish "$NEXT_FINGERPRINT"
   ```

4. Start Studio and confirm an off-host copy of the replacement in Credentials.
   Create and verify a new Studio backup.

`prepare` rewraps the data keys for the stored sealed versions, re-authenticates
their metadata, and includes saved authenticator seeds. It checks every staged
file with the replacement before announcing that cutover is ready. The current
key can still read the original store during preparation. If preparation is
interrupted, rerun `prepare` with the same files. Studio refuses to start
with a verified rotation pending. If finishing is interrupted, keep the
replacement configured and rerun `finish` with the same fingerprint. A file
whose fingerprint differs from the expected fingerprint is refused. When
repairing a suspect staged file before any `finish` attempt, keep the original
key and original files in place.

### Rotate the backup key

Stop Studio and generate a protected replacement file outside all backup
sources and destinations. Configure it as `Backup:KeyFile` for the offline
command and for Studio. Record that installed generation before restarting.

```sh
(umask 077 && set -C && openssl rand -base64 32 > "$NEXT_KEY_FILE")
NEXT_FINGERPRINT=$(dotnet OrchestratorApi.dll --root-key fingerprint backup "$NEXT_KEY_FILE")
Backup__KeyFile="$NEXT_KEY_FILE" dotnet OrchestratorApi.dll --root-key record-backup "$NEXT_FINGERPRINT"
```

Confirm the replacement's off-host copy, then create and verify a new backup.
Use the earlier backup key to open archives created with it. Backup rotation
does not rewrite retained archives. [Rotate the Task Server wrapping key on
the Task Server host](task-server.md#rotate-the-attempt-wrapping-key).

### Backup key

Every archive is encrypted with AES-256-GCM in 1 MiB authenticated chunks under a key derived per archive from the backup key (format `STUDIOBK` version 1). A changed, reordered, cut or extended archive, or a wrong key, fails authentication. The archive's plaintext never reaches the disk.

`setup.sh` creates the backup key at `keys/backup/backup.key` in the stack directory (`STUDIO_BACKUP_KEY_DIR`), outside the data directory, and the API mounts that folder read-only. The key is never in a backup, and the API refuses a key inside a source or next to the backups. For an installation set up before AGT-3574, create it and the backup folders with:

```sh
bash backup-key.sh create
```

Escrow it once, apart from the backups and apart from the secret store key copy, for example as its own password manager entry. Run the escrow commands as a host account with Docker access: the key belongs to UID 10001, and `print` reads it through a one-shot container of the edge image pinned by `STUDIO_EDGE_DIGEST`. The shell creates the output file before `print` runs, so a failed `print` (no Docker access, or a file that is not base64 of 32 bytes) says so and exits 1; the `|| rm -f` removes the empty file it leaves behind.

```sh
bash backup-key.sh print > studio-backup.key || rm -f studio-backup.key
```

Without the key file the Operations page shows `backup-key-missing` and no backup runs.

### Secret store key

The API seals secrets with the key-encryption key at `STUDIO_SECRETS_KEY_FILE`, mounted read-only and named by `Secrets__KeyFile`. `setup.sh` creates it outside the data directory, by default at `keys/secrets.kek` in the stack directory. No backup contains it in any form: a stolen archive together with the backup key still does not open the sealed secrets.

Escrow its own copy apart from the backups and apart from the backup key copy, for example as a second password manager entry, with the same Docker access as above:

```sh
bash secret-key.sh print "$STUDIO_DATA_DIR" > studio-secrets.kek || rm -f studio-secrets.kek
```

Every backup manifest records the fingerprint of the key that was in place (shown as the secret key id), and `restore-backup.sh` refuses a key copy with a different fingerprint. Sealed secrets carried over from another installation open only with that installation's key; the restore installs the copy at the path in `.env` before the first start. For an existing installation without `STUDIO_SECRETS_KEY_FILE`, follow the key setup instructions in [Studio website](./studio-website.md#update-and-stop) first.

Keep the two escrowed keys in separate places. The backup key and an archive expose the credential classes marked "Backup key" in the [credential content list](#credential-content-list), including backup-target, SSH, provider, GitHub App, TLS and ACME credentials. TOTP seeds and sealed secret store values require the secret store key as well.

### Check the escrowed copies

This check is required, not optional: a copy counts as escrowed only when its id matches the Operations page. Before you move the two files off the host, and again on each copy in its safe place, run:

```sh
bash backup-key.sh id studio-backup.key    # must equal "Backup key id" on the Operations page
bash secret-key.sh id studio-secrets.kek   # must equal "Secret store key id" on the Operations page
```

Each command prints a 16-character fingerprint, or fails on a file that is not base64 of 32 bytes, such as an empty one. If an id is missing or differs, the copy is no escrow: delete it and repeat `print`. When both match, move the files off the host and delete them here.

### Periodic owner check of the escrowed keys

The daily verification uses the keys on the host, never the escrowed copies. A lost or replaced copy only shows up during a restore, when it is too late. Once a quarter, and after every key rotation, the owner brings each escrowed copy to the host for a moment and compares fingerprints:

```sh
bash backup-key.sh id studio-backup.key      # must equal the key id on the Operations page
bash secret-key.sh id studio-secrets.kek     # must equal the secret key id on the Operations page
```

Delete the copies from the host again afterwards. A different fingerprint means the escrowed copy does not open the current backups or secrets: escrow a new copy with `print` at once. Record the date of the check where the owner keeps the copies.

## Off-host target

Set the target in `.env` and recreate the API container (`docker compose up -d api`). Credentials go into `backup-target/` in the stack directory, owned by UID 10001 with mode 600 (`bash backup-key.sh create` prepares the folder). The API mounts the directory read-only. Give SFTP and S3 credentials write access only.

| `STUDIO_BACKUP_TARGET` | Settings | Notes |
|---|---|---|
| `none` (default) | | Archives stay on the host; the Operations page warns `offhost-not-configured`. |
| `sftp` | `STUDIO_BACKUP_SFTP_HOST`, `STUDIO_BACKUP_SFTP_PORT` (22), `STUDIO_BACKUP_SFTP_USER`, `STUDIO_BACKUP_REMOTE_PATH`; `backup-target/ssh.key` and `backup-target/known_hosts` | OpenSSH `sftp` in batch mode with the pinned host key; there is no trust on first use. Uploads go to `<name>.partial` and are renamed. |
| `s3` | `STUDIO_BACKUP_S3_ENDPOINT` (`https://...`), `STUDIO_BACKUP_S3_REGION`, `STUDIO_BACKUP_S3_BUCKET`, `STUDIO_BACKUP_S3_PREFIX`, `STUDIO_BACKUP_S3_PATH_STYLE` (`true`); `backup-target/s3-access-key-id` and `backup-target/s3-secret-access-key` | Any S3-compatible store through one signed PUT (Signature Version 4), up to 5 GiB per archive. Upload time is bounded by archive size and response headers have a 30-second deadline after the body is sent. |
| `directory` | `STUDIO_BACKUP_MOUNT`, and start with `-f compose.yaml -f compose.backup-mount.yaml` | A mounted remote file system (NFS, SMB, sshfs) writable by UID 10001. A missing mount point fails the copy instead of writing locally. |
| `rclone` | `STUDIO_BACKUP_RCLONE_REMOTES`, `STUDIO_BACKUP_RCLONE_KEEP_DAYS` (14), `STUDIO_BACKUP_RCLONE_KEEP_WEEKS` (8), and `backup-target/rclone.conf` | Copies the encrypted archive and checksum to each named remote. Studio lists and prunes the remote folders. |

For SFTP, create the key with `ssh-keygen -t ed25519 -N '' -f backup-target/ssh.key`, verify the server's host key fingerprint out of band, pin it with `ssh-keyscan -p <port> <host> > backup-target/known_hosts`, and restrict the account on the server, for example with `ForceCommand internal-sftp -d /backups -P remove,rmdir,readdir` in a `Match User` block and a chroot. For S3, grant the access key `s3:PutObject` on the prefix only and enable bucket versioning or object lock, plus an expiry rule for retention. Alert at the target too when no new archive arrived for a day.

Check a new target with the management command `backup-upload` (below); it copies every archive that is not off-host yet.

### Google Drive and OneDrive through rclone

The Studio API image includes rclone v1.73.3 with a pinned SHA-256 for each supported architecture. The backup process runs rclone inside the API container through the same bounded helper-process runner as SFTP.

1. As the Owner, run `rclone config --config ./rclone.conf` from a private directory on a machine with rclone v1.73.3. Add a remote called `gdrive` with backend `drive` and scope `drive.file` before signing in. Google grants access to files created by the OAuth app. Let rclone create the backup folder so the app can access it. A Google OAuth app with publishing status **Testing** issues refresh tokens that expire after seven days for this scope. Publish a custom OAuth app to production for scheduled use. [Google OAuth refresh token expiration](https://developers.google.com/identity/protocols/oauth2#expiration)
2. Add a remote called `onedrive` using a dedicated OneDrive account for backups. In the advanced configuration set `access_scopes` to `Files.ReadWrite offline_access` before signing in. Leave `disable_site_permission` unset so it does not override the scope list. Microsoft Graph offers `Files.ReadWrite.AppFolder` through the `special/approot` endpoint. The pinned rclone OneDrive backend configures and probes a drive root and has no built-in `approot` discovery. An app-folder-only token is unsupported by this setup. Setting a path in `STUDIO_BACKUP_RCLONE_REMOTES` selects a destination within the drive and the token still has drive-wide access. [Microsoft app folder permissions](https://learn.microsoft.com/en-us/graph/onedrive-sharepoint-appfolder) · [rclone OneDrive backend source](https://github.com/rclone/rclone/blob/v1.73.3/backend/onedrive/onedrive.go)
3. If rclone asks whether to use the browser on the machine running `rclone config`, answer **No** to use the separate authorization flow. On a machine with a browser, run the exact `rclone authorize` command it prints. Keep any arguments it supplies so the authorization uses the selected OAuth settings. Sign in, then paste the result into the waiting rclone prompt. Rclone saves each OAuth token in its remote section in `rclone.conf`. [Rclone remote authorization](https://rclone.org/remote_setup/)
4. Transfer the config securely to the host. From the stack directory, install it with `sudo install -o 10001 -g 10001 -m 0600 /private/path/rclone.conf ./backup-target/rclone.conf`. Compose mounts it at `/run/backup-target/rclone.conf` via the read-only backup credentials directory. Studio refuses copies when the file is accessible to group or other users. Rclone refreshes access tokens in memory. If the stored grant expires or is revoked, repeat authorization and replace the host config.
5. Add these settings to the stack's `.env`, recreate the API container, and use **Copy off-host** or `backup-upload`. Remote names start with a letter or digit and may also contain dots, underscores and hyphens. Use a folder dedicated to this installation on each remote.

   ```dotenv
   STUDIO_BACKUP_TARGET=rclone
   STUDIO_BACKUP_RCLONE_REMOTES=gdrive:Backups/agent-studio,onedrive:Backups/agent-studio
   STUDIO_BACKUP_RCLONE_KEEP_DAYS=14
   STUDIO_BACKUP_RCLONE_KEEP_WEEKS=8
   ```

Studio stages both files as `<name>.partial`, then renames the checksum before the archive. Every configured remote gets an attempt. The panel and backup log show the number of failed remotes and the failed command. **Copied** means the copy and retention completed on every remote. A retry tries the entire set again, and adding a remote makes locally retained copies eligible for upload to the new set. To recover, download the final archive and matching checksum from either provider and follow the fresh-host restore steps below.

After each successful pair, Studio keeps every archive younger than the configured day window and the newest archive in each ISO week in the configured week window. The week window includes the current UTC ISO week and the preceding seven by default. Both settings take positive whole numbers. Studio uses the UTC creation date encoded in the archive name and deletes older archives with their checksums. The rclone credential can read and delete its accessible files. Recovery of discarded or maliciously deleted copies depends on the providers' recycle bins and their recovery limits.

## Watching backups

**Settings → Operations** shows one **Installation backups** panel to owners and operators: the state, the last good backup with its time, age and size, the last restore verification, the off-host copy state and target, the schedule and the recent archives. Project Operations pages link to this installation view. When the backup key is absent, the warning links this runbook. The key file and API configuration require host access; Studio does not create or escrow a backup key through the browser. The panel warns when:

| Code | Meaning |
|---|---|
| `backup-stale` | The newest good backup is older than 12 hours (`Backup__StaleAfterHours`, `STUDIO_BACKUP_STALE_AFTER_HOURS`). Also a `backup-stale` health reason in `GET /api/v1/management/status`. |
| `backup-missing` | No good backup exists yet. |
| `backup-failed` | The last run failed; the message carries the reason. Also a `backup-failed` health reason. |
| `backup-key-missing`, `backup-not-configured`, `backup-disabled` | No backup can run. |
| `verification-failed`, `verification-overdue` | The last restore verification failed, or none ran within two verification intervals. |
| `offhost-not-configured`, `offhost-invalid`, `offhost-pending`, `offhost-failed` | The newest backup is not, or not yet, off the host. |
| `host-ca-mismatch` | The configured host CA differs from the fingerprint in host certificate state, its public key is unreadable, or older issued state has no recorded fingerprint. Install the escrowed CA before issuing certificates. |

The **Fresh-host recovery handoff** in that panel lists the archive and checksum, escrowed backup and secret store key copies, escrowed host CA private and public keys, project Git remotes, Operations Server state and the optional Quality Studio. It shows the last check this installation can substantiate. Escrowed copies, CA material, remote read access and the Operations source in an older archive need separate checks; a successful staging verification does not change those statuses. Record the external check date and result with the escrow records. Each row links to its exact restore or escrow step. **Download owner handoff** writes a text snapshot of those statuses and the runbook links for storage away from the host. The file contains archive metadata and key fingerprints, never key bytes. Download it after a new backup and keep it with the owner's recovery records, separate from the escrowed keys.

The panel also shows (AGT-3734):

- **Restored from a backup**, after an offline restore: the archive, when it was made and on which host, when and by whom it was restored, the backup key and secret store key fingerprints, and that work done on the old host after the archive time is not in this installation. The receipt comes from `<workspace>/.audit/restore-receipts.jsonl`; the same restore is a `backup-restore` row in the management audit `<workspace>/.audit/management.jsonl`.
- **Archives at the off-host target that this host does not know**, for example those of a lost host. The panel lists complete archive names from a `directory` or `rclone` target within five seconds. With rclone it counts each archive name once across the configured remotes. SFTP and S3 use write-only credentials. List those targets with an account that may read them.
- **What the last verification shows**: what a verified run proved and what it did not (see [Schedule, retention and verification](#schedule-retention-and-verification)).

Owners and operators read the same state from `GET /api/v1/management/backups` (`no-store`). Operator agents, whose credentials never reach `/api/v1`, read it from `GET /api/operator/backups` or `studio-op backups`; a caller without installation-wide operate permission does not see the target or the key fingerprints, and host paths in its error text read `<path>`. Off-host errors and warning text in that scoped view contain no target detail. In the UI, **Settings > Task Server** offers **Create backup**, **Verify restore**, **Apply retention**, and **Copy off-host**. Preview an action there, then confirm it to run. Settings > Retention covers task and artifact retention and points to these installation controls; it does not list full backup sets. The management commands of `POST /api/v1/management/commands` run the same engine: `backup-create`, `restore-verify` (optional `backupId`), `backup-retention` (optional `retentionCount`) and `backup-upload`. Each needs `dryRun: false` and `confirmation` equal to the kind for a real run; `backup-create` no longer needs maintenance mode. A `backup-retention` run that keeps fewer archives than `Backup__RetentionCount` needs the Owner role; operators may preview it and may apply the configured count.

The retention preview and confirmed run both use the requested count and report the extra restore-verified fallback by ID when one is kept. Each selected removal deletes the local encrypted archive, its checksum file, and the catalogue record.

Before retiring or moving a host, run `backup-create` and wait until the newest backup shows **Copied** in the Installation backups panel. The command result reports whether that archive was copied, whether its copy failed, or whether no target is configured. If the copy failed, keep the host available and retry with `backup-upload`; a locally created archive is not yet safe from host loss.

### Backup audit

Every backup create, off-host copy, restore verification and retention, scheduled or manual, writes a record to the control plane audit chain (stream `backup`, operations `backup.create`, `backup.upload`, `backup.verify`, `backup.retention`) with the actor and the outcome `succeeded`, `failed` or `denied`. Scheduled runs show the actor `schedule`; manual commands the principal, and an operator session the session with the Owner who delegated it. The offline `decrypt` and `restore` tools record `backup.decrypt` and `backup.restore` with the actor `offline:<account>` (`restore-backup.sh` passes `offline:<user>@<host>`). The Owner reads the records under **Settings > Access > Backup activity** or from `GET /api/auth/audit/backups`. The management command ledger `workspace/.audit/management.jsonl` stays the idempotency record of the commands.

Authenticated management reads also write `backup.inventory.read` for `GET /api/v1/management/backups` and `backup.contents.read` for `GET /api/v1/management/backups/{id}/contents`. A content-list record names the archive when the route identifier has archive syntax. Successful and failed reads have separate outcomes. Repeated reads by the same actor for the same operation, archive, and outcome produce at most one record per minute per server process, so page polling does not flood the chain. Read records contain fixed summaries and no credential values.

## Restore onto a new host

Restore needs the archive with its `.sha256` file, the backup key copy, the secret store key copy, the escrowed host CA private key and matching `.pub` file, and read access to the project remotes. It writes into a fresh stack from `setup.sh` that has not been started. Keep the host CA copy separate from data backups: certificates already enrolled on hosts trust this CA.

1. <span id="fresh-host-step-1"></span>On the new host, extract the matching release's `deploy/compose/monolith-networked` directory and run `bash setup.sh [--cloudflare | --private] <version> <hostname> <data-directory>`. Do not start the stack. Use the version that made the backup or a newer one. Supply the internal OCI namespace and pinned release digests as described in [internal artifact delivery](./networked-deploy.md#internal-artifact-delivery).
2. <span id="fresh-host-step-2"></span>Fetch the archive and its `.sha256` file from the off-host target with an account that may read it. Bring both key copies and the escrowed host CA private key with its `.pub` file to the host temporarily. Compare the archive against its checksum before restoring: `sha256sum --check <archive>.sha256` in the directory containing both files. If the target is SFTP, use an account with read access and fetch both files with `sftp`; if it is S3, use an account with `GetObject` access to fetch both objects; if it is a mounted directory, copy both files from that mount. The live Studio host has write-only target credentials and cannot fetch them for you.
3. <span id="fresh-host-step-3"></span>Load an SSH agent with a key that can clone each project remote (`ssh-add`), or use HTTPS remotes that need no credentials.
4. <span id="fresh-host-step-4"></span>Run `bash restore-backup.sh --key <backup-key-copy> --secret-key <secret-key-copy> --host-ca <escrowed-ca-private-key> <archive>` in the stack directory. Place the matching public key at `<escrowed-ca-private-key>.pub`. A one-shot container of the stack's API image checks the checksum and both key fingerprints, clones every checkout from its recorded origin and branch, and only then writes the workspace, home, task storage, Operations state, host certificates, Caddy data and origin-pull CA, fetches all local refs from the bundles, and checks every file against its hash. It refuses a running stack and any target that already holds a file; the only exception is the workspace repository that `setup.sh` initialized (its single installer commit of `.gitignore` and a clean working tree), which the archived workspace and its repository replace. It installs both key copies and the host CA, checks the CA fingerprint against restored certificate state when recorded, and writes the archived stack configuration into `restored-stack/`. Last, it writes a restore receipt into the workspace (archive id and checksum, archive time and host, restore time, the operator as `user@host`, the key fingerprints, files restored and checkouts cloned) and a `backup-restore` row into the management audit; the Operations page shows it after the start. Before it can start, the Operations image rotates both local tokens, revokes every restored remote agent and operator principal, and writes a recovery checklist. An external recovery marker prevents the Operations Server from starting if fencing fails.
5. <span id="fresh-host-step-5"></span>Delete the temporary key and CA copies from the host again. Keep the installed CA in `STUDIO_HOST_CA_DIR`.
6. <span id="fresh-host-step-6"></span>Compare `restored-stack/.env` with the new `.env`: carry over the backup target settings and `backup-target/` credentials; keep the new installer code, which is not needed because the restored access state already has an owner.
7. <span id="fresh-host-step-7"></span>For a public installation, install the Docker firewall as in the [install steps](./studio-website.md#install). Point DNS at the host.
8. <span id="fresh-host-step-8"></span>Start with `docker compose up -d` (with `-f compose.yaml -f compose.runner-host.yaml` on a runner host). Confirm `docker compose ps operations-bootstrap operations-server operations-agent` shows a successful bootstrap and running services. The Operations panel lists every outstanding remote agent re-enrolment and revocation check. Operations commands answer `operations-recovery-pending` until all checks finish. Stop each remote host's old agent, issue a new scoped principal with a new id and token through [host access migration](./operator-agent.md#8-host-access-migration-sm-6), update its `OPERATIONS_TOKEN_FILE` and private tunnel, restart it, and confirm registration. The old principal must stay revoked. After verifying each item, run `bash operations-recovery-check.sh reenrol <agent-id>` and `bash operations-recovery-check.sh agent-revocation <agent-id>`. The re-enrolment command requires a fresh active principal and a registration after the fence time. Recheck host certificate revocations against the restored Studio CA and all operator revocations since the archive, then run `bash operations-recovery-check.sh host-certificate-revocations installation` and `bash operations-recovery-check.sh operator-revocations installation`. Only then resume operator commands and confirm a typed host inspection.
9. <span id="fresh-host-step-9"></span>If Quality Studio was enabled, `restore-backup.sh` creates and restores `/srv/agent-studio/quality/data` and `/srv/agent-studio/quality/registry` with UID 10001 and mode 0700. Make the recorded Quality Studio image available, restore the repository checkouts at `QUALITY_REPOSITORY_ROOT`, then start `docker compose --profile quality up -d`. Confirm the existing repository registrations, previous review records and Studio project mappings. Do not re-register repositories that already exist. A backup made before Quality sources were added has no such state; inspect its source list before restoring.
10. <span id="fresh-host-step-10"></span>Sign in with an existing account. All browser sessions from the archive have been ended, so every person signs in again with their existing second factor. The first Owner sign-in shows the archive id and creation time with a security review notice. Check that runners reconnect, that the Operations page shows a new good backup after the first schedule tick, and that it reaches the off-host target, before retiring the old host.
11. <span id="fresh-host-step-11"></span>Compare the archive creation time in that notice with the security changes made since then. In [Access](/#/workspace/settings/access), revoke or rotate **every** API or service account token and runner credential changed after the archive; reapply user disables, password resets, role reductions and other access changes. In [Secrets](/#/workspace/settings/secrets), rotate secrets changed after the archive and update their external copies. A token revoked after the backup can become valid again on the restored host until you revoke it again. Review the affected Access and Secrets records before retiring the old host.

For step 2, set `archive` to the exact `studio-backup-*.tar.gz.sbk` name from the owner handoff. Use a read-capable account at the target, not the write-only credentials mounted into the old Studio host. Download into an owner-only directory on the new host and check the sidecar before step 4:

```sh
umask 077
mkdir -p recovery-inputs && cd recovery-inputs
# SFTP: connect with your read-capable account, then run these commands in sftp:
# get /remote/path/$archive
# get /remote/path/$archive.sha256
# S3 alternative: aws s3 cp s3://bucket/prefix/$archive .
#                 aws s3 cp s3://bucket/prefix/$archive.sha256 .
# Mounted-directory alternative: cp /mounted/target/$archive{,.sha256} .
sha256sum --check "$archive.sha256"
```

Use the target address and path from the handoff, replacing the example remote location. A failed checksum ends the recovery attempt; fetch a complete pair again. For step 10, browse to the installation hostname configured in step 1, sign in with an existing Owner account and its second factor, then follow the security review in step 11.

If the archive does not open or a clone fails, the archive restore empties its targets again, puts the workspace repository from `setup.sh` back and stops. If offline Operations fencing fails after the archive restore, the restored files remain for repair and the recovery marker prevents Operations Server startup. Fix the cause before starting the stack.

Archives made before Operations state joined the source list cannot pass this recovery procedure: their old principals and revocation history are absent. Keep the old host or a separate escrow of all five Operations volumes until a new archive containing `operations/` verifies off-host. An interrupted restore leaves `$STUDIO_DATA_DIR/operations-recovery/required`; do not remove it to bypass fencing. Repair the restore or recover the Operations source from separately escrowed data, then rerun the offline `recover` command with the matching archive id.

Backups made before the CA fingerprint was recorded can restore issued certificates without `host-certificates/ca-fingerprint`. The Operations page warns and issuance stays paused. After verifying that the restored `ca.pub` matches the `TrustedUserCAKeys` entry on every enrolled host, record its fingerprint as the API account:

```sh
ssh-keygen -lf "$STUDIO_HOST_CA_DIR/ca.pub" -E sha256 | awk '{print $2}' | sudo -u '#10001' tee "$STUDIO_DATA_DIR/host-certificates/ca-fingerprint" > /dev/null
```

Refresh the Operations page and confirm the warning clears before issuing certificates.

### Offline tools

The API binary has offline backup commands that run without starting the host, for example in a one-shot API container:

```sh
dotnet OrchestratorApi.dll --studio-backup inspect --key backup.key --archive <archive>         # manifest, file count, credential counts, consistency
dotnet OrchestratorApi.dll --studio-backup decrypt --key backup.key --archive <archive> --output backup.tar.gz
dotnet OrchestratorApi.dll --studio-backup restore --key backup.key --archive <archive> --target workspace=<dir> ... [--restored-by <name>] [--no-clone]
dotnet OrchestratorApi.dll --studio-backup key-create <file> | key-id <file>
```

`decrypt` and `restore` take `--actor <name>` and `--audit-workspace <dir>`. A successful restore records into the restored `workspace` target, otherwise the record goes to `--audit-workspace` or to the configured `TaskRepository` when that exists. A failed restore never writes into one of its targets, which must stay empty for the next attempt; it then only prints that the run was not recorded.

A decrypted `tar.gz` holds credential material; delete it when done.

### Tested restore

`backend.Tests/StudioBackupTests.cs` restores a backup onto an empty fake host: a workspace with access state and an empty lane, a home with an owner-only SSH key and a package cache, a checkout with a remote, a Studio-only ref, unpushed local branches, task storage inside it, a worktree and an untracked file, a checkout without a remote, and task storage outside checkouts. It also restores Operations principals, tokens, SQLite history, revocations and agent spool into a disposable second host, and refuses an incomplete authority source. `operations-server.Tests/OperationsRecoveryTests.cs` continues that drill by fencing the restored remote and local credentials, retaining revocation records and spool, and requiring a fresh principal and completed checks before commands reopen. The new host's data directory is laid out as `setup.sh` leaves it, including the initialized workspace repository; a variant refuses that workspace once it holds another file, a second commit or an edited `.gitignore`, and another keeps it in place when the archive is missing, the backup key is wrong or a clone fails. It checks the restored files and modes, the cloned checkout with its branch and local refs, that the worktree, the untracked file and the cache stay out, the installed secret store key, and that a second restore, a wrong secret store key and a wrong backup key are refused. The same class covers the schedule, retention, consistency while JSON, journal and SQLite stores are written, the key material guard, the off-host copy with fake, directory, SFTP and S3 targets, and the stale warning.

## Decisions

AGT-3574 implemented these options:

- **Scheduler:** a hosted service inside the API runs the existing management commands, so the schedule, its state and its warnings live in the product and need no host timer, and the API can hold its own writes. The host-level timer stays available as an optional second copy.
- **Consistency:** a bounded hold of HTTP mutations during the read, the SQLite online backup API, per-file stable reads and journal prefixes, instead of pausing the container, which only the host can do.
- **Encryption:** a symmetric backup key file outside the data directory, escrowed by the owner, with AES-256-GCM chunks. A key the API can read lets the product verify every day by a real restore; a public-key recipient would have made the daily restore verification impossible on the host.
- **Targets:** SFTP through the OpenSSH client in the image, S3-compatible storage through a signed PUT without a new package, and a mounted directory. All need only write access.
- **Backup audit (AGT-3737):** backup operations write to the existing hash-chained control plane audit trail instead of a second, unread ledger, and the Owner reads them in the Access area next to operator activity. Retention below the configured count needs the Owner; a preview stays open to operators, because it deletes nothing.
- **Coverage:** the data home, host certificates, stack configuration and Caddy data join the workspace and task storage; checkouts still come back from their remotes; the secret store key, the backup key and the host CA key stay with the owner.
- **Operations authority (AGT-3763):** the five former named volumes move under one bind-backed Operations source in the encrypted archive. Recovery fences old bearers and requires post-fence agent registration and revocation checks before Operations commands reopen.

AGT-3734 (restore playthrough AGT-3711, finding F6) added:

- **Restore receipt in the workspace:** the offline restore writes `.audit/restore-receipts.jsonl` and a `backup-restore` row in `.audit/management.jsonl` of the restored workspace, not into the backup directory, which is not a backup source. The receipt therefore travels with every later backup.
- **Listing the target only where the host may read it:** a `directory` target is listed; SFTP and S3 targets keep write-only credentials, and the panel says that it cannot list them instead of widening the host's rights.
- **Verification scope stated, not widened:** the daily verification still restores with the key on the host and without cloning; the panel and the record say so, and the escrowed copies get a periodic owner check.

## Host-level backup with the systemd timer

The AGT-3365 scripts back the data up from the host with age encryption to an SSH (`rrsync -wo`) or mounted destination. They pause the API container during the read. Use them as an optional second, independently keyed copy; the scheduled backups above do not need them.

### What a host-level backup holds

| Data | In the archive | Comes back from |
|---|---|---|
| Workspace (`$STUDIO_DATA_DIR/workspace`): cards, `.metadata`, the workspace Git repository, `.security/access-state.json` (users, sessions, runner credentials) and the sealed secret store | Yes | The archive |
| Task storage under `$STUDIO_DATA_DIR/projects` outside checkouts, such as `.task-storage/<project>` | Yes | The archive |
| Registered task storage inside a project checkout | Yes | The archive |
| `refs/agent-studio/*` of each project checkout | Yes, as a Git bundle per checkout | The archive |
| Project checkouts (working tree, branches, history) | No; the archive records each checkout's `origin` URL and branch | The project remote |
| Checkouts without an `origin` remote | Yes, all refs as a Git bundle | The archive |
| Task worktrees | No | Their branches, through the checkout and the remote |
| Local-only branches and unpushed checkout commits | No | Accepted loss for this optional host-level backup; use the scheduled backup above to retain them |
| Operations Server state under `$STUDIO_DATA_DIR/operations/` | No | Use the scheduled installation archive above for complete recovery; this optional older script cannot restore Operations authority |
| Quality Studio `/srv/agent-studio/quality/data` and registry | No | This optional host-level archive does not contain them. Use the scheduled encrypted archive above for Quality Studio recovery. |
| Backend file logs under `/app/logs/backend` | No | Accepted loss |
| Secret store key (`STUDIO_SECRETS_KEY_FILE`, outside the data directory) | No; the manifest records only its fingerprint | Its separate copy, see below |
| `home` (CLI logins), `caddy-data`, `caddy-config`, `origin-pull`, `.env` | No | Sign the CLIs in again, Caddy issues certificates again, the origin-pull CA comes from its owner copy, `setup.sh` writes a new `.env` |

URL passwords and tokens are removed from recorded `origin` URLs. The archive is encrypted with [age](https://age-encryption.org) to one or more public keys whose private keys are not on the host. It still holds credential material once decrypted, so treat a decrypted copy as secret.

### Turn host-level backups on

1. Install `age` on the host (`apt install age`), and `rsync` with `openssh-client` for an SSH destination.
2. On a machine other than the Studio host, create the backup identity with `age-keygen -o studio-backup-identity.txt`. Store that file offline or in a password manager; it is the only way to read the backups. Put only its public line (`age-keygen -y studio-backup-identity.txt`, starting with `age1`) into `backup-recipients.txt` in the stack directory. One recipient per line; add a second operator's key for a second holder. `backup.sh` refuses a recipients file that contains a private key.
3. Keep a copy of the secret store key, described below.
4. Prepare a destination that this host can write to but not read, list or delete:
   - **SSH with rsync.** On the backup server, create an account and restrict the Studio host's key in its `~/.ssh/authorized_keys` to write-only rsync into one directory: `command="rrsync -wo /srv/studio-backups",restrict ssh-ed25519 AAAA... studio-backup`. `rrsync` ships with rsync 3.2.4 and later (on some distributions as the separate `rrsync` package). Create the key on the Studio host with `ssh-keygen -t ed25519 -N '' -f backup-ssh.key` in the stack directory. Verify the server's host key fingerprint out of band, then pin it with `ssh-keyscan -p <port> <host> > backup-known-hosts`. Set `STUDIO_BACKUP_DESTINATION=ssh://<user>@<host>[:<port>]`; a path after the host is relative to the `rrsync` directory.
   - **Mounted directory.** Mount a remote file system (NFS, SMB, sshfs) and give the Studio host an account that can create files in the backup directory but not read it, for example a directory of mode `0300` (or `1733` when it is shared) owned by that account, with server-side snapshots or object lock that the host cannot change. Set `STUDIO_BACKUP_DESTINATION=/mnt/studio-backups`.
5. Set the destination in `.env`. Optional settings: `STUDIO_BACKUP_RECIPIENTS` (recipients file, default `./backup-recipients.txt`), `STUDIO_BACKUP_SSH_KEY` (default `./backup-ssh.key`), `STUDIO_BACKUP_KNOWN_HOSTS` (default `./backup-known-hosts`), and `STUDIO_BACKUP_PAUSE_API` (default `true`).
6. Run `bash backup.sh` once and check that `studio-backup-<hostname>-<UTC time>.tar.gz.age` and its `.sha256` file arrived at the destination.
7. Install the schedule with `sudo bash install-backup-timer.sh`. The default runs daily at 03:15 with up to ten minutes of random delay; `--on-calendar '<spec>'` takes any systemd calendar expression, and `--remove` uninstalls the units. Check the last result with `bash backup.sh status`, the schedule with `systemctl list-timers agent-studio-backup.timer`, and the output with `journalctl -u agent-studio-backup.service`.

While `STUDIO_BACKUP_DESTINATION` is empty, the stack starts and runs normally. `setup.sh`, `backup.sh`, `backup.sh status` and every timer run report `Backups are off`, and the timer run ends successfully. Install the timer at setup anyway so the journal shows the off state until a destination is configured.

Retention lives at the destination, because the host has no right to delete there. Configure expiry or pruning on the backup server or storage, and alert there when no new archive arrived for more than a day.

#### How a host-level run works

`backup.sh` pauses the `api` container (`docker compose pause api`), so the files do not change while they are read and the archive is one consistent point in time. Requests wait during the pause; it lasts as long as reading, compressing and encrypting the data takes. Set `STUDIO_BACKUP_PAUSE_API=false` to skip the pause at the cost of a copy that can mix states from during the read. A one-shot container of the stack's own API image, running as UID 10001 without network, reads the data directories read-only through `backup-collect.sh` and writes a compressed tar stream into `age` on the host. The plaintext never touches the disk. The API is resumed before the upload. The archive and its checksum are uploaded under a temporary name and renamed once complete. Concurrent runs wait for each other.

The operator account needs Docker access, `age` and the stack's `.env`; the timer runs as root.

### Restore a host-level backup

Restore needs the archive, the backup identity, and the secret store key copy. It writes into a fresh stack from `setup.sh` that has not been started, on the same or a replacement host.

1. On the target host, extract the matching release's `deploy/compose/monolith-networked` directory and run `bash setup.sh [--cloudflare | --private] <version> <hostname> <data-directory>` as for a new installation. Do not start the stack. Use the version that made the backup or a newer one. Supply the internal OCI namespace and pinned release digests as described in [internal artifact delivery](./networked-deploy.md#internal-artifact-delivery).
2. Fetch the archive and its `.sha256` file from the backup destination with an account that may read it. Bring the backup identity and the secret store key copy to the host temporarily.
3. Make sure this account can clone each project remote: `restore.sh` clones the checkouts with this account's Git credentials (SSH agent, credential helper or `url.<base>.insteadOf` rules).
4. Run `bash restore.sh --identity <identity-file> --secret-key <key-copy> <archive>` in the stack directory. It checks the archive against its `.sha256`, reads the manifest, checks the key fingerprint, clones every checkout, and only then writes. It restores the workspace and task storage, places each clone at its recorded path, checks out its recorded branch, fetches the Studio refs from the bundle, and installs the key. It refuses a running stack and a stack whose workspace holds more than the repository from `setup.sh` (its single installer commit of `.gitignore`) or whose projects directory is not empty.
5. Delete the identity and key copy from the host again.
6. For a public installation, install the origin-pull CA and the Docker firewall as in the [install steps](./studio-website.md#install). Point DNS at the host.
7. Run `docker compose up -d` (with `-f compose.yaml -f compose.runner-host.yaml` on a runner host) and sign in with an existing account. All archived browser sessions have been ended; the installer code from the new `.env` is not needed because the restored access state already has an owner. The first Owner sign-in shows the host-level archive filename and creation time in the security review notice.
8. Use that archive time to re-check [Access](/#/workspace/settings/access) and [Secrets](/#/workspace/settings/secrets). Revoke or rotate every token, runner credential and secret changed since the backup, and reapply user disables, password resets and role reductions. A token revoked after the backup may be valid again until re-revoked. Sign the CLIs in again, check that runners reconnect, and set the backup destination and timer on the new host before retiring the old one.

If a clone fails, `restore.sh` stops before it writes anything; fix the access and run it again. If unpacking fails, it empties the workspace and projects directory, puts the workspace repository from `setup.sh` back, and stops; fix the cause and run it again.

### Host-level restore drill

`scripts/monolith-networked-backup-restore.test.sh` runs the whole cycle against throwaway stacks with their own Compose project names, subnet (`STUDIO_TEST_SUBNET_PREFIX`, default `172.30.184`) and loopback HTTPS port (`STUDIO_TEST_HTTPS_PORT`, default `18443`), so a website on the same host is not touched. It checks that a stack without a destination runs and reports backups as off. It then signs in, stores a sealed secret, adds two project checkouts from separate disposable remotes, a Studio-only ref, a worktree and task storage in both projects, and backs up to a write-only directory. It checks that the archive is encrypted and holds neither the secret store key nor checkout content. It restores into an empty stack after refusing a wrong identity and a wrong key, refuses a second restore, and finally signs in, rotates the sealed secret and compares both checkout identities and task stores. CI runs it in the onboarding smoke workflow. Run it locally with Docker, `age`, `age-keygen`, `git`, `curl`, `python3` and `openssl`; set `WEBSITE_REUSE_WEBSITE_IMAGES=1` to use already built images of the current `VERSION`. When `JOB_RESULTS_DIR` is set, also install Node, frontend npm dependencies and Playwright Chromium for the browser captures.

### Running-team cold-host evidence

`StudioColdHostRecoveryTests` makes two disposable project checkouts and cards in each lane, captures scheduled and manual off-host archives through `StudioBackupService`, and restores through `BackupRestore` into a fresh fixture. It compares card, checkout, user, token, runner, second-factor, secret and work-record identities. The coding and review attempts are written and reopened through the Task Server's durable `AttemptAuthorityService`; the test replays their original claim keys and checks that no successor attempt appears. The red and published batches are written and reopened through `BatchGateStore`; the test checks that a second publication is refused. Settlement and integration records are fixed fixture inputs. The `cold-host-recovery.json` result records archive IDs, record digests, recovery point and elapsed restore time. Live scheduler behavior requires an operator drill.

On a host with Docker, run `bash scripts/monolith-networked-backup-restore.test.sh` from the repository root. `--plan` prints its machine-readable check inventory without Docker. The drill uses two disposable Git remotes and two isolated Compose stacks. It checks the scheduled and manual backup paths, encrypted off-host archive, fresh-host restore, sign-in, secret use, both checkout identities and task storage. It also snapshots the restored attempt authority journal and batch store before startup, then compares those stores after startup for new claims, review attempts and duplicate subject publications. For a running-team run, set `STUDIO_RUNNING_TEAM_SEED_HOOK` to a shell script that seeds work through the disposable source stack's application API, and set `STUDIO_REQUIRE_RUNNING_WORK=1`. The hook receives the source data root, HTTPS URL and Owner cookie jar as arguments. This mode fails when coding, review, batch or publication records are absent, or active work neither resumes nor settles. With `JOB_RESULTS_DIR` set, the drill writes source and restored browser captures, `backup-restore-work-check.json` and `backup-restore-drill.txt`. The work check's `checked` counts show whether any running work was present. Read `cold-host-recovery.json` as fixture timing, not as a measured full container recovery time.

The owner-facing drill entry is `bash scripts/fresh-host-recovery-drill.sh --live` on a Docker host. It runs the same disposable networked rehearsal and reports the archive fetch, offline restore before stack start, and first sign-in. Without `--live`, it runs the local contract checks and the focused .NET restore fixture only.

### Assurance evidence for the Operations warden

The Owner enables the installation warden with a fresh step-up at
`POST /api/team-members/installation/duties/operations-warden/activate`.
Its Owner-only security and backup receipt reports the most recent recorded
upload, local archive verification, verified off-host copy and isolated drill
separately. The host receipt uses the same activation. The warden publishes
redacted handoffs through the existing operator notice stream.

Operations can publish a read-only evidence inventory at the path configured
in `Backup:AssuranceReceipts`. Set `schemaVersion` to 1 and provide a `proofs`
array. Each proof has a stable `id`, `backupId`, `kind` and UTC
`verifiedAtUtc`. Use `off-host-copy` with `offHostChecksumVerified: true`
after checking a retrieved archive against its checksum. Use `isolated-restore`
with `offHostChecksumVerified`, `isolated`, `dataRecovered` and
`keysRecovered` all true after verifying both data and escrowed key recovery
in an isolated environment. Publish the inventory atomically and keep it under
Operations control. Set `complete` to true only when it covers the verification
history relevant to the installation's age checks. With an unavailable or
incomplete inventory, absence of a current verified copy or drill is unknown.
Upload completion and scheduled local archive verification have separate fields.
The restore-drill goal uses a 30-day limit at the 09:00 Europe/Berlin cutoff.

### Host-level decisions

AGT-3365 implemented these options:

- **Scheduler:** a host systemd timer (`install-backup-timer.sh`) instead of a long-running backup container. The host already runs Docker and holds `.env`. Only the host can pause the API container without handing a container the Docker socket.
- **Reader:** a one-shot container of the stack's API image, which already has GNU tar, Git and Node, so the host needs no access to the UID 10001 data directories and no extra image.
- **Encryption:** age with public-key recipients. It streams, authenticates the ciphertext, and accepts several recipients, including SSH public keys.
- **Destinations:** SSH with `rrsync -wo`, or a mounted directory with write-only permissions. Both keep delete and read rights off the host. Object storage is reachable through a mounted gateway; a native S3 client is not part of the stack.
- **Projects:** checkouts come back from their remotes; only `refs/agent-studio/*` and task storage travel in the archive.
- **Secret store key:** a separate key file outside the workspace, mounted read-only, with a fingerprint check at restore.

### Hosted project repositories

The networked API stores its bare project repositories under
`<data>/workspace/.security/hosted-repositories/<workspaceId>/<projectId>.git`.
Set `STUDIO_HOSTED_GIT_BASE_URL` in the compose environment to override the
default `https://<STUDIO_DOMAIN>`. The API creates its signing key at
`workspace/.security/hosted-git.key` on first issuance with owner-only access.
An installation using a separate Task Server shares that key and its adjacent
revocation directory with the Task Server credential authority. For a direct
API deployment set `HostedGit:BaseUrl` and `HostedGit:KeyFile`. The
`HostedGit:MaxRequestBytes` setting defaults to 1 GiB per Git RPC.

The installation backup captures each bare repository as a Git mirror
including all refs, its configuration and executable receive hook. It also
captures the workspace-hosted signing key and revocation markers in the
encrypted archive. Restore verifies connectivity, the integration ref and
the receive hook before accepting the archive. Keep the configured base URL
consistent with the registered project URLs on installation restore.
