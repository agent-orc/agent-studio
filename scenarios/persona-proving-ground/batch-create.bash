# Source in the operator shell to use the scenario's batch spelling.
function studio-op {
  if [[ ${1-} == create && ${2-} == --batch ]]; then
    shift 2
    command studio-op create "$@"
  else
    command studio-op "$@"
  fi
}
