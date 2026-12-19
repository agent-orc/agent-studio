using System.Diagnostics;
using System.Text.RegularExpressions;
using AgentStudio.Bus;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Management;

public sealed record CodexSignInRequest(string SshTarget, string? IdempotencyKey = null);

public sealed record CodexSignInStartResponse(
    string Handle,
    string State,
    string VerificationUrl,
    string UserCode,
    DateTime ExpiresAt);

public sealed record CodexSignInStatusResponse(
    string Handle,
    string State,
    string Detail,
    DateTime RequestedAt,
    DateTime ExpiresAt,
    DateTime? CompletedAt);

public sealed class CodexSignInException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

public sealed record CodexDeviceAuthTransportResult(
    int ExitCode,
    bool LoginStatusVerified,
    IReadOnlyList<string> RestartedServices,
    bool InstallationPending = false);

public sealed class CodexDeviceAuthTransportSession(
    Task<CodexDeviceAuthTransportResult> completion,
    Action cancel)
{
    public Task<CodexDeviceAuthTransportResult> Completion { get; } = completion;
    public void Cancel() => cancel();
}

public interface ICodexDeviceAuthTransport
{
    Task<string> FinalizePendingAsync(string sshTarget, string operationId,
        CancellationToken cancellationToken) => Task.FromResult("pending");
    CodexDeviceAuthTransportSession Start(
        string sshTarget,
        Action<string> onOutput,
        CancellationToken cancellationToken);

    CodexDeviceAuthTransportSession StartFenced(string sshTarget, string operationId,
        string expectedGeneration, Action<string> onOutput, CancellationToken cancellationToken)
        => Start(sshTarget, onOutput, cancellationToken);
}

public sealed record ProviderSignInAuditEvent(
    string Host,
    string Provider,
    string Actor,
    string Outcome);

public interface IProviderSignInAudit
{
    Task WriteAsync(ProviderSignInAuditEvent evt, CancellationToken cancellationToken = default);
}

public sealed class ProviderSignInOperatorFeed(AgentMessageBusBridge bus) : IProviderSignInAudit
{
    public Task WriteAsync(ProviderSignInAuditEvent evt, CancellationToken cancellationToken = default)
        => bus.EmitProviderSignInAsync(evt.Host, evt.Provider, evt.Actor, evt.Outcome, cancellationToken);
}

/// <summary>
/// Owns bounded, in-memory Codex device-auth sessions. The CLI writes its
/// credential only into the remote runner user's Codex store. Studio retains
/// the one-time browser instructions only while the process is pending and
/// never writes the transcript, code, or credential to durable state.
/// </summary>
public sealed partial class CodexSignInCoordinator(
    ICodexDeviceAuthTransport transport,
    IProviderSignInAudit audit,
    IProviderRenewalJournal? journal = null)
{
    private readonly Flow _flow = new(transport, audit, journal);
    internal static readonly TimeSpan SessionTimeout = Flow.SessionTimeout;

    public Task<CodexSignInStartResponse> StartAsync(
        string hostId, CodexSignInRequest request, string actor, CancellationToken cancellationToken)
        => _flow.StartAsync(hostId, request?.SshTarget, request?.IdempotencyKey,
            "R3", Validate(hostId, request), actor, cancellationToken);

    public CodexSignInStatusResponse? Get(string hostId, string handle)
        => _flow.Get(hostId, handle);

    public Task<CodexSignInStatusResponse?> GetAsync(
        string hostId, string handle, CancellationToken ct, string? sshTarget = null)
        => _flow.GetAsync(hostId, handle, ct, sshTarget);

    public Task<CodexSignInStatusResponse?> CancelAsync(string hostId, string handle, CancellationToken ct)
        => _flow.CancelAsync(hostId, handle, ct);

    internal static string? Validate(string hostId, CodexSignInRequest? request)
        => Flow.ValidateTarget(hostId, request?.SshTarget);

    [GeneratedRegex(@"\b[A-Z0-9]{4,8}(?:-[A-Z0-9]{4,8})+\b")]
    private static partial Regex UserCodePattern();

    private sealed class Flow(ICodexDeviceAuthTransport transport, IProviderSignInAudit audit,
        IProviderRenewalJournal? journal)
        : ProviderSignInFlow<CodexSignInStartResponse, CodexSignInStatusResponse, CodexSignInException>(
            "codex", "Codex", audit, journal)
    {
        protected override string MissingInstructions => "Codex did not provide device sign-in instructions.";

        protected override CodexSignInException CreateException(int statusCode, string code, string message)
            => new(statusCode, code, message);

        protected override bool AcceptsMethod(string method) => method == "R3";

        protected override bool AcceptsSignInHost(string host)
            => host.Equals("openai.com", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".openai.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("chatgpt.com", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".chatgpt.com", StringComparison.OrdinalIgnoreCase);

        protected override bool CaptureDeviceCode(SessionState state, string line)
        {
            if (!line.Contains("http", StringComparison.OrdinalIgnoreCase))
            {
                var codeMatch = UserCodePattern().Match(line.ToUpperInvariant());
                if (codeMatch.Success) state.UserCode = codeMatch.Value;
            }
            return state.UserCode is not null;
        }

        protected override CodexSignInStartResponse? ReadInstructions(SessionState state)
            => state.VerificationUrl is { } url && state.UserCode is { } code
                ? new(state.Handle, state.State, url, code, state.ExpiresAt)
                : null;

        protected override CodexSignInStatusResponse CreateStatus(string handle, string state, string detail,
            DateTime requestedAt, DateTime expiresAt, DateTime? completedAt)
            => new(handle, state, detail, requestedAt, expiresAt, completedAt);

        protected override TransportSession StartTransport(string target, string method,
            ProviderRenewalReceiptDto? reservation, Action<string> onOutput, CancellationToken ct)
        {
            var session = reservation is null
                ? transport.Start(target, onOutput, ct)
                : transport.StartFenced(target, reservation.OperationId, reservation.ExpectedGeneration, onOutput, ct);
            return new(async () =>
            {
                var result = await session.Completion.ConfigureAwait(false);
                return new(result.ExitCode, result.LoginStatusVerified, result.RestartedServices, result.InstallationPending);
            }, session.Cancel);
        }

        protected override Task<string> FinalizePendingAsync(string target, string handle, string method,
            CancellationToken ct)
            => transport.FinalizePendingAsync(target, handle, ct);
    }
}

/// <summary>
/// Runs the fixed device-auth script through the same local SSH boundary used
/// by provider provisioning. Output is streamed to the coordinator parser and
/// is never logged or persisted by Studio.
/// </summary>
public sealed class SshCodexDeviceAuthTransport : ICodexDeviceAuthTransport
{
    public Task<string> FinalizePendingAsync(string sshTarget, string operationId,
        CancellationToken cancellationToken)
        => ProviderSignInPendingFinalizer.RunAsync(sshTarget,
            ProviderSignInPendingFinalizer.NativeScript(operationId, "codex"), cancellationToken);

    internal static string BuildPendingFinalizationScriptForTest(string operationId)
        => ProviderSignInPendingFinalizer.NativeScript(operationId, "codex");

    public CodexDeviceAuthTransportSession Start(
        string sshTarget, Action<string> onOutput, CancellationToken cancellationToken)
        => StartScript(sshTarget, onOutput, cancellationToken, FencedScript("", ""));

    public CodexDeviceAuthTransportSession StartFenced(string sshTarget, string operationId,
        string expectedGeneration, Action<string> onOutput, CancellationToken cancellationToken)
        => StartScript(sshTarget, onOutput, cancellationToken, FencedScript(operationId, expectedGeneration));

    internal static string BuildFencedScriptForTest(string operationId, string expectedGeneration)
        => FencedScript(operationId, expectedGeneration);

    private static string FencedScript(string operationId, string expectedGeneration)
        => ProviderSignInSshTransport.FencedScript(RemoteScript, operationId, expectedGeneration);

    internal static ProcessStartInfo BuildStartInfo(string sshTarget)
        => ProviderSignInSshTransport.BuildStartInfo(sshTarget);

    private static CodexDeviceAuthTransportSession StartScript(
        string sshTarget, Action<string> onOutput, CancellationToken cancellationToken, string script)
    {
        var (completion, cancel) = ProviderSignInSshTransport.Start<CodexDeviceAuthTransportResult>(
            sshTarget, onOutput, cancellationToken, script, "codex", nameof(SshCodexDeviceAuthTransport),
            forwardMarkers: true,
            static (exitCode, verified, restarted, installed) => new(exitCode, verified, restarted, installed));
        return new(completion, cancel);
    }

    private const string RemoteScript = $$"""
set -uo pipefail
operation_id='__OPERATION_ID__'
expected_generation='__EXPECTED_GENERATION__'

umask 077
mkdir -p "$HOME/.codex"
exec 9>"$HOME/.codex/.agent-studio-renewal.lock"
flock -n 9 || { echo 'codex-login-status=binding-busy'; exit 73; }
if [[ -n "$expected_generation" ]]; then
  current_generation=absent
  if [[ -f "$HOME/.codex/auth.json" ]]; then
    current_generation="native-cli-store:$(date -r "$HOME/.codex/auth.json" +%s%3N)"
  fi
  [[ "$current_generation" == "$expected_generation" ]] || {
    echo 'codex-login-status=stale-generation'; exit 46;
  }
fi
if pgrep -u "$(id -u)" -x codex >/dev/null 2>&1; then
  echo 'codex-login-status=workers-busy'
  exit 73
fi
{{ProviderSignInScriptFragments.PrepareReceiptPath}}
  [[ ! -e "$receipt_file" ]] || { echo 'codex-login-status=recovery-required'; exit 74; }
  printf 'started\n' >"$receipt_file"
fi

if ! command -v codex >/dev/null 2>&1; then
  echo 'codex-login-status=binary-missing'
  exit 41
fi

credential_store="$HOME/.codex/auth.json"
rollback_store=$(mktemp "$HOME/.codex/.agent-studio-rollback.XXXXXXXX") || {
  echo 'codex-login-status=recovery-required'; exit 74;
}
had_prior_store=0
verified_all=0
previous_store_digest=absent
previous_store_generation=absent
if [[ -f "$credential_store" ]]; then
  previous_store_digest=$(sha256sum "$credential_store" | cut -d ' ' -f1) || exit 74
  previous_store_generation="native-cli-store:$(date -r "$credential_store" +%s%3N)"
  if ! cp -p -- "$credential_store" "$rollback_store" || ! chmod 0600 "$rollback_store"; then
    rm -f "$rollback_store"
    echo 'codex-login-status=recovery-required'; exit 74
  fi
  had_prior_store=1
fi
out_tmp=$(mktemp) || { rm -f "$rollback_store"; exit 74; }
rollback_codex_on_failure() {
  result=$?
  trap - EXIT
  trap '' HUP INT TERM
  rm -f "$out_tmp"
  if (( result == 0 )); then
    if (( verified_all )); then rm -f "$rollback_store"; fi
    exit 0
  fi
  if (( had_prior_store )) && [[ -f "$credential_store" ]] \
      && [[ "$(sha256sum "$credential_store" | cut -d ' ' -f1)" == "$previous_store_digest" ]] \
      && [[ "native-cli-store:$(date -r "$credential_store" +%s%3N)" == "$previous_store_generation" ]]; then
    rm -f "$rollback_store"
    exit "$result"
  fi
  if (( ! had_prior_store )) && [[ ! -e "$credential_store" ]]; then
    rm -f "$rollback_store"
    exit "$result"
  fi
  rollback_ok=1
  if (( had_prior_store )); then
    restore_tmp=$(mktemp "$HOME/.codex/.agent-studio-restore.XXXXXXXX") || rollback_ok=0
    if (( rollback_ok )) && ! cp -p -- "$rollback_store" "$restore_tmp"; then rollback_ok=0; fi
    if (( rollback_ok )) && ! mv -f -- "$restore_tmp" "$credential_store"; then rollback_ok=0; fi
    [[ -z "${restore_tmp:-}" ]] || rm -f "$restore_tmp"
  elif ! rm -f -- "$credential_store"; then
    rollback_ok=0
  fi
  if (( rollback_ok )) && (( had_prior_store )) && {
      [[ "$(sha256sum "$credential_store" | cut -d ' ' -f1)" != "$previous_store_digest" ]] \
      || [[ "native-cli-store:$(date -r "$credential_store" +%s%3N)" != "$previous_store_generation" ]]; }; then
    rollback_ok=0
  fi
  if (( rollback_ok )) && { ! command -v agent-host >/dev/null 2>&1 \
      || ! agent-host --rebind-provider-auth codex --drained >/dev/null 2>&1; }; then
    rollback_ok=0
  fi
{{ProviderSignInScriptFragments.RestartRunnerUnitsAfterRollback}}
        unit_home=; unit_config=; environment_auth=0
        while IFS= read -r -d "" entry; do
          case "$entry" in
            HOME=*) unit_home=${entry#HOME=} ;;
            CODEX_HOME=*) unit_config=${entry#CODEX_HOME=} ;;
            OPENAI_API_KEY=*) environment_auth=1 ;;
          esac
        done <"/proc/$1/environ"
        [[ -n "$unit_home" && "$environment_auth" == 0 ]] || exit 1
        unit_store="${unit_config:-$unit_home/.codex}/auth.json"
        [[ -f "$unit_store" ]] || exit 1
        [[ "$(stat -Lc %d:%i "$unit_store")" == "$(stat -Lc %d:%i "$2")" ]] || exit 1
        [[ "$(sha256sum "$unit_store" | cut -d " " -f1)" == "$3" ]] || exit 1
        [[ "native-cli-store:$(date -r "$unit_store" +%s%3N)" == "$4" ]]
      ' bash "$pid" "$credential_store" "$previous_store_digest" "$previous_store_generation"; then rollback_ok=0; fi
    done
  fi
  if (( ! rollback_ok )); then
    for unit in agent-host.service agent-runner.service agent-runner-review.service; do
      sudo -n systemctl cat "$unit" >/dev/null 2>&1 || continue
      sudo -n systemctl stop "$unit" || true
    done
    [[ -z "${receipt_file:-}" ]] || printf 'recovery-required\n' >"$receipt_file"
    echo 'codex-login-status=recovery-required'
  else
    rm -f "$rollback_store"
    [[ -z "${receipt_file:-}" ]] || printf 'rollback-restored\n' >"$receipt_file"
    echo 'codex-login-status=rollback-restored'
  fi
  exit "$result"
}
trap rollback_codex_on_failure EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM
timeout --signal=TERM --kill-after=5s 900s codex login --device-auth 2>&1 \
  | tee "$out_tmp" \
  | grep -Eo 'https://(auth.openai.com|login.openai.com)/[^[:space:]<>]+|[A-Z0-9]{4,8}-[A-Z0-9]{4,8}'
login_exit=${PIPESTATUS[0]}
if [[ "$login_exit" -ne 0 ]]; then
  echo 'codex-login-status=login-failed'
  exit "$login_exit"
fi
if [[ ! -f "$credential_store" ]]; then
  echo 'codex-login-status=unchanged-generation'
  exit 42
fi
new_store_digest=$(sha256sum "$credential_store" | cut -d ' ' -f1) || exit 74
if [[ "$new_store_digest" == "$previous_store_digest" ]]; then
  echo 'codex-login-status=unchanged-generation'
  exit 42
fi
published_generation="native-cli-store:$(date -r "$credential_store" +%s%3N)"
if [[ "$published_generation" == "$previous_store_generation" ]]; then
  previous_ms=${previous_store_generation#native-cli-store:}
  next_second=$((previous_ms / 1000 + 1))
  now_second=$(date +%s)
  if (( now_second > next_second )); then next_second=$now_second; fi
  touch -m -d "@$next_second" "$credential_store" || exit 74
  published_generation="native-cli-store:$(date -r "$credential_store" +%s%3N)"
fi
if [[ "$published_generation" == "$expected_generation" ]]; then
  echo 'codex-login-status=unchanged-generation'
  exit 42
fi

if ! command -v agent-host >/dev/null 2>&1 \
    || ! agent-host --rebind-provider-auth codex --drained >/dev/null 2>&1; then
  echo 'codex-login-status=rebind-required'
  exit 43
fi
if ! codex login status >/dev/null 2>&1; then
  echo 'codex-login-status=unverified'
  exit 42
fi
units=()
if sudo -n systemctl cat agent-host.service >/dev/null 2>&1; then
  units+=(agent-host.service)
elif sudo -n systemctl cat agent-runner.service >/dev/null 2>&1; then
  units+=(agent-runner.service)
fi
if sudo -n systemctl cat agent-runner-review.service >/dev/null 2>&1; then
  units+=(agent-runner-review.service)
fi
expected_units=2
verified_count=0
for unit in "${units[@]}"; do
{{ProviderSignInScriptFragments.RestartRunnerForVerification}}
    unit_home=; unit_config=; environment_auth=0
    while IFS= read -r -d "" entry; do
      case "$entry" in
        HOME=*) unit_home=${entry#HOME=} ;;
        CODEX_HOME=*) unit_config=${entry#CODEX_HOME=} ;;
        OPENAI_API_KEY=*) environment_auth=1 ;;
      esac
    done <"/proc/$1/environ"
    [[ -n "$unit_home" && "$environment_auth" == 0 ]] || exit 1
    unit_store="${unit_config:-$unit_home/.codex}/auth.json"
    [[ -f "$unit_store" ]] || exit 1
    [[ "$(stat -Lc %d:%i "$unit_store")" == "$(stat -Lc %d:%i "$2")" ]] || exit 1
    [[ "$(sha256sum "$unit_store" | cut -d " " -f1)" == "$3" ]] || exit 1
    [[ "native-cli-store:$(date -r "$unit_store" +%s%3N)" == "$4" ]]
  ' bash "$pid" "$credential_store" "$new_store_digest" "$published_generation"; then
    exit 44
  fi
  verified_count=$((verified_count + 1))
  printf 'codex-probe-unit=%s\n' "$unit"
done
if (( verified_count == expected_units && verified_count > 0 )); then
  printf 'verified\n' >"$receipt_file" || exit 74
  verified_all=1
  echo 'codex-login-status=verified'
else
{{ProviderSignInScriptFragments.RecordPendingNativeInstall}}
  echo 'codex-login-status=installed-awaiting-runner'
fi
""";
}
