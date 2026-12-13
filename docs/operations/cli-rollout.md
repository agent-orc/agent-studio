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
