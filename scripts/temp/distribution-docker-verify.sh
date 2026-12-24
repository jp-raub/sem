#!/usr/bin/env bash
# 合成データだけ。deploy/examples の2種のcomposeを実Dockerで起動し、直接TLS・信頼プロキシ・別volumeのバックアップ作成と復元を確かめる。
# 公開・push・外部メール・実鍵はしない。使い捨てのvolumeとネットワークだけを作り、最後に消す。
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
work=$(mktemp -d)
stage=start
trap 'rc=$?; if [ $rc -ne 0 ]; then echo "::error::distribution-docker-verify failed at: $stage"; for p in dvdirect dvproxy; do docker compose -p $p -f $work/$p.yaml logs --no-color --tail 40 2>&1 | sed "s/^/[$p] /" || true; done; fi; for p in dvdirect dvproxy; do docker compose -p $p -f $work/$p.yaml down -v >/dev/null 2>&1 || true; done; rm -rf "$work"; exit $rc' EXIT

stage="image build"
docker build -q -f "$root/deploy/Dockerfile" -t sem-dist:test "$root" >/dev/null

stage="synthetic cert"
mkdir -p "$work/certs"
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 2 -subj /CN=localhost \
  -addext "subjectAltName=DNS:localhost" -keyout "$work/certs/privkey.pem" -out "$work/certs/fullchain.pem" 2>/dev/null
chmod 644 "$work"/certs/*

mk() { # 例のimageと公開ホスト名だけを置き換える（それ以外は例のまま）
  sed -e 's#ghcr.io/jp-raub/sem@sha256:<digest>#sem-dist:test#' -e 's#https://<公開ホスト名>#https://localhost:18443#' -e 's#"443:8443"#"127.0.0.1:18443:8443"#' \
    -e 's#^\(\s*\)SEM_APPLICATION_MODE: authenticated#&\n\1SEM_SETUP_WEB: disabled#' \
    "$root/deploy/examples/compose.$1.yaml" > "$work/$2.yaml"
}
mk direct-tls dvdirect; mk trusted-proxy dvproxy
dc() { local p=$1; shift; docker compose -p "$p" -f "$work/$p.yaml" --project-directory "$work" "$@"; }

ready() { # $1=url（curl引数付き）
  local n; for n in $(seq 1 60); do curl -sf --max-time 3 "$@" >/dev/null 2>&1 && return 0; sleep 2; done; return 1
}

stage="direct: init-storage"
dc dvdirect run --rm --no-deps sem --host-operator init-storage --confirm 2>&1 | tail -2
stage="direct: backup volume ownership"
# 想定外の所有者なら、ここで分かる（イメージは /backup を作らない）。
docker run --rm -v dvdirect_sem-backup:/backup --entrypoint sh sem-dist:test -c 'stat -c "%U:%a" /backup' || true
stage="direct: up and TLS"
dc dvdirect up -d
ready --cacert "$work/certs/fullchain.pem" --resolve localhost:18443:127.0.0.1 https://localhost:18443/health/ready
for p in /health/live /api/version /; do
  [ "$(curl -s --max-time 5 -o /dev/null -w '%{http_code}' --cacert "$work/certs/fullchain.pem" --resolve localhost:18443:127.0.0.1 https://localhost:18443$p)" = 200 ]
done
[ "$(curl -sk --max-time 5 -o /dev/null -w '%{http_code}' https://127.0.0.1:18443/api/version)" = 400 ]
echo "direct TLS: 200 on health/version/top, wrong host 400: passed"

stage="direct: automatic backup (waits ~6 min after start)"
name=""
for n in $(seq 1 90); do
  name=$(docker run --rm -v dvdirect_sem-backup:/backup --entrypoint sh sem-dist:test -c 'for d in /backup/auto-*; do [ -f "$d/verified.json" ] && basename "$d"; done' 2>/dev/null | head -1 || true)
  [ -n "$name" ] && break; sleep 6
done
[ -n "$name" ] || { docker run --rm -v dvdirect_sem-backup:/backup --entrypoint sh sem-dist:test -c 'ls -la /backup; cat /backup/backup-status.json 2>/dev/null' || true; exit 1; }
echo "backup created in separate volume: $name"

stage="direct: restore"
dc dvdirect stop sem >/dev/null
dc dvdirect run --rm --no-deps sem --host-operator restore-backup --list 2>&1 | tail -3
dc dvdirect run --rm --no-deps sem --host-operator restore-backup --check "$name" 2>&1 | tail -2
dc dvdirect run --rm --no-deps sem --host-operator restore-backup --confirm "$name" 2>&1 | tail -3
dc dvdirect up -d
ready --cacert "$work/certs/fullchain.pem" --resolve localhost:18443:127.0.0.1 https://localhost:18443/health/ready
echo "restore then restart: passed"
dc dvdirect down -v >/dev/null

stage="proxy: init-storage and up"
dc dvproxy run --rm --no-deps sem --host-operator init-storage --confirm 2>&1 | tail -1
dc dvproxy up -d
net=dvproxy_edge
probe() { docker run --rm --network $net --entrypoint sh sem-dist:test -c "$1" ; }
# イメージにcurlが無いので、dotnetを使わず、同じネットワークのcurlイメージで確かめる
cprobe() { docker run --rm --network $net curlimages/curl:latest -s --max-time 5 -o /dev/null -w '%{http_code}' "$@"; }
for n in $(seq 1 60); do [ "$(cprobe http://sem:8080/health/ready || true)" = 200 ] && break; sleep 2; done
[ "$(cprobe http://sem:8080/health/ready)" = 200 ]
[ "$(cprobe -H 'Host: localhost:18443' http://sem:8080/api/version)" = 400 ]
[ "$(cprobe -H 'Host: localhost:18443' -H 'X-Forwarded-Proto: https' http://sem:8080/api/version)" = 200 ]
echo "trusted proxy (subnet from example): plain 400, forwarded-https 200: passed"
echo "distribution docker verification: passed"
