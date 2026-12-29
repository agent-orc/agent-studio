# Roll out CLI versions across execution hosts

The Task Server release targets Codex **0.177.4** and Claude Code **2.1.354**.
The operator owns the rollout. The GPT-6.1 and GPT-6.2 Codex model floor
remains 0.166.0, the earliest verified release for those models. GPT-6.3 Astra
needs Codex 0.177.1 or later; hosts below that floor advertise it as
unavailable. Claude Opus 5.6 and Sonnet 5.6, the Claude defaults since
21 December 2026, need Claude Code 2.1.354 or later. A host below that floor
advertises both as unavailable and runs a default or preference route on Opus
5.5 or Sonnet 5.5 at the same effort level until it is updated; a hard pin on
a 5.6 model waits for an updated host.

Claude Code 2.1.333 to 2.1.354 changes nothing Studio passes or parses in a
way that needs adaptation. Studio passes `--tools ""` as one value (2.1.333
stops on some lists given as several values), sets the effort explicitly
(2.1.354 no longer carries `/effort` over from 5.5), renews logins with
`claude setup-token`, and treats the 2.1.333 stream-json `keep_alive` line as
known vocabulary. The Linux sandbox change of 2.1.346 does not apply because
Studio does not enable the Claude Code sandbox.

## Codex credential prerequisite

Codex 0.170.0 or later requires a runner with the AGT-5688 symbolic-link
binding before the CLI upgrade. The release target is 0.177.4. The newer CLI
replaces the credential atomically and refuses a file with multiple hard
links. The case is not limited to a CLI upgrade: the helper
`packages/app-server-daemon` in the sign-in home updates itself independently
of the pinned CLI version and contains the same refusal. On 29 December 2026 it
ran as 0.180.0 on hosts with CLI 0.166.0. Deploy the runner first on each host,
also when no CLI upgrade is planned. Keep sign-ins local to that host.

The coding and review runner gives an entry with a hard-linked `auth.json` a
file of its own at startup and before a process takes a place. It does so only
while all places of the entry are free, and otherwise tries again at the next
start of a process. The log line names the entry and the number of links:
`Codex sign-in 1: auth.json now has a file of its own, hard links before 135, after 1.`
Homes of finished cards keep the old file as a stale copy. The runner never
reads it back and links such a home to the entry again when a run uses it.

Drain every worker using the sign-in and stop probes. As the runner service
user with the service environment, run the updated runner with
`--rebind-provider-auth codex --drained` to replace legacy bindings in managed
homes. Verify that every pool entry’s `auth.json` has a hard-link count of
one, including entries with old task homes. If not, restart the runner while
the entry is idle and check its log. Check that the runner can create
symbolic links across its sign-in and clean-context directories. Complete this
check before updating the CLI or resuming workers. The operator updates the CLI
after runner rollout. A Studio server that receives an older capability report
counts one place per valid sign-in.

## Stage and drain

1. Stage a reviewed release and build the candidate images. Inventory runner-01
   Coding and Review, KORI `kori-review`, `kori-review-2`, `kori-review-3`, the
   API container, and other runner or work images in use. For each capture
   versions, launcher paths, and image digests as applicable. Include
   Antigravity CLI (agy) on the distributed runner, work and KORI review images.
2. Run the [verification steps](#verify-and-resume) on staging before production
   promotion. Repeat the detached Codex wait measurement when the Codex version
   changes. [CLI domain map](../system/domains/cli.md#waiting-for-commands-in-detached-codex-coding-runs)
3. Deploy Task Server before Engine and execution hosts. Use the
   [deploy drain procedure](deploy-drain-procedure.md) and let pending pushes
   and active batch publications finish. Drain each container identity with
   `studio-op host drain <client-id>` and wait for its running attempts to
   finish before replacing the container.

## Update existing Linux hosts

For a previous release, the operator installs the current helper, exact
sudoers policy, the [agy release pin](../../deploy/agy/agy-release.json), and
Coding and Review systemd drop-ins from a reviewed, root-owned release
directory:

```bash
bash scripts/upgrade-agent-runner-deploy.sh --apply
sudo -l -U agent
```

The bootstrap validates the policy with `visudo`, backs up replaced files in
`/var/backups/agent-runner-deploy/`, and shares the promotion lock. The
networked deploy includes these assets in its `agent_host` archive. Review
and extract it into the root-owned release directory before bootstrapping.
On a Linux x86-64 host, onboarding runs the helper's root-only
`--install-agy <runtime-user>` operation with the user that will run the
service. The operation reads the installed pin, probes the staged binary as
that user, and switches the agy launcher before onboarding activates the unit.
Onboarding writes `AGY_CLI_DISABLE_AUTO_UPDATE=true` into the runner unit.
Existing hosts take the same setting from the drop-ins when the agy update
reloads systemd and restarts Coding and Review.

Use **Update CLIs** on the physical host row after the runner has been
updated to report native agy inventory. A reported agy version below
`TaskServer:AgyCliTargetVersion` appears as **Update due**. The update request
records the optional `agyTargetVersion` for hosts that advertise
`toolchain:agy`. The runner reads that saved target, passes it to the helper,
and checks the requested versions after restart before reporting success.
Existing requests and hosts without this inventory continue to use the
two-package update.

The action closes Coding and Review admission, waits for active slots to
finish, and stages the packages. Codex and Claude keep their version,
authentication, and model probes. agy uses `--version` as the runtime user.
After the checks, the helper switches the launchers and restarts the services.
For the [root SSH fallback](remote-hosts.md#cli-versions-and-updates), drain
both roles and verify zero active slots before running:

```bash
sudo /usr/local/sbin/agent-runner-deploy update-clis 0.177.4 2.1.354 agy=1.5.30
```

The optional third argument must use `agy=<version>` and match the installed
pin. The helper verifies the tarball's SHA-512 before extraction, stages it
under `/opt/agent-cli/releases/agy-<version>/`, and points
`/usr/local/bin/agy` at that release after the version probe. Omit the
argument to leave agy untouched. The helper adopts existing symlinks in
`/usr/bin` and `/usr/local/bin`, including the historical Codex emergency
launcher. It refuses regular wrapper files and restores the previous
launcher links if activation fails. If a running Review daemon lacks the
restart guard, upgrade the runner after the drain, then retry the CLI update.

## Replace images

The [networked deploy](setup/networked-deploy.md) generates the KORI review
Dockerfile. It installs the pinned Codex and Claude packages and the
checksum-verified agy tarball on the digest-pinned base, then checks their
exact version output. The generated recipe participates in the plan digest.
Replace each drained review identity with the returned immutable image digest,
preserving its mounts, secrets, and identity.

Rebuild the API and distributed runner images from their Dockerfiles. Publish
the work image and promote its digest through the work-container image manifest.
Existing per-attempt containers keep their original digest until they finish.

## Antigravity release pin

The [agy release pin](../../deploy/agy/agy-release.json) records Google's
`version` and `buildId`, plus the versioned tarball `url` and hex `sha512` and `sha256`
under `linux_amd64` (glibc) and `linux_amd64_musl` (musl). The runner, work and
KORI review image builds select the archive for the base image's libc, verify
its SHA-512 before extraction, and check `agy --version` against the pin.
The optional `AGY_CLI_VERSION` build argument must match the pin when set.
All three images set `AGY_CLI_DISABLE_AUTO_UPDATE=true`.

Run these commands from the repository root on Linux with Bash, curl, jq,
and SHA-512 and SHA-256 utilities:

```bash
scripts/agy-release-pin.sh --resolve
scripts/agy-release-pin.sh --verify
```

`--resolve` refreshes the pin from Google's two Linux x64 manifests. It
replaces the file after both manifests describe the same release and build,
at version 1.5.30 or later, and both downloads match Google's SHA-512 values.
It computes SHA-256 from the verified archives. `--verify` downloads both
pinned archives, checks SHA-512 and any recorded SHA-256, and exits nonzero
on download or checksum failure. To check a candidate pin, pass its path as
the optional argument to `--verify`.

For a direct probe on an x64 Linux host, run:

```bash
scripts/agy-linux-probe.sh --host
```

The host probe detects the host's libc, verifies the matching archive, and
runs agy from a temporary directory with an empty home and a cleared
environment. It uses the host network. Leave the sign-in prompt unattended
so agy can reach its own timeout. The report omits the generated sign-in URL.

On a Docker-capable host, tag the candidate runner and work images and set
`review_image` to the immutable KORI candidate reference returned by
`review_build`. Run the probe against each built image:

```bash
(
    set -e
    : "${review_image:?Set the KORI candidate image reference}"
    docker build -f runner/Dockerfile -t agy-runner:candidate .
    docker build -f deploy/work-container/Dockerfile -t agy-work:candidate .
    for image in agy-runner:candidate agy-work:candidate "$review_image"; do
        docker run --rm --network none --entrypoint /bin/sh "$image" \
            -ec 'test "$AGY_CLI_DISABLE_AUTO_UPDATE" = true && agy --version'
        scripts/agy-linux-probe.sh "$image"
    done
)
```

Compare each installed binary's version with the release pin. The probe
detects the image's libc, verifies the matching
archive on the host, then streams it into a disposable Linux x64 container.
It runs agy with an empty home, loopback-only networking, and
`AGY_CLI_DISABLE_AUTO_UPDATE=true`. The output records the observed version,
the required print-mode flags, the exit code and stderr of an unauthenticated
`agy -p ok`, and the updater lock state. A version mismatch, missing flag,
unexpected authentication result, updater lock, or binary change makes the
probe exit nonzero.

## Verify and resume

Run these version-only checks as the runtime user on each execution identity,
including a representative attempt from the candidate work image:

```bash
codex --version
claude --version
```

Expect `codex-cli 0.177.4` and `2.1.354 (Claude Code)`. Record version,
resolved path, image digest where applicable, and identity. Check
authentication and catalog visibility as the same runtime user.

```bash
codex login status
claude auth status
codex debug models
```

Use the operator-authorized live smoke on the normal runner and review paths.
For Codex, check the GPT-6.1 Sol, GPT-6.1 Terra, GPT-6.2 Sol and GPT-6.2 Astra
models used by that identity. For Claude, run the configured Claude model with
that identity's credentials, including `claude-opus-5-6` and
`claude-sonnet-5-6` on 2.1.354. Check that each requested model actually accepts
the request and returns the expected marker. A catalog entry by itself proves
visibility. The live call proves account access.

Check fresh CLI and model capability advertisements for every role in
Execution Hosts. On a shared host the oldest reported version controls drift
until all identities catch up. The Task Server emits a deduplicated
`host.cli-drift.alarm` after more than one hour below target. A fresh report at
the target clears the warning, and a new target starts a new clock. A missing
or unreadable version needs its own check.

Resume each manually drained identity with `studio-op host resume <client-id>`
after verification. Record the old and new versions and image digests in the
operator log before promoting the candidate to production.

## Roll back

The helper restores the previous launchers if a service restart fails. For a
later rollback, drain both roles and run the root-only rollback script reported
by the helper:

```bash
bash /opt/agent-cli/rollback-<timestamp>-<pid>.sh
systemctl restart agent-runner.service
/usr/local/sbin/agent-runner-deploy restart-review
```

The script restores the exact previous launcher and `current` links. Keep
previous release prefixes. For containers, restore the recorded image digest and
recreate the drained roles. Repeat the version, authentication, and model
checks for the restored release before resuming claims. To roll back the helper
and sudoers policy, restore the backed-up files from
`/var/backups/agent-runner-deploy/` and validate with `visudo -c`. Keep the
service account's permissions bounded to the restored release.
