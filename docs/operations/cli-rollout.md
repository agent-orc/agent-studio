# Roll out CLI versions across execution hosts

The Task Server release targets Codex **0.177.4** and Claude Code **2.1.332**.
The operator owns the rollout. The GPT-6.1 and GPT-6.2 Codex model floor
remains 0.166.0, the earliest verified release for those models. GPT-6.3 Astra
needs Codex 0.177.1 or later; hosts below that floor advertise it as
unavailable.

## Stage and drain

1. Stage a reviewed release and build the candidate images. Inventory runner-01
   Coding and Review, KORI `kori-review`, `kori-review-2`, `kori-review-3`, the
   API container, and other runner or work images in use. For each capture
   versions, launcher paths, and image digests as applicable.
2. Run the [verification steps](#verify-and-resume) on staging before production
   promotion. Repeat the detached Codex wait measurement when the Codex version
   changes. [CLI domain map](../system/domains/cli.md#waiting-for-commands-in-detached-codex-coding-runs)
3. Deploy Task Server before Engine and execution hosts. Use the
   [deploy drain procedure](deploy-drain-procedure.md) and let pending pushes
   and active batch publications finish. Drain each container identity with
   `studio-op host drain <client-id>` and wait for its running attempts to
   finish before replacing the container.

## Update existing Linux hosts

For a previous release, the operator installs the current helper and exact
sudoers policy from a reviewed, root-owned release directory:

```bash
bash scripts/upgrade-agent-runner-deploy.sh --apply
sudo -l -U agent
```

The bootstrap validates the policy with `visudo`, backs up replaced files in
`/var/backups/agent-runner-deploy/`, and shares the promotion lock. It leaves
services running. The networked deploy packages the helper and policy in its
`agent_host` archive. Review and extract it into the root-owned release
directory before bootstrapping the policy.

Use **Update CLIs** on the physical host row. The host-owned action closes
Coding and Review admission, waits for active slots to finish, stages the
packages, and probes versions, authentication, and models as the runtime user.
After those checks, it switches the launchers and restarts the services. The
operator can use the exact helper command as the documented [root SSH
fallback](remote-hosts.md#cli-versions-and-updates) after draining both
roles and verifying zero active slots:

```bash
sudo /usr/local/sbin/agent-runner-deploy update-clis 0.177.4 2.1.332
```

The helper adopts existing symlinks in `/usr/bin` and `/usr/local/bin`,
including the historical `/opt/agent-cli/releases/codex-0.166.0/` launcher.
It refuses regular wrapper files. If a running Review daemon lacks the
restart guard, upgrade the runner after the drain, then retry the CLI update.
Keep the guard in effect throughout the rollout.

## Replace images

The [networked deploy](setup/networked-deploy.md) generates the KORI review
Dockerfile. It installs both pinned packages on the digest-pinned base and
checks their exact version output. The generated recipe participates in the
plan digest. Replace each drained review identity with the returned immutable
image digest, preserving its mounts, secrets, and identity.

Rebuild the API and distributed runner images from their Dockerfiles. Publish
the work image and promote its digest through the work-container image manifest.
Existing per-attempt containers keep their original digest until they finish.

## Antigravity release pin

The [agy release pin](../../deploy/agy/agy-release.json) records Google's
`version` and `buildId`, plus the versioned tarball `url` and hex `sha512` and `sha256`
under `linux_amd64` (glibc) and `linux_amd64_musl` (musl). The image and
Linux host rollout steps use this file to select the same release.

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

On a Docker-capable host, run the probe against the final `FROM` images in
`runner/Dockerfile` and `deploy/work-container/Dockerfile` and the KORI
`reviewBaseImage` from the active networked deployment manifest:

```bash
scripts/agy-linux-probe.sh "$(awk '$1 == "FROM" { base = $2 } END { print base }' runner/Dockerfile)"
scripts/agy-linux-probe.sh "$(awk '$1 == "FROM" { base = $2 } END { print base }' deploy/work-container/Dockerfile)"
scripts/agy-linux-probe.sh "$review_base_image"
```

Set `review_base_image` to the digest-pinned KORI reference before the
third command. The probe detects the image's libc, verifies the matching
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

Expect `codex-cli 0.177.4` and `2.1.332 (Claude Code)`. Record version,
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
that identity's credentials. Check that each requested model actually accepts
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
