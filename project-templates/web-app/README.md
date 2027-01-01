# Web app

A Node.js 22 starter with a plain HTML, CSS and JavaScript frontend and
PostgreSQL-backed registration, sign-in and sessions. Runtime dependencies are
`pg` and `argon2`.

## Start developing

Run from the repository root:

```sh
npm ci
npm test
npm run build
```

The tests start a disposable real PostgreSQL server and exercise the app over
HTTP, including an actual custom-format dump and restore. The test-only
PostgreSQL distribution supports Node.js 22 on Linux (glibc), macOS and Windows
x64. Tests on Unix run as an unprivileged user.

For a disposable container deployment with PostgreSQL and mounted secrets,
run `sh scripts/container-smoke.sh`. The script starts an isolated Compose
project, waits for `/readyz` and removes the containers, data and temporary
credentials on exit.

To run the application against an existing development database, place its
PostgreSQL connection URL in a private local file and set `DATABASE_URL_FILE`
to its absolute path. The database user needs permission to create tables.
Then run `npm start` and open http://localhost:3000. Browsers treat localhost as
a secure context for the session cookie and PWA. Use HTTPS on deployed hosts.
The server starts only after applying all migrations.

## Extend the app

- The public shell and browser code live in `public/`. Add public offline
  files to the map in `pwa.mjs`. Its worker caches only these paths, which
  must contain no private user data. Authenticated API requests use the network.
- Add routes to `server.mjs`, checking `auth.currentUser(request)` before serving
  private data. Mutating browser requests must pass the same-origin check.
  `POST /register` and `POST /login` take JSON with `username` and `password`;
  `GET /session` returns the current username or a null user; `POST /logout`
  invalidates the session. Registration is open by default. Usernames are
  case-insensitive ASCII letters, digits, dots, underscores or hyphens, 3 to
  64 characters. Passwords must contain 8 to 128 characters.
- Passwords are hashed with Argon2id. Sessions expire after seven days and
  only the hash of the random session token is stored. The host-only cookie
  is Secure, HttpOnly and SameSite=Lax.
- The database throttles sign-in and registration in fifteen-minute windows,
  across restarts, app instances and app revisions (`limits` in `auth.mjs`):
  - five failed sign-ins per username, known or unknown, then `POST /login`
    answers 429 for that username, even with the correct password;
  - 100 failed sign-ins per network address, so people behind one shared
    address (a class, an office) can all sign in;
  - 30 registrations per network address.

  Successful sign-ins do not count. Each sign-in is counted before the
  password check and taken back after a success, so parallel guesses cannot
  get past the limit. A refused request does not count. A 429 answer carries
  `retry-after` with the seconds until the window ends. Behind the Studio
  run-target edge, set `TRUST_EDGE_PROXY=true` so the address is the
  verified client address.
- Add a new `migrations/NNNN_name.sql` file for each schema change, with a
  unique ascending four-digit number. Do not edit an applied migration.
  Startup applies pending migrations and records their names in
  `schema_migrations` in one transaction. Keep migrations compatible with
  the preceding app revision during the run-target health check and rollout.
- Update the version in `package.json` and `package-lock.json` for each
  release (for example `npm version patch --no-git-tag-version`). Each hostname
  has its own manifest ID, scope and start URL. The manifest displays the
  package version, and the worker cache includes a hash of the public
  assets, so changed assets get a new cache even during development.
- `/healthz` reports process liveness. `/readyz` also requires a database
  connection and the migrations of the running release.

## Deploy and operate

See [deployments](docs/deployments/README.md) for run-target configuration
and the managed backup restore check. The app does not require secrets in
its environment variables; Studio mounts the database URL as a file.
