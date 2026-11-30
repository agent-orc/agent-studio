import type { VisibleCliTaskRequest } from '../../visible-cli-task';
import { isLocalUrl } from '../../task-server/runtime';
import type { RemoteHost } from './remote-host.model';

export type RunnerSetupConnectionMode = 'central' | 'lan' | 'tunnel';

export interface RunnerSetupConfig {
  sshTarget: string;
  taskServerUrl: string;
  connectionMode: RunnerSetupConnectionMode | '';
  clientId: string;
  gitRemote: string;
  gitPushRemote: string;
  requestedProjects?: string;
}

/** Validate the operator-owned values before a provisioning task can be queued. */
export function runnerSetupIssues(config: RunnerSetupConfig): string[] {
  const issues: string[] = [];
  if (!config.sshTarget.trim()) issues.push('SSH target is required.');
  if (!config.taskServerUrl.trim()) {
    issues.push('Task Server URL is required.');
  } else if (!isHttpUrl(config.taskServerUrl)) {
    issues.push('Task Server URL must be an absolute HTTP or HTTPS URL.');
  }
  if (config.connectionMode && config.connectionMode !== 'tunnel' && isHttpUrl(config.taskServerUrl)
      && new URL(config.taskServerUrl).protocol !== 'https:') {
    issues.push('A central or LAN Task Server URL must use HTTPS.');
  }
  const projects = projectIds(config);
  if (projects.length > 64 || projects.some(project => !/^[a-z0-9][a-z0-9._-]{0,79}$/i.test(project))) {
    issues.push('Enter up to 64 explicit project IDs separated by commas or spaces.');
  }
  if (!config.connectionMode) issues.push('Choose how the remote host reaches the Task Server.');
  if (!config.clientId.trim()) issues.push('Client identity is required.');
  if (!config.gitRemote.trim()) issues.push('Git remote URL is required.');
  if (!config.gitPushRemote.trim()) issues.push('Git push URL is required.');
  if (config.taskServerUrl.trim() && isLocalUrl(config.taskServerUrl) && config.connectionMode !== 'tunnel') {
    issues.push('A remote host cannot reach this loopback URL. Choose Tunnel or enter a central or LAN URL.');
  }
  return issues;
}

/** Build the durable CLI task that owns progress, operator input, and history. */
export function buildRunnerSetupRequest(host: RemoteHost, config: RunnerSetupConfig): VisibleCliTaskRequest {
  const sshTarget = config.sshTarget.trim();
  const taskServerUrl = config.taskServerUrl.trim().replace(/\/+$/, '');
  const clientId = config.clientId.trim();
  const gitRemote = config.gitRemote.trim();
  const gitPushRemote = config.gitPushRemote.trim();
  const connectionMode = config.connectionMode || 'not selected';
  const projects = projectIds(config);
  const networked = config.connectionMode === 'central' || config.connectionMode === 'lan';
  const healthUrl = `${taskServerUrl}/healthz`;
  const controllerCommand = [
    'bash scripts/remote-runner-onboard.sh',
    `--host ${shellArg(sshTarget)}`,
    `--server ${shellArg(taskServerUrl)}`,
    `--topology ${shellArg(connectionMode)}`,
    `--client-id ${shellArg(clientId)}`,
    `--runner-name ${shellArg(host.name)}`,
    `--git-remote ${shellArg(gitRemote)}`,
    `--git-push-remote ${shellArg(gitPushRemote)}`,
    ...projects.map(project => `--project ${shellArg(project)}`),
  ].join(' ');

  return {
    title: `Set up agent host on ${host.name}`,
    scope: `Set up the agent host daemon on ${host.name}`,
    reason: 'Provision the host idempotently, verify its Studio-provisioned provider environment, register its agent-host daemon, and prove one real remote task handoff.',
    command: controllerCommand,
    expectedDuration: '10 to 20 minutes',
    cliType: 'codex',
    context: {
      host: host.name,
      sshTarget,
      taskServerUrl,
      connectionMode,
      clientId,
      gitRemote,
      gitPushRemote,
      projects: projects.join(', '),
      executionBoundary: 'Run the controller agent locally; perform every host operation through SSH.',
    },
    prompt: [
      `Set up remote host ${host.name}. Run every inspection and mutation through SSH target \`${sshTarget}\`; do not install or configure agent-host on the operator workstation.`,
      '',
      'Treat this as an idempotent remote-host process that is safe to repeat after a wipe. Report each phase in the task conversation and fail with a concrete recovery instruction instead of waiting silently.',
      '',
      '1. Reachability gate (must run first)',
      `- From the remote host, verify \`${healthUrl}\` with curl and the exact header \`X-Client-Id: ${clientId}\`.`,
      `- Connection mode is \`${connectionMode}\`. If it is \`tunnel\`, verify the tunnel on the remote host before curl.`,
      '- Do not install or start agent-host until this remote curl succeeds. On failure, show whether the operator needs a central URL, LAN binding, or tunnel.',
      '',
      '2. Agent host and source setup',
      `- Run the product-owned controller exactly as recorded in the Execution contract: \`${controllerCommand}\`. Do not replace it with hand-written local installation steps.`,
      '- Confirm .NET 10 is available.',
      '- Install or update the NuGet global tool `CodingAgentRunner` with a version range of `[0.5.0,)`; verify the resolved version is at least 0.5.0.',
      '- The controller intentionally fails if the published NuGet package is not a DotnetTool. Report that packaging failure; do not bypass it with a session process or copied binary.',
      `- Configure agent-host with Task Server URL \`${taskServerUrl}\` and client identity \`${clientId}\` so every request sends that exact X-Client-Id.`,
      networked
        ? '- For fresh networked enrollment, the controller prints the host’s comparison code and waits for the Owner to approve in Studio Access. Leave the command running and keep credentials on the host.'
        : `- Preserve the existing runner identity \`${host.name}\`; do not rename historical runner ids during the daemon migration.`,
      `- Configure fetches from \`${gitRemote}\` and pushes through the host-owned write identity at \`${gitPushRemote}\`; do not transfer workstation credentials.`,
      '- Create or update `agent-host.service`, keep the `agent-runner.service` compatibility alias, run daemon-reload, enable it, and start it through systemd. Never leave agent-host as a shell, tmux, nohup, or user-session process.',
      '',
      '3. Provider authentication contract',
      '- Install Codex and Claude CLI on the host when missing, then report their versions.',
      '- Confirm `/etc/agent-runner/provider-auth.env` exists with mode `640` and ownership `root:agent`. Report variable names only and never print values.',
      '- Confirm both `agent-runner.service` and `agent-runner-review.service`, when installed, load that shared file with `EnvironmentFile=` after their role-specific EnvironmentFile entry.',
      '- Provider credentials were already delivered by Studio through SSH stdin. Never request, repeat, or place a credential in this task conversation, command arguments, repository, or task files.',
      '- After restart, verify through `/proc/<main-pid>/environ` that the expected variable name reached the daemon, without printing its value.',
      '- Treat the runner provider probe as authoritative. Authentication comes from process environment plus CLI status. Native credential files are read only for expiry and modification timestamps, never token values. Report each `runner-provider-auth` result and the matching capability snapshot detail.',
      '',
      '4. Verification and real handoff',
      '- Confirm the systemd service is active and enabled, the Task Server accepts the configured client identity, and the client registry shows a fresh LastSeen plus runnerGitStatus `ready`.',
      '- Run the agent-host connection or health check and include the result.',
      '- Queue and complete one real smoke task through this remote host. Prove the remote lease/runner attribution and final task result; a local or synthetic no-op is not acceptance.',
      '- Finish with the installed agent-host version, service state, Task Server reachability result, provider-auth probe results, refreshed LastSeen, and smoke-task key/result.',
    ].join('\n'),
  };
}

function projectIds(config: RunnerSetupConfig): string[] {
  if (config.connectionMode === 'tunnel') return [];
  return (config.requestedProjects ?? '').split(/[,\s]+/).filter(Boolean);
}

function isHttpUrl(value: string): boolean {
  try {
    const url = new URL(value);
    return url.protocol === 'http:' || url.protocol === 'https:';
  } catch {
    return false;
  }
}

function shellArg(value: string): string {
  return `'${value.replace(/'/g, `'"'"'`)}'`;
}
