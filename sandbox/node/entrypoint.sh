#!/bin/bash
# Sandbox machine start-up. The client creates the SSH key pair in the shared /keys volume; hosts trust it.
set -euo pipefail
role="${FLOCK_SANDBOX_ROLE:?set FLOCK_SANDBOX_ROLE to host or client}"
name="${FLOCK_SANDBOX_NAME:-$role}"
echo "$name" > /etc/flock-sandbox-name   # tests read this: SSH sessions do not see container env vars

case "$role" in
host)
  ssh-keygen -A >/dev/null
  echo "[$name] waiting for the client key"
  for _ in $(seq 1 300); do [ -s /keys/id_ed25519.pub ] && break; sleep 0.2; done
  install -d -m 700 -o dev -g dev /home/dev/.ssh
  install -m 600 -o dev -g dev /keys/id_ed25519.pub /home/dev/.ssh/authorized_keys
  install -d -m 777 /shared
  echo "[$name] sshd listening on :22"
  exec /usr/sbin/sshd -D -e
  ;;
client)
  if [ ! -s /keys/id_ed25519 ]; then
    ssh-keygen -q -t ed25519 -N '' -C flock-sandbox -f /keys/id_ed25519
  fi
  chmod 644 /keys/id_ed25519.pub
  install -d -m 700 -o dev -g dev /home/dev/.ssh /home/dev/.config /home/dev/.config/flock
  install -m 600 -o dev -g dev /keys/id_ed25519 /home/dev/.ssh/id_ed25519
  install -m 644 -o dev -g dev /src/hosts.json /home/dev/.config/flock/hosts.json

  for h in ${FLOCK_SANDBOX_HOSTS:-host-a host-b}; do
    echo "[client] waiting for $h:22"
    for _ in $(seq 1 300); do ssh-keyscan -T 2 "$h" 2>/dev/null | grep -q ed25519 && break; sleep 0.5; done
    ssh-keyscan -T 2 "$h" 2>/dev/null >> /home/dev/.ssh/known_hosts
  done
  chown dev:dev /home/dev/.ssh/known_hosts

  # A fresh copy of the sample repository, as a git repo with one commit.
  rm -rf /work/sample
  install -d -o dev -g dev /work
  cp -r /src/sample /work/sample
  chown -R dev:dev /work
  su dev -c 'cd /work/sample && git init -q -b main && git config user.name "Sandbox Dev" && git config user.email dev@sandbox.invalid && git add -A && git commit -qm "Sample repository"'

  printf '#!/bin/sh\nexec dotnet /opt/flock/Flock.dll "$@"\n' > /usr/local/bin/fl && chmod +x /usr/local/bin/fl
  echo "[client] ready: flock ui on :5180"
  exec su dev -c 'cd /work/sample && exec dotnet /opt/flock/Flock.dll ui --lan --port 5180'
  ;;
*) echo "unknown role $role" >&2; exit 2 ;;
esac
