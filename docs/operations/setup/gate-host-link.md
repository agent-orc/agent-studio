# Gate host reverse SSH link

The gate host (KORI) runs `studio-gate-link.service` as `agent`. It connects to
the Studio server (runner-01) as `studio-tunnel` and requests a reverse
forward from `172.30.83.1:12222` on the server to `127.0.0.1:2222` on KORI.
The service retries every ten seconds and uses SSH keepalives.

On the server, `60-studio-tunnel.conf` restricts the tunnel account to remote
TCP forwarding on the specified listen address and port, with X11 and agent
forwarding disabled and SSH client keepalives set to 30 seconds and three
missed replies. The `studio-tunnel-reaper.timer` runs every minute as root.
Its service uses TCP receive ages from `ss` on the SSH transport sockets
(server port 22). When `lastrcv` exceeds 120000 ms, it sends TERM to the
session's privileged SSH monitor and logs the peer and receive age in milliseconds
in the service journal. The gate host can then bind the reverse port again.

## Install

Installation on either host requires the Owner's approval. Use the same
repository revision on both hosts. The setup script renders the named files
under `/etc/ssh/sshd_config.d/`, `/etc/systemd/system/` and
`/usr/local/sbin/studio-tunnel-reaper`. It can be rerun and has a `--root DIR`
option for rendering into a temporary directory. Service activation and the
existing account and keys are managed by the operator.

### Studio server

Ensure OpenSSH serves port 22, includes `/etc/ssh/sshd_config.d/*.conf`,
and has the `studio-tunnel` account with the gate host's public key in its
`~/.ssh/authorized_keys`. For a new installation, provision that dedicated
account with a non-login shell and install the public key with the account
as owner, directory mode 0700 and file mode 0600. The private key stays on KORI.
The listen address must exist on the server.

From the repository on the server, run:

```sh
sudo sh scripts/gate-link-setup.sh server
sudo sshd -t
sudo systemctl reload ssh.service
sudo systemctl daemon-reload
sudo systemctl enable --now studio-tunnel-reaper.timer
```

On distributions that name the SSH service `sshd.service`, use that name
for the reload. Verify the effective restriction for the tunnel user with
`sudo sshd -T -C user=studio-tunnel,host=localhost,addr=127.0.0.1`.

### Gate host

Ensure the local target is listening at `127.0.0.1:2222`, the gate account
owns its private key at `/home/agent/.ssh/studio-tunnel` (mode 0600), and its
known hosts file contains the verified server host key.

Replace `<server-host>` with the server hostname or IPv4 address.

```sh
sudo sh scripts/gate-link-setup.sh gate-host --server-host '<server-host>'
sudo systemctl daemon-reload
sudo systemctl enable studio-gate-link.service
sudo systemctl restart studio-gate-link.service
```

Use `--listen-address` (IPv4) and `--listen-port` on both hosts to override
the default server endpoint. The gate-host mode also accepts `--target-port`,
`--key-path` (absolute path without spaces) and `--user` to override the
local port, key and systemd service account.

## Check

On the server:

```sh
sudo ss -tlnp | grep 12222
sudo systemctl list-timers studio-tunnel-reaper.timer
sudo journalctl -u studio-tunnel-reaper.service
```

On the gate host:

```sh
sudo journalctl -u studio-gate-link
```

For a render-only check from a checkout, run
`sh scripts/test-gate-link-setup.sh`.

## Incident on 21 December 2026

KORI lost internet connectivity from 07:31:30 UTC until about 07:38 UTC and
reconnected with a different public IP, while the old SSH session still held
the reverse port at 07:43 UTC with a receive age of 687 seconds.
The gate host restarted the tunnel 95 times with remote port forwarding
failures, despite effective server keepalive settings of 30 seconds and three
missed replies, likely because repeated gate connections kept the session busy.
An operator terminated the old session at 07:43 UTC and the tunnel recovered
within seconds.
