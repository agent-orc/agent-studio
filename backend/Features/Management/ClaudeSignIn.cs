using System.Diagnostics;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Management;

public sealed record ClaudeSignInRequest(string SshTarget, string? IdempotencyKey = null,
    string Mode = "environment");

public sealed record ClaudeSignInStartResponse(
    string Handle,
    string State,
    string VerificationUrl,
    DateTime ExpiresAt);

public sealed record ClaudeSignInStatusResponse(
    string Handle,
    string State,
    string Detail,
    DateTime RequestedAt,
    DateTime ExpiresAt,
    DateTime? CompletedAt);

public sealed class ClaudeSignInException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

public sealed record ClaudeDeviceAuthTransportResult(
    int ExitCode,
    bool LoginStatusVerified,
    IReadOnlyList<string> RestartedServices,
    bool InstallationPending = false);

public sealed class ClaudeDeviceAuthTransportSession(
    Task<ClaudeDeviceAuthTransportResult> completion,
    Action cancel)
{
    public Task<ClaudeDeviceAuthTransportResult> Completion { get; } = completion;
    public void Cancel() => cancel();
}

public interface IClaudeDeviceAuthTransport
{
    Task<string> FinalizePendingAsync(string sshTarget, string operationId, bool native,
        CancellationToken cancellationToken) => Task.FromResult("pending");
    ClaudeDeviceAuthTransportSession Start(
        string sshTarget,
        Action<string> onOutput,
        CancellationToken cancellationToken);

    ClaudeDeviceAuthTransportSession StartNative(
        string sshTarget, Action<string> onOutput, CancellationToken cancellationToken)
        => Start(sshTarget, onOutput, cancellationToken);

    ClaudeDeviceAuthTransportSession StartFenced(string sshTarget, string operationId,
        string expectedGeneration, bool native, Action<string> onOutput, CancellationToken cancellationToken)
        => native ? StartNative(sshTarget, onOutput, cancellationToken)
            : Start(sshTarget, onOutput, cancellationToken);
}

/// <summary>
/// Owns bounded, in-memory Claude device-auth sessions, the Claude counterpart
/// of <see cref="CodexSignInCoordinator"/>. <c>claude setup-token</c> prints a
/// one-time browser verification URL and, once that browser flow completes,
/// its long-lived OAuth token. The remote script keeps the token on the host:
/// it lands straight in the shared provider-auth EnvironmentFile and never
/// appears in the streamed output this coordinator parses, in the returned
/// response, or in durable Studio state.
/// </summary>
public sealed class ClaudeSignInCoordinator(
    IClaudeDeviceAuthTransport transport,
    IProviderSignInAudit audit,
    IProviderRenewalJournal? journal = null)
{
    private readonly Flow _flow = new(transport, audit, journal);
    internal static readonly TimeSpan SessionTimeout = Flow.SessionTimeout;

    public Task<ClaudeSignInStartResponse> StartAsync(
        string hostId, ClaudeSignInRequest request, string actor, CancellationToken cancellationToken)
        => _flow.StartAsync(hostId, request?.SshTarget, request?.IdempotencyKey,
            request?.Mode == "native" ? "R2" : "R1", Validate(hostId, request), actor, cancellationToken);

    public ClaudeSignInStatusResponse? Get(string hostId, string handle)
        => _flow.Get(hostId, handle);

    public Task<ClaudeSignInStatusResponse?> GetAsync(
        string hostId, string handle, CancellationToken ct, string? sshTarget = null)
        => _flow.GetAsync(hostId, handle, ct, sshTarget);

    public Task<ClaudeSignInStatusResponse?> CancelAsync(string hostId, string handle, CancellationToken ct)
        => _flow.CancelAsync(hostId, handle, ct);

    internal static string? Validate(string hostId, ClaudeSignInRequest? request)
        => Flow.ValidateTarget(hostId, request?.SshTarget)
           ?? (request!.Mode is "environment" or "native" ? null : "Claude sign-in mode must be environment or native.");

    private sealed class Flow(IClaudeDeviceAuthTransport transport, IProviderSignInAudit audit,
        IProviderRenewalJournal? journal)
        : ProviderSignInFlow<ClaudeSignInStartResponse, ClaudeSignInStatusResponse, ClaudeSignInException>(
            "claude", "Claude", audit, journal)
    {
        protected override string MissingInstructions => "Claude did not provide a sign-in URL.";

        protected override ClaudeSignInException CreateException(int statusCode, string code, string message)
            => new(statusCode, code, message);

        protected override bool AcceptsMethod(string method) => method is "R1" or "R2";

        protected override bool AcceptsSignInHost(string host)
            => host.Equals("claude.ai", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".claude.ai", StringComparison.OrdinalIgnoreCase)
               || host.Equals("anthropic.com", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".anthropic.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("console.anthropic.com", StringComparison.OrdinalIgnoreCase);

        protected override ClaudeSignInStartResponse? ReadInstructions(SessionState state)
            => state.VerificationUrl is { } url
                ? new(state.Handle, state.State, url, state.ExpiresAt)
                : null;

        protected override ClaudeSignInStatusResponse CreateStatus(string handle, string state, string detail,
            DateTime requestedAt, DateTime expiresAt, DateTime? completedAt)
            => new(handle, state, detail, requestedAt, expiresAt, completedAt);

        protected override TransportSession StartTransport(string target, string method,
            ProviderRenewalReceiptDto? reservation, Action<string> onOutput, CancellationToken ct)
        {
            var native = method == "R2";
            var session = reservation is not null
                ? transport.StartFenced(target, reservation.OperationId, reservation.ExpectedGeneration, native, onOutput, ct)
                : native ? transport.StartNative(target, onOutput, ct) : transport.Start(target, onOutput, ct);
            return new(async () =>
            {
                var result = await session.Completion.ConfigureAwait(false);
                return new(result.ExitCode, result.LoginStatusVerified, result.RestartedServices, result.InstallationPending);
            }, session.Cancel);
        }

        protected override Task<string> FinalizePendingAsync(string target, string handle, string method,
            CancellationToken ct)
            => transport.FinalizePendingAsync(target, handle, method == "R2", ct);
    }
}

/// <summary>
/// Runs <c>claude setup-token</c> as the runner user over the same SSH
/// boundary used by provider provisioning. The command's final line is the
/// long-lived OAuth token; the remote script redacts it out of the stream
/// this class parses and instead writes it directly into the shared
/// provider-auth EnvironmentFile on the host, so the token never crosses back
/// to Studio in any form.
/// </summary>
public sealed class SshClaudeDeviceAuthTransport : IClaudeDeviceAuthTransport
{
    public Task<string> FinalizePendingAsync(string sshTarget, string operationId, bool native,
        CancellationToken cancellationToken)
        => ProviderSignInPendingFinalizer.RunAsync(sshTarget,
            native ? ProviderSignInPendingFinalizer.NativeScript(operationId, "claude")
                : ProviderSignInPendingFinalizer.ClaudeEnvironmentScript(operationId), cancellationToken);

    internal static string BuildPendingFinalizationScriptForTest(string operationId, bool native)
        => native ? ProviderSignInPendingFinalizer.NativeScript(operationId, "claude")
            : ProviderSignInPendingFinalizer.ClaudeEnvironmentScript(operationId);

    public ClaudeDeviceAuthTransportSession Start(
        string sshTarget,
        Action<string> onOutput,
        CancellationToken cancellationToken)
        => StartScript(sshTarget, onOutput, cancellationToken, ProviderSignInSshTransport.FencedScript(RemoteScript, "", ""));

    public ClaudeDeviceAuthTransportSession StartNative(
        string sshTarget, Action<string> onOutput, CancellationToken cancellationToken)
        => StartScript(sshTarget, onOutput, cancellationToken, ProviderSignInSshTransport.FencedScript(NativeScript, "", ""));

    public ClaudeDeviceAuthTransportSession StartFenced(string sshTarget, string operationId,
        string expectedGeneration, bool native, Action<string> onOutput, CancellationToken cancellationToken)
        => StartScript(sshTarget, onOutput, cancellationToken,
            ProviderSignInSshTransport.FencedScript(native ? NativeScript : RemoteScript, operationId, expectedGeneration));

    internal static string BuildFencedScriptForTest(string operationId, string expectedGeneration, bool native)
        => ProviderSignInSshTransport.FencedScript(native ? NativeScript : RemoteScript, operationId, expectedGeneration);

    internal static ProcessStartInfo BuildStartInfo(string sshTarget)
        => ProviderSignInSshTransport.BuildStartInfo(sshTarget);

    private static ClaudeDeviceAuthTransportSession StartScript(
        string sshTarget, Action<string> onOutput, CancellationToken cancellationToken, string script)
    {
        var (completion, cancel) = ProviderSignInSshTransport.Start<ClaudeDeviceAuthTransportResult>(
            sshTarget, onOutput, cancellationToken, script, "claude", nameof(SshClaudeDeviceAuthTransport),
            forwardMarkers: false,
            static (exitCode, verified, restarted, installed) => new(exitCode, verified, restarted, installed));
        return new(completion, cancel);
    }

    // The remote script never lets the setup-token OAuth token itself reach
    // this process's stdout: it redacts every "sk-ant-..." occurrence in the
    // stream Studio parses and separately keeps the raw value only long enough
    // to install it into the shared provider-auth EnvironmentFile on the host.
    private const string RemoteScript = $$"""
set -uo pipefail
operation_id='__OPERATION_ID__'
expected_generation='__EXPECTED_GENERATION__'

umask 077
mkdir -p "$HOME/.claude"
exec 9>"$HOME/.claude/.agent-studio-renewal.lock"
flock -n 9 || { echo 'claude-login-status=binding-busy'; exit 73; }
if [[ -n "$expected_generation" ]]; then
  current_generation=absent
  if sudo -n test -f /etc/agent-runner/provider-auth.env; then
    current_generation=$(sudo -n awk -F= '$1 == "AGENT_STUDIO_CLAUDE_AUTH_GENERATION" { print $2 }' /etc/agent-runner/provider-auth.env)
    [[ -n "$current_generation" ]] || current_generation=unknown
  fi
  [[ "$current_generation" == "$expected_generation" ]] || {
    echo 'claude-login-status=stale-generation'; exit 46;
  }
fi
if pgrep -u "$(id -u)" -x claude >/dev/null 2>&1; then
  echo 'claude-login-status=workers-busy'
  exit 73
fi
{{ProviderSignInScriptFragments.PrepareReceiptPath}}
  [[ ! -e "$receipt_file" ]] || { echo 'claude-login-status=recovery-required'; exit 74; }
  printf 'started\n' >"$receipt_file"
fi

if ! command -v claude >/dev/null 2>&1; then
  echo 'claude-login-status=binary-missing'
  exit 41
fi

out_tmp=$(mktemp)
env_tmp=$(mktemp)
provider_auth_file=/etc/agent-runner/provider-auth.env
rollback_file=
install_committed=0
verified_all=0
had_prior_file=0
units=()
if sudo -n systemctl cat agent-host.service >/dev/null 2>&1; then
  units+=(agent-host.service)
elif sudo -n systemctl cat agent-runner.service >/dev/null 2>&1; then
  units+=(agent-runner.service)
fi
if sudo -n systemctl cat agent-runner-review.service >/dev/null 2>&1; then
  units+=(agent-runner-review.service)
fi
rollback_environment_on_failure() {
  result=$?
  trap - EXIT
  trap '' HUP INT TERM
  rm -f "$out_tmp" "$env_tmp"
  if (( result == 0 )); then
    if (( verified_all )); then
      [[ -z "$rollback_file" ]] || sudo -n rm -f -- "$rollback_file"
    fi
    exit 0
  fi
  if (( ! install_committed )); then
    [[ -z "$rollback_file" ]] || sudo -n rm -f -- "$rollback_file"
    exit "$result"
  fi
  rollback_ok=1
  if (( had_prior_file )); then
    restore_tmp=$(sudo -n mktemp /etc/agent-runner/.provider-auth.restore.XXXXXX) || rollback_ok=0
    if (( rollback_ok )) && ! sudo -n install -m 0640 -o root -g agent "$rollback_file" "$restore_tmp"; then rollback_ok=0; fi
    if (( rollback_ok )) && ! sudo -n mv -fT -- "$restore_tmp" "$provider_auth_file"; then rollback_ok=0; fi
    [[ -z "${restore_tmp:-}" ]] || sudo -n rm -f -- "$restore_tmp"
  else
    sudo -n rm -f -- "$provider_auth_file" || rollback_ok=0
  fi
  if (( rollback_ok )); then
    for unit in "${units[@]}"; do
      if [[ "$unit" == agent-runner-review.service ]]; then
        sudo -n /usr/local/sbin/agent-runner-deploy restart-review || rollback_ok=0
      else
        sudo -n systemctl restart "$unit" || rollback_ok=0
      fi
      pid=$(sudo -n systemctl show --property=MainPID --value "$unit")
      [[ "$pid" =~ ^[1-9][0-9]*$ ]] || rollback_ok=0
      if (( rollback_ok )) && ! sudo -n bash -c '
        set -a; source /etc/agent-runner/provider-auth.env; set +a
        oauth=${CLAUDE_CODE_OAUTH_TOKEN:-}; api=${ANTHROPIC_API_KEY:-}
        [[ -n "$oauth" || -n "$api" ]] || exit 1
        seen_oauth=0; seen_api=0
        while IFS= read -r -d "" entry; do
          [[ -z "$oauth" || "$entry" != "CLAUDE_CODE_OAUTH_TOKEN=$oauth" ]] || seen_oauth=1
          [[ -z "$api" || "$entry" != "ANTHROPIC_API_KEY=$api" ]] || seen_api=1
        done <"/proc/$1/environ"
        [[ ( -z "$oauth" || "$seen_oauth" == 1 ) && ( -z "$api" || "$seen_api" == 1 ) ]]
      ' bash "$pid"; then rollback_ok=0; fi
    done
  fi
  if (( ! rollback_ok )); then
    for unit in "${units[@]}"; do sudo -n systemctl stop "$unit" || true; done
    [[ -z "${receipt_file:-}" ]] || printf 'recovery-required\n' >"$receipt_file"
    echo 'claude-login-status=recovery-required'
  else
    echo 'claude-login-status=rollback-restored'
    [[ -z "${receipt_file:-}" ]] || printf 'rollback-restored\n' >"$receipt_file"
    [[ -z "$rollback_file" ]] || sudo -n rm -f -- "$rollback_file"
  fi
  exit "$result"
}
trap rollback_environment_on_failure EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM

timeout --signal=TERM --kill-after=5s 900s claude setup-token 2>&1 \
  | tee "$out_tmp" \
  | grep -Eo 'https://(claude.ai|console.anthropic.com)/[^[:space:]<>]+'
login_exit=${PIPESTATUS[0]}
if [[ "$login_exit" -ne 0 ]]; then
  echo 'claude-login-status=login-failed'
  exit "$login_exit"
fi

token=$(grep -Eo 'sk-ant-[A-Za-z0-9_-]{10,}' "$out_tmp" | tail -n1)
if [[ -z "$token" ]]; then
  echo 'claude-login-status=unverified'
  exit 42
fi

sudo -n getent group agent >/dev/null 2>&1 || sudo -n groupadd --system agent
sudo -n install -d -m 0750 -o root -g agent /etc/agent-runner || exit 74

generation="renewal_$(tr -d '-' </proc/sys/kernel/random/uuid)"
rollback_file="/etc/agent-runner/.provider-auth.rollback.${operation_id:-$generation}"
if sudo -n test -f "$provider_auth_file"; then
  sudo -n install -m 0600 -o root -g root "$provider_auth_file" "$rollback_file" || exit 74
  had_prior_file=1
  sudo -n awk -F= '$1 != "CLAUDE_CODE_OAUTH_TOKEN" && $1 != "ANTHROPIC_API_KEY" && $1 != "AGENT_STUDIO_CLAUDE_AUTH_GENERATION" { print }' \
    "$provider_auth_file" >"$env_tmp" || exit 74
else
  sudo -n install -m 0600 -o root -g root /dev/null "$rollback_file" || exit 74
fi
printf 'CLAUDE_CODE_OAUTH_TOKEN=%s\n' "$token" >>"$env_tmp" || exit 74
printf 'AGENT_STUDIO_CLAUDE_AUTH_GENERATION=%s\n' "$generation" >>"$env_tmp" || exit 74
install_tmp=$(sudo -n mktemp /etc/agent-runner/.provider-auth.env.XXXXXX) || exit 74
sudo -n install -m 0640 -o root -g agent "$env_tmp" "$install_tmp" || exit 74
install_committed=1
sudo -n mv -fT -- "$install_tmp" "$provider_auth_file" || exit 74

if ! sudo -n bash -c 'set -a; source /etc/agent-runner/provider-auth.env; set +a; claude auth status --text' >/dev/null 2>&1; then
  unset token
  echo 'claude-login-status=unverified'
  exit 43
fi
unset token

expected_units=2
verified_count=0
for unit in "${units[@]}"; do
{{ProviderSignInScriptFragments.RestartRunnerForVerification}}set -a; source /etc/agent-runner/provider-auth.env; set +a; while IFS= read -r -d "" entry; do [[ "$entry" == "CLAUDE_CODE_OAUTH_TOKEN=$CLAUDE_CODE_OAUTH_TOKEN" ]] && exit 0; done <"/proc/$1/environ"; exit 1' bash "$pid"; then
    exit 44
  fi
  verified_count=$((verified_count + 1))
  printf 'claude-probe-unit=%s\n' "$unit"
done
if (( verified_count == expected_units && verified_count > 0 )); then
  printf 'verified\n' >"$receipt_file" || exit 74
  verified_all=1
  echo 'claude-login-status=verified'
else
  if (( ! journaled )); then exit 45; fi
  printf 'installed-awaiting-runner\n%s\n%s\n%s\n' \
    "$rollback_file" "$generation" "$had_prior_file" >"$receipt_file" || exit 74
  if ! sudo -n systemctl cat agent-host.service >/dev/null 2>&1 \
      && ! sudo -n systemctl cat agent-runner.service >/dev/null 2>&1; then
    printf 'pending=coding-runner\n' >>"$receipt_file" || exit 74
  fi
  if ! sudo -n systemctl cat agent-runner-review.service >/dev/null 2>&1; then
    printf 'pending=agent-runner-review.service\n' >>"$receipt_file" || exit 74
  fi
  echo 'claude-login-status=installed-awaiting-runner'
fi
""";

    // Native login keeps the CLI's refreshable store on this host. Existing
    // environment mode must be removed by the owned host configuration flow
    // before starting; this adapter never guesses which value to discard.
    private const string NativeScript = $$"""
set -uo pipefail
operation_id='__OPERATION_ID__'
expected_generation='__EXPECTED_GENERATION__'
umask 077
mkdir -p "$HOME/.claude"
exec 9>"$HOME/.claude/.agent-studio-renewal.lock"
flock -n 9 || { echo 'claude-login-status=binding-busy'; exit 73; }
current_generation=absent
previous_store_digest=absent
if [[ -f "$HOME/.claude/.credentials.json" ]]; then
  current_generation="native-cli-store:$(date -r "$HOME/.claude/.credentials.json" +%s%3N)"
  previous_store_digest=$(sha256sum "$HOME/.claude/.credentials.json" | cut -d ' ' -f1) || {
    echo 'claude-login-status=recovery-required'; exit 74;
  }
fi
if [[ -n "$expected_generation" ]]; then
  [[ "$current_generation" == "$expected_generation" ]] || {
    echo 'claude-login-status=stale-generation'; exit 46;
  }
fi
if pgrep -u "$(id -u)" -x claude >/dev/null 2>&1; then
  echo 'claude-login-status=workers-busy'
  exit 73
fi
{{ProviderSignInScriptFragments.PrepareReceiptPath}}
  [[ ! -e "$receipt_file" ]] || { echo 'claude-login-status=recovery-required'; exit 74; }
  printf 'started\n' >"$receipt_file"
fi
for unit in agent-host.service agent-runner.service agent-runner-review.service; do
  sudo -n systemctl cat "$unit" >/dev/null 2>&1 || continue
  pid=$(sudo -n systemctl show --property=MainPID --value "$unit")
  [[ "$pid" =~ ^[1-9][0-9]*$ ]] || continue
  if sudo -n bash -c 'while IFS= read -r -d "" entry; do case "$entry" in CLAUDE_CODE_OAUTH_TOKEN=*|ANTHROPIC_API_KEY=*) exit 0;; esac; done <"/proc/$1/environ"; exit 1' bash "$pid"; then
    echo 'claude-login-status=environment-mode-active'
    exit 45
  fi
done
credential_store="$HOME/.claude/.credentials.json"
rollback_store=$(mktemp "$HOME/.claude/.agent-studio-rollback.XXXXXXXX") || {
  echo 'claude-login-status=recovery-required'; exit 74;
}
had_prior_store=0
verified_all=0
if [[ -f "$credential_store" ]]; then
  if ! cp -p -- "$credential_store" "$rollback_store" || ! chmod 0600 "$rollback_store"; then
    rm -f "$rollback_store"
    echo 'claude-login-status=recovery-required'; exit 74
  fi
  had_prior_store=1
fi
out_tmp=$(mktemp) || { rm -f "$rollback_store"; exit 74; }
rollback_native_on_failure() {
  result=$?
  trap - EXIT
  trap '' HUP INT TERM
  rm -f "$out_tmp"
  if (( result == 0 )); then
    if (( verified_all )); then rm -f "$rollback_store"; fi
    exit 0
  fi
  # A browser timeout or cancellation before replacement needs no rebind.
  if (( had_prior_store )) && [[ -f "$credential_store" ]] \
      && [[ "$(sha256sum "$credential_store" | cut -d ' ' -f1)" == "$previous_store_digest" ]] \
      && [[ "native-cli-store:$(date -r "$credential_store" +%s%3N)" == "$current_generation" ]]; then
    rm -f "$rollback_store"
    exit "$result"
  fi
  if (( ! had_prior_store )) && [[ ! -e "$credential_store" ]]; then
    rm -f "$rollback_store"
    exit "$result"
  fi
  rollback_ok=1
  if (( had_prior_store )); then
    restore_tmp=$(mktemp "$HOME/.claude/.agent-studio-restore.XXXXXXXX") || rollback_ok=0
    if (( rollback_ok )) && ! cp -p -- "$rollback_store" "$restore_tmp"; then rollback_ok=0; fi
    if (( rollback_ok )) && ! mv -f -- "$restore_tmp" "$credential_store"; then rollback_ok=0; fi
    [[ -z "${restore_tmp:-}" ]] || rm -f "$restore_tmp"
  elif ! rm -f -- "$credential_store"; then
    rollback_ok=0
  fi
  if (( rollback_ok )) && (( had_prior_store )) && {
      [[ "$(sha256sum "$credential_store" | cut -d ' ' -f1)" != "$previous_store_digest" ]] \
      || [[ "native-cli-store:$(date -r "$credential_store" +%s%3N)" != "$current_generation" ]]; }; then
    rollback_ok=0
  fi
  if (( rollback_ok )) && (( ! had_prior_store )) && [[ -e "$credential_store" ]]; then
    rollback_ok=0
  fi
  if (( rollback_ok )) && { ! command -v agent-host >/dev/null 2>&1 \
      || ! agent-host --rebind-provider-auth claude --drained >/dev/null 2>&1; }; then
    rollback_ok=0
  fi
{{ProviderSignInScriptFragments.RestartRunnerUnitsAfterRollback}}
        unit_home=; unit_config=; environment_auth=0
        while IFS= read -r -d "" entry; do
          case "$entry" in
            HOME=*) unit_home=${entry#HOME=} ;;
            CLAUDE_CONFIG_DIR=*) unit_config=${entry#CLAUDE_CONFIG_DIR=} ;;
            CLAUDE_CODE_OAUTH_TOKEN=*|ANTHROPIC_API_KEY=*) environment_auth=1 ;;
          esac
        done <"/proc/$1/environ"
        [[ -n "$unit_home" && "$environment_auth" == 0 ]] || exit 1
        unit_store="${unit_config:-$unit_home/.claude}/.credentials.json"
        [[ -f "$unit_store" ]] || exit 1
        [[ "$(stat -Lc %d:%i "$unit_store")" == "$(stat -Lc %d:%i "$2")" ]] || exit 1
        [[ "$(sha256sum "$unit_store" | cut -d " " -f1)" == "$3" ]] || exit 1
        [[ "native-cli-store:$(date -r "$unit_store" +%s%3N)" == "$4" ]]
      ' bash "$pid" "$credential_store" "$previous_store_digest" "$current_generation"; then rollback_ok=0; fi
    done
  fi
  if (( ! rollback_ok )); then
    # A partial rebind or restart is unsafe even when the file was restored.
    for unit in agent-host.service agent-runner.service agent-runner-review.service; do
      sudo -n systemctl cat "$unit" >/dev/null 2>&1 || continue
      sudo -n systemctl stop "$unit" || true
    done
    [[ -z "${receipt_file:-}" ]] || printf 'recovery-required\n' >"$receipt_file"
    echo 'claude-login-status=recovery-required'
  else
    echo 'claude-login-status=rollback-restored'
    [[ -z "${receipt_file:-}" ]] || printf 'rollback-restored\n' >"$receipt_file"
    rm -f "$rollback_store"
  fi
  exit "$result"
}
trap rollback_native_on_failure EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM
timeout --signal=TERM --kill-after=5s 900s claude /login 2>&1 \
  | tee "$out_tmp" \
  | grep -Eo 'https://(claude.ai|console.anthropic.com)/[^[:space:]<>]+'
login_exit=${PIPESTATUS[0]}
[[ "$login_exit" == 0 ]] || exit "$login_exit"
if ! claude auth status --text >/dev/null 2>&1; then
  echo 'claude-login-status=unverified'
  exit 42
fi
if [[ ! -f "$HOME/.claude/.credentials.json" ]]; then
  echo 'claude-login-status=unchanged-generation'
  exit 42
fi
new_store_digest=$(sha256sum "$HOME/.claude/.credentials.json" | cut -d ' ' -f1) || {
  echo 'claude-login-status=recovery-required'; exit 74;
}
if ! [[ "$previous_store_digest" != "$new_store_digest" ]]; then
  echo 'claude-login-status=unchanged-generation'
  exit 42
fi
published_generation="native-cli-store:$(date -r "$HOME/.claude/.credentials.json" +%s%3N)"
if [[ "$published_generation" == "$current_generation" ]]; then
  previous_ms=${current_generation#native-cli-store:}
  next_second=$((previous_ms / 1000 + 1))
  now_second=$(date +%s)
  if (( now_second > next_second )); then next_second=$now_second; fi
  touch -m -d "@$next_second" "$HOME/.claude/.credentials.json" || {
    echo 'claude-login-status=recovery-required'; exit 74;
  }
  published_generation="native-cli-store:$(date -r "$HOME/.claude/.credentials.json" +%s%3N)"
fi
if ! [[ "$published_generation" != "$expected_generation" ]]; then
  echo 'claude-login-status=unchanged-generation'
  exit 42
fi
if ! command -v agent-host >/dev/null 2>&1 \
    || ! agent-host --rebind-provider-auth claude --drained >/dev/null 2>&1; then
  echo 'claude-login-status=rebind-required'
  exit 43
fi
expected_units=2
if sudo -n systemctl cat agent-host.service >/dev/null 2>&1 \
    && sudo -n systemctl cat agent-runner.service >/dev/null 2>&1; then
  expected_units=3
fi
verified_count=0
for unit in agent-host.service agent-runner.service agent-runner-review.service; do
  sudo -n systemctl cat "$unit" >/dev/null 2>&1 || continue
{{ProviderSignInScriptFragments.RestartRunnerForVerification}}
    unit_home=; unit_config=; environment_auth=0
    while IFS= read -r -d "" entry; do
      case "$entry" in
        HOME=*) unit_home=${entry#HOME=} ;;
        CLAUDE_CONFIG_DIR=*) unit_config=${entry#CLAUDE_CONFIG_DIR=} ;;
        CLAUDE_CODE_OAUTH_TOKEN=*|ANTHROPIC_API_KEY=*) environment_auth=1 ;;
      esac
    done <"/proc/$1/environ"
    [[ -n "$unit_home" && "$environment_auth" == 0 ]] || exit 1
    unit_store="${unit_config:-$unit_home/.claude}/.credentials.json"
    [[ -f "$unit_store" ]] || exit 1
    [[ "$(stat -Lc %d:%i "$unit_store")" == "$(stat -Lc %d:%i "$2")" ]] || exit 1
    [[ "$(sha256sum "$unit_store" | cut -d " " -f1)" == "$3" ]] || exit 1
    [[ "native-cli-store:$(date -r "$unit_store" +%s%3N)" == "$4" ]]
  ' bash "$pid" "$credential_store" "$new_store_digest" "$published_generation"; then
    exit 44
  fi
  verified_count=$((verified_count + 1))
  printf 'claude-probe-unit=%s\n' "$unit"
done
if (( verified_count == expected_units && verified_count > 0 )); then
  printf 'verified\n' >"$receipt_file" || exit 74
  verified_all=1
  echo 'claude-login-status=verified'
else
{{ProviderSignInScriptFragments.RecordPendingNativeInstall}}
  echo 'claude-login-status=installed-awaiting-runner'
fi
""";
}
