# Hosted application data (IP-D5 option A)

An app declares persistent data in its repository under
`docs/deployments/environments/<id>.json`. Only container environments accept
`data`. For example:

```json
{
  "data": {
    "database": {
      "secretRef": "secret://demo/stage/DATABASE_URL",
      "environmentVariable": "DATABASE_URL"
    },
    "volumes": [
      { "name": "uploads", "mountPath": "/app/uploads" }
    ]
  }
}
```

The JSON above is the `data` portion of a complete environment declaration.
The database is supplied by the operator. Since the owner chose IP-D5 option B
on 16 November 2026, the run zone can also provision a managed database; see
[managed databases](../managed-databases/README.md). Studio stores and displays only the
AGT-3222 secret reference, never the connection value. The reference must name
the same project and environment as the deploy job. Its secret name joins the
job's allowlist for workload resolution. This option does not provision or back
up the external database.

Volume names are stable identities within a project and environment. A release
snapshot and its deploy job carry the declarations, including on rollback.
An executor maps a declared volume to the same host directory on every release;
it must not put that directory inside a release image or remove it on a deploy.
The filesystem adapter uses `<volume-root>/<project>/<environment>/<volume>`.

Studio's Deploy > Operations view shows the database binding, declared volumes,
daily UTC backup schedule, backups, restore action and an audit trail. Schedule
state is stored beneath the configured `TaskRepository/hosted-volume-backups`.
The scheduler tries each enabled volume once per UTC day at or after its selected
hour and records failures as attempts. A co-located installation can set
`HostedData:LocalVolumeRoot` to enable the filesystem adapter; archives are
stored beneath `TaskRepository/hosted-volume-archives`. Restore verifies the
archive SHA-256 and extracts to a staging directory before replacing the live
directory. Each volume retains its 14 newest backup records and archives.
Archive pruning is retried on the next backup if storage cleanup fails. A
durable `cleanupPending` schedule field blocks new archives until that retry
succeeds; the previous failure remains in `lastError`. At most one archive can
remain beyond the 14 retained records while cleanup is pending. Cleanup
attempts appear in the audit trail as `backup-cleanup` entries. A backup has a
10-minute limit; scheduled backups use at most four concurrent
operations so a stalled volume does not hold up another project's backup.
Backup and restore operations serialize per volume. A restore in progress does
not hold the Studio state lock, so schedules, audit reads, and operations on
other volumes can continue while the host restores data.
The app must be quiescent for a consistent backup and restore.

## Runtime identity for edge apps

Set `"runtimeIdentity": true` in the edge container's environment declaration
and deploy a release that already supports runtime secret resolution. When
omitted or false, deploy-time delivery remains the default. The opt-in
reserves `IDENTITY_TOKEN_FILE`. The app opens the file at the path in that
variable whenever it needs a fresh JWT-SVID. Reopen the path after renewal
because an open file descriptor continues to refer to the old token.

To read a value, send HTTPS `POST /api/workload-identity/app/secrets/resolve`
to Studio with `Authorization: Bearer <JWT-SVID>` and the JSON body
`{"name":"DATABASE_URL"}`. Studio returns `200` with `{"value":"..."}`
only when the app's deployed environment declares that name and has an
approved binding for it. Studio selects the exact bound reference, including
any pinned version. Production requires the usual binding approval. A name
from another app's environment returns `403 reference-not-bound`, and an
invalid, expired or no longer deployed identity returns `401 app-identity-denied`.
The response carries `Cache-Control: no-store`. Keep values in app memory
and exclude requests, bearer headers and return values from app logs.

For a run-zone managed PostgreSQL database, the host still provisions the
database with its generated password. The opted-in app uses
`<database-variable>_HOST` as its hostname, TCP port 5432, the role `app`,
the declared database name, and the bound `MANAGED_DB_<NAME>_PASSWORD`
resolved at runtime. Uppercase the database name for the secret name.
An external self-managed database can continue to use a bound connection
string or password.

### Cloud database IAM

Set the app's federation audience in [networked setup](../setup/networked-deploy.md#enable-runtime-identity-for-an-edge-app).
At the cloud provider, trust Studio's issuer and public keys for that
audience and the exact subject `spiffe://<td>/app/<project-id>/<environment>/app`.
Grant the federated principal access to the intended database and role.
Read the same token file used for Studio secret resolution and use it as
the subject token in the provider's OIDC exchange. Use the resulting
cloud credential with the provider's database authentication flow.

- **Amazon RDS** uses `AssumeRoleWithWebIdentity` with a role trust rule on
  the exact subject and audience. Give that role `rds-db:connect` for the
  intended database user. Generate an RDS IAM authentication token with the
  temporary role credentials and use it to open the TLS DB connection.
- **Google Cloud SQL** uses a workload identity pool provider with an
  attribute condition on the app's subject. Configure its exact allowed
  audience and grant the mapped principal access to impersonate the
  Cloud SQL service account. Use the Cloud SQL connector with IAM
  authentication and the required Cloud SQL login and client permissions.
- **Azure Database for PostgreSQL** uses an Entra federated identity
  credential with the exact issuer, subject and configured audience.
  Exchange the JWT for the database-scoped Entra access token, map the
  principal to a PostgreSQL role and present the access token on connect.

Request cloud credentials lasting at most one hour and keep the provider's
shorter limit where applicable. Renew provider credentials before they expire
and reopen the JWT-SVID file for each exchange. Already issued identities can
be verified from published keys during a Studio outage. Resolving a new secret
from Studio requires Studio to be reachable.

## Studio HTTP contract

All routes are under
`/api/projects/{projectName}/environments/{environmentId}/volumes`.
`projectName`, `environmentId`, and `volume` identify repository declarations;
clients URL-encode each segment. The response uses camel-case JSON. The
database field contains the reference and variable name only, never the secret
value.

| Method and suffix | Request | Successful response |
|---|---|---|
| `GET` at the base path | None | `200` with `database` (object or `null`), `volumes` (`name`, `mountPath`), `schedules`, `audit`, and `adapterReady`. `404` if the environment declaration is absent. |
| `PUT /{volume}/schedule` | `{ "hourUtc": 0..23 }` for a daily UTC hour, or `{ "hourUtc": null }` to disable | `200` with the updated schedule. |
| `POST /{volume}/backups` | Empty JSON object | `200` with `id`, `volume` (`project`, `environment`, `volume`), `createdAt`, `sha256`, and `bytes`. |
| `POST /{volume}/backups/{backupId}/restore` | Empty JSON object | `200` with no body after the staged volume replaces the live directory. |

A schedule has `project`, `environment`, `volume`, `hourUtc`, `lastAttemptAt`,
`lastError`, `cleanupPending`, and `backups` (the backup response shape above). An audit entry has
`id`, `at`, `actor`, `action`, `environment`, `volume`, `backupId`, and `outcome`.
The GET response selects schedules for the requested environment and its last
100 audit entries; the per-project store retains the last 500 entries. Restore
records a `started` entry before changing bytes, then `succeeded`, `failed`,
or `cancelled` when the result is known. Schedule changes, manual backups, and
missing backup IDs are also audited.

Mutations require a signed-in Studio session, its `X-CSRF-Token`, and a project
Owner or Maintainer; otherwise they return `403` with `{ "error": "..." }`.
An undeclared volume or an hour outside 0 to 23
returns `400`. Restore returns `404` if the backup ID is not registered for
that volume or its archive is absent, `409` if archive validation fails, and
`503` when the host adapter is unbound. Backup also returns `503` for an
unbound adapter. Other host or storage failures return `500`. The public demo
execution profile denies all three mutations. Read requests remain available so Studio can show the
declarations and `adapterReady` state.

Restore checks the archive checksum and paths before changing the live volume.
Once the staged directory replaces it, the API reports success even if removal
of the old directory fails; the host logs that cleanup failure and keeps its
recovery marker. Another restore of that volume waits for the old directory to
be removed, including after an adapter restart. If the final audit write fails after
the replacement, the API still reports success and logs the audit error. The
earlier `started` entry remains as evidence of the attempt.
Before moving the live directory aside, the host writes a durable
`<volume>.restore-pending` marker that identifies its previous directory. On
adapter restart, a missing live directory is recovered from that previous
directory. If the staged replacement is already live, recovery keeps it and
retries removal of the previous directory. The marker stays until cleanup
succeeds. An invalid marker or a missing live and
previous directory stops adapter startup for operator repair.
On Linux, backup reads traverse pinned directory descriptors and open each
entry without following symbolic links. A path changed to a link during backup
fails the backup and removes its temporary archive.

AGT-3229 was not on `origin/develop` when this work started. A control-plane
adapter implementing `IHostedVolumeBackupEngine` must call its run-zone host
agent for remote volumes. The host agent must mount `DeployJob.Data.Volumes`
at their declared paths and resolve
`DeployJob.Data.Database.SecretRef` through AGT-3222 using the claimed deploy
lease, then inject only its value as the declared environment variable. Until
that adapter is connected, Studio reports the host adapter as unavailable and
does not claim that a schedule produces a backup.
