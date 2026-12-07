# Website onboarding copy template

> Publishing note: this is source copy for the marketing website. MKT/AOW owns
> website integration, layout, analytics, and final publication. Product
> engineering maintains the commands and product claims below. Keep the first
> entry pointed at the source-built one-box until a GitHub Release with
> published assets exists; see [Release downloads](#release-downloads).

## Install Agent Studio

Start with the source-built one-box on one machine. It needs Docker Engine with
Compose v2 (or Docker Desktop) that your user can reach without `sudo`, Git,
and about 8 GB of free disk. The commands are maintained in one place:
[Install from this checkout](./docker.md#install-from-this-checkout). The
[setup guide](./README.md#choose-your-path) names the recommended path for
every other situation (no Docker, extra execution hosts, contributing).

The stack starts the Task Server, Engine, the Studio backend and browser UI,
and coding, review, and integration hosts. The UI listens on loopback at
`http://127.0.0.1:4011` by default.

## Where the owner takes over in Studio

Once the stack is up, the owner continues in the browser with
[Your first task](./your-first-task.md):

1. [Sign in as the owner](./your-first-task.md#1-sign-in-as-the-owner) with
   the one-time owner code the stack generated.
2. [Work through the first-run checklist](./your-first-task.md#2-work-through-the-first-run-checklist):
   provider login on an execution host, GitHub access, first project, and
   execution hosts.
3. [Create the project](./your-first-task.md#3-create-the-project), then
   [queue the first task](./your-first-task.md#6-queue-the-first-task) and
   [review and Accept](./your-first-task.md#8-review-and-accept) it.

## Codes and tokens

- **One-time codes**: the owner code, the provider device sign-in code shown
  when you choose **Sign in** next to a host's Codex or Claude badge, and the
  single-use runner enrolment code inside a join file. Each is used once, then
  spent or expired. Do not paste any of them into a task, chat, or log; an
  expired or spent code needs a fresh one.
- **Long-lived credentials**: the principal bearer values the stack keeps in
  its secrets volume, the bound runner credential a host receives at
  enrolment, and a GitHub token or deploy key you configure for a host. They
  stay valid until rotated or revoked; see
  [Bootstrap and credentials](./docker.md#bootstrap-and-credentials) and the
  [GitHub App](./github-app.md) guide.

## Release downloads

Show this section only after a GitHub Release with the setup executables and
`SHA256SUMS` is published. Until then `releases/latest` returns 404 and the
source-built one-box above is the only entry.

Download `agent-studio-setup` for Linux x64 or `agent-studio-setup.exe` for
Windows x64 from the [latest release](https://github.com/agent-orc/agent-studio/releases/latest).
Download `SHA256SUMS` from the same release and verify the executable before
running it. The executable installs the same one-box stack from pinned images,
or native services; no .NET installation is required. See the
[install guide](./install.md) for platform requirements, offline bundles,
remote topologies, update, rollback, and removal, and
[Finish setup in Studio](./install.md#finish-setup-in-studio) for the owner
handover. An unsigned Windows build may show SmartScreen; verify the release
checksum before continuing.
