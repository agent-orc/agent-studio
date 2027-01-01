#!/bin/sh
set -eu

# Read a process snapshot followed by one-line ss records. Map the SSH
# transport socket owner (monitor or session child) to its root monitor.
# The caller filters sockets to the SSH server port, excluding forwarded traffic.
select_stale_sessions() {
    awk '
        /^--sockets--$/ { sockets = 1; next }
        !sockets {
            if ($3 == 0 && $4 ~ /^sshd(-session)?:$/ &&
                $5 == "studio-tunnel" && $6 == "[priv]" && NF == 6)
                monitors[$1] = 1
            if ($4 ~ /^sshd(-session)?:$/ && $5 ~ /^studio-tunnel(@notty)?$/)
                parents[$1] = $2
            next
        }
        $1 == "ESTAB" {
            if (!match($0, /lastrcv:[0-9]+/)) next
            age = substr($0, RSTART + 8, RLENGTH - 8) + 0
            if (age <= 120000) next
            peer = $5
            owners = $0
            while (match(owners, /pid=[0-9]+/)) {
                pid = substr(owners, RSTART + 4, RLENGTH - 4)
                monitor = (pid in monitors) ? pid : parents[pid]
                if (monitor in monitors && !(monitor in reported)) {
                    print monitor, peer, age
                    reported[monitor] = 1
                }
                owners = substr(owners, RSTART + RLENGTH)
            }
        }
    '
}

# A decision-only entry point also permits fixture tests without root or ss.
if [ "${1:-}" = --select-stale ]; then
    select_stale_sessions
    exit
fi

processes=$(ps -eo pid=,ppid=,uid=,args=)
sockets=$(ss -tnoipOH '( sport = :22 )')
stale=$(printf '%s\n--sockets--\n%s\n' "$processes" "$sockets" | select_stale_sessions)

[ -n "$stale" ] || exit 0
result=0
while read -r pid peer age; do
    # Recheck the process identity in case the session closed during the scan.
    if ps -p "$pid" -o uid=,args= | awk '
        $1 == 0 && $2 ~ /^sshd(-session)?:$/ &&
        $3 == "studio-tunnel" && $4 == "[priv]" && NF == 4 { found = 1 }
        END { exit !found }
    '; then
        if kill -TERM "$pid"; then
            printf 'Ended stale studio-tunnel session pid=%s peer=%s lastrcv_ms=%s\n' "$pid" "$peer" "$age"
        else
            result=1
        fi
    fi
done <<SESSIONS
$stale
SESSIONS
exit "$result"
