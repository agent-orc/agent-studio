# Run-target deployment

The schema 2 declaration in `../../.agent-studio/project.yml` builds the
`service` Docker image and declares one small managed PostgreSQL 17 database
named `app` per environment. Studio provisions it before starting the app,
mounts a connection string as `DATABASE_URL_FILE`, and performs scheduled
custom-format backups. The database has no published port.

Before deploying, choose a unique run name and configure its approved domain
suffix in Studio's project run-target settings. The examples use
`omgai.dev` with run name `web-app`: Stage is `web-app.omgai.dev` and
release 1 is `web-app-v1.omgai.dev`. Use `<run>.<domain>` for Stage and
`<run>-v<n>.<domain>` for each numbered release. Update the host ID and
health URLs in `.agent-studio/project.yml` and the matching address, domain, host ID and
health URL in `docs/deployments/environments/stage.json` and
`production.json` before deploying a new release. The sample targets
`runner-01` through the Cloudflare edge with a proxied `*.omgai.dev` DNS
record configured by the operator. The run target needs the
updated edge that overwrites `X-Studio-Client-IP` with Caddy's resolved
client IP, with the Cloudflare trusted proxy list configured. The app opts
into this trusted header via `TRUST_EDGE_PROXY=true`. Keep that variable
disabled for direct access or older proxies.

Under the configured `omgai.dev` suffix, the app and Studio are sibling hosts
on the same site. The app uses a host-only `__Host-session` cookie and
checks the exact request origin for browser mutations. Studio uses the
host-only `__Host-agentstudio-session` and `__Host-agentstudio-csrf` cookies
and requires the double-submit CSRF token and Origin for browser mutations.
Keep cookies host-only and Studio CORS and CSP origin permissions exact.

Publish the image through Studio and deploy Stage. The edge checks
`/readyz` at container port 3000 before switching traffic. Production
requires the configured lifecycle approval. Studio generates the run-target
compose files, so the local `deploy/compose.yml` is only used for container
smoke tests. Visit the environment's HTTPS hostname, register an account,
sign in and install the app from a browser supporting PWAs.

## Backup restore check

Studio stores completed managed backups as
`YYYYMMDDTHHMMSSZ-scheduled.dump`, `-manual.dump` or `-pre-restore.dump` in
the database's backup directory on the run host. Use Studio's Test restore
for an operator-visible archive verification. For a row-count comparison,
run this template's check on a trusted maintenance machine or temporary
maintenance container with access to the database's private network and
a read-only copy of that database's backup directory.

1. Pause application writes (including sign-ins) and request a fresh backup
   in Studio. Wait for the completed backup.
2. Install Node.js 22 and PostgreSQL client tools of the same or later major
   version than the backup. From a checkout run `npm ci --omit=dev`. Point
   `DATABASE_URL_FILE` at the mounted connection file for the source database.
   The database role must be allowed to create and drop scratch databases.
3. Run from the repository root:

   ```sh
   node scripts/restore-check.mjs /path/to/managed/backups
   ```

   The script selects the latest completed archive by its timestamp,
   restores it with `pg_restore --exit-on-error` into a uniquely named
   scratch database on the same server, and prints live and restored row
   counts for every user table, including tables in additional schemas.
   It drops that scratch database in a finally block, even if restore or
   comparison fails. It exits 0 when all table counts agree, and 1 on a
   mismatch or failure. A difference is expected when the live database
   changes after a backup. This check compares counts, so it cannot detect
   changes that preserve row counts. Allow space for the temporary copy.
   If a forced process termination interrupts cleanup, remove only the
   abandoned database named `restore_check_<random hex>` after verifying
   that no check is running.
4. Resume application writes after the check completes. Follow Studio's
   managed database restore runbook for recovery of the live database.
