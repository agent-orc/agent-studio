namespace AgentStudio.Management;

// Shared SSH script fragments retain their positions in each provider's script.
internal static class ProviderSignInScriptFragments
{
    internal const string PrepareReceiptPath = """
journaled=1
if [[ -z "$operation_id" ]]; then
  journaled=0
  operation_id="local_$(tr -d '-' </proc/sys/kernel/random/uuid)"
fi
if [[ -n "$operation_id" ]]; then
  receipt_dir="$HOME/.local/state/agent-studio/provider-renewal"
  mkdir -p "$receipt_dir"
  chmod 0700 "$receipt_dir"
  receipt_file="$receipt_dir/$operation_id"
""";

    internal const string RestartRunnerUnitsAfterRollback = """
  if (( rollback_ok )); then
    for unit in agent-host.service agent-runner.service agent-runner-review.service; do
      sudo -n systemctl cat "$unit" >/dev/null 2>&1 || continue
      if [[ "$unit" == agent-runner-review.service ]]; then
        sudo -n /usr/local/sbin/agent-runner-deploy restart-review || rollback_ok=0
      else
        sudo -n systemctl restart "$unit" || rollback_ok=0
      fi
      pid=$(sudo -n systemctl show --property=MainPID --value "$unit")
      [[ "$pid" =~ ^[1-9][0-9]*$ ]] || rollback_ok=0
      if (( rollback_ok )) && ! sudo -n bash -c '
""";

    internal const string RestartRunnerForVerification = """
  if [[ "$unit" == agent-runner-review.service ]]; then
    sudo -n /usr/local/sbin/agent-runner-deploy restart-review || exit 44
  else
    sudo -n systemctl restart "$unit" || exit 44
  fi
  pid=$(sudo -n systemctl show --property=MainPID --value "$unit")
  [[ "$pid" =~ ^[1-9][0-9]*$ ]] || exit 44
  if ! sudo -n bash -c '
""";

    internal const string RecordPendingNativeInstall = """
  if (( ! journaled )); then exit 45; fi
  printf 'installed-awaiting-runner\n%s\n%s\n%s\n%s\n' \
    "$rollback_store" "$new_store_digest" "$published_generation" "$had_prior_store" >"$receipt_file" || exit 74
  if ! sudo -n systemctl cat agent-host.service >/dev/null 2>&1 \
      && ! sudo -n systemctl cat agent-runner.service >/dev/null 2>&1; then
    printf 'pending=coding-runner\n' >>"$receipt_file" || exit 74
  fi
  if ! sudo -n systemctl cat agent-runner-review.service >/dev/null 2>&1; then
    printf 'pending=agent-runner-review.service\n' >>"$receipt_file" || exit 74
  fi
""";
}
