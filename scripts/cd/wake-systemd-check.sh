#!/usr/bin/env bash
# Disposable GitHub-hosted CI VM only. Never run on a DXP or existing CD host.
set -Eeuo pipefail
trap 'rc=$?; echo "::error::wake-systemd-check failed at line $LINENO (exit $rc)"; sudo systemctl status sem-cd-wake.service sem-cd-wake.path --no-pager -l || true; sudo journalctl -u sem-cd-wake.service -n 20 --no-pager || true; exit "$rc"' ERR
[ "${CI:-}" = true ] && [ "${GITHUB_ACTIONS:-}" = true ] || { echo 'CI VM only' >&2; exit 1; }
for path in /opt/sem-cd /etc/sem-cd /etc/systemd/system/sem-cd.service /etc/systemd/system/sem-cd-wake.service /etc/systemd/system/sem-cd-wake.path /var/lib/sem-cd-wake /run/sem-cd-wake /run/sem-cd-wake-test-proof; do
  [ ! -e "$path" ] && [ ! -L "$path" ] || { echo 'Unexpected pre-existing CD path' >&2; exit 1; }
done
if getent passwd sem-cd-wake >/dev/null || getent group sem-cd-wake >/dev/null; then echo 'Unexpected existing user or group' >&2; exit 1; fi
cleanup() {
  sudo systemctl stop sem-cd-wake.path sem-cd-wake.service || true
  sudo rm -f /etc/systemd/system/sem-cd.service /etc/systemd/system/sem-cd-wake.service /etc/systemd/system/sem-cd-wake.path /run/sem-cd-wake-test-proof
  sudo rm -rf /opt/sem-cd /etc/sem-cd /var/lib/sem-cd-wake
  sudo userdel sem-cd-wake || true
  sudo systemctl daemon-reload
}
trap cleanup EXIT
sudo useradd --system --user-group --no-create-home sem-cd-wake
sudo install -d -m 0755 /opt/sem-cd
sudo install -d -m 0700 /etc/sem-cd
sudo install -m 0644 scripts/cd/wake_listener.py scripts/cd/wake_protocol.py /opt/sem-cd/
printf '%064d\n' 0 | sudo tee /etc/sem-cd/wake-key >/dev/null
sudo chmod 0600 /etc/sem-cd/wake-key
printf 'SEM_WAKE_LISTEN=127.0.0.1\nSEM_WAKE_PORT=47659\n' | sudo tee /etc/sem-cd/wake-listen.conf >/dev/null
sudo install -m 0644 scripts/cd/sem-cd-wake.service scripts/cd/sem-cd-wake.path /etc/systemd/system/
sudo tee /etc/systemd/system/sem-cd.service >/dev/null <<'UNIT'
[Unit]
Description=Disposable fake updater for notification test
[Service]
Type=oneshot
ExecStart=/usr/bin/touch /run/sem-cd-wake-test-proof
UNIT
sudo systemctl daemon-reload
sudo systemd-analyze verify /etc/systemd/system/sem-cd-wake.service /etc/systemd/system/sem-cd-wake.path
sudo systemctl start sem-cd-wake.service
sudo systemctl start sem-cd-wake.path
python3 - <<'PY'
import http.client, socket, sys, time
# Type=simple only guarantees that the process has been started, not that it
# has bound the socket. Wait for readiness, but fail if it never becomes ready.
deadline = time.monotonic() + 10
while True:
    try:
        with socket.create_connection(('127.0.0.1', 47659), timeout=1):
            break
    except (ConnectionRefusedError, TimeoutError):
        if time.monotonic() >= deadline:
            raise RuntimeError('listener did not become ready within 10 seconds')
        time.sleep(0.1)
sys.path.insert(0, 'scripts/cd')
from wake_protocol import make_message
body, sig = make_message('0' * 64)
def post(signature):
    conn = http.client.HTTPConnection('127.0.0.1', 47659, timeout=5)
    conn.request('POST', '/wake', body, {'X-SEM-Signature': signature})
    result = conn.getresponse().status
    conn.close()
    return result
assert post('1' * 64) == 403
assert post(sig) == 202
assert post(sig) == 409
PY
for i in {1..30}; do
  test -e /run/sem-cd-wake-test-proof && exit 0
  sleep 1
done
echo 'Wake notification did not activate fake service' >&2
exit 1
