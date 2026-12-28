#!/usr/bin/env bash
# 配布イメージから使い捨てのSEMを1つ立ち上げ、初回設定をWebで最後まで通せるかを確かめるための補助（V8）。
# 本番には触れない：コンテナ sem-trial・volume sem-trial-data／sem-trial-certs・ポート 127.0.0.1:18443 だけを作る。
# 名前かポートが使用中なら、何も作らずに止まる。sem-cd・compose・本番のvolumeは読まない・止めない。
# 使い方: bash first-setup-trial.sh start|code|status|restart|down
#   start   イメージを取得して起動し、初期設定コードを表示する（環境変数 IMAGE で digest を指定できる）
#   code    最新の初期設定コードを表示する（30分で失効。起動のたびに作り直される）
#   status  起動状態・稼働確認（/health/ready）・初期設定の経過の固定語を表示する（コード・秘密は出さない）
#   restart コンテナを再起動し、稼働確認が通るまで待つ（再起動後も設定が残ることの確認用）
#   down    sem-trial のコンテナと2つのvolumeを削除する（使い終わったら別に実行する）
set -euo pipefail
NAME=sem-trial; DATA=sem-trial-data; CERTS=sem-trial-certs; PORT=18443
REPO=jp-raub/sem
D=docker
command -v docker >/dev/null || { echo 'docker が見つかりません。' >&2; exit 1; }
docker info >/dev/null 2>&1 || D='sudo docker'
dk() { $D "$@"; }
exists_container() { dk ps -a --format '{{.Names}}' | grep -qx "$NAME"; }
exists_volume() { dk volume ls -q | grep -qx "$1"; }
setup_code() { dk logs "$NAME" 2>&1 | grep -o 'SEM_SETUP_CODE code=[0-9A-Z-]*' | tail -1 | sed 's/.*code=//'; }
ready_code() { curl -sk -m 5 -o /dev/null -w '%{http_code}' "https://127.0.0.1:$PORT/health/ready" 2>/dev/null || true; }
wait_ready() { local n; for n in $(seq 1 60); do [ "$(ready_code)" = 200 ] && return 0; sleep 2; done; return 1; }

cmd_start() {
  exists_container && { echo "既に $NAME があります。先に down で片付けてください（何も変更していません）。" >&2; exit 1; }
  for v in "$DATA" "$CERTS"; do exists_volume "$v" && { echo "既に volume $v があります。先に down で片付けてください（何も変更していません）。" >&2; exit 1; }; done
  if dk ps --format '{{.Ports}}' | grep -q ":$PORT->"; then echo "ポート $PORT は別のコンテナが使用中です（何も変更していません）。" >&2; exit 1; fi
  if (exec 3<>"/dev/tcp/127.0.0.1/$PORT") 2>/dev/null; then echo "ポート $PORT は使用中です（何も変更していません）。" >&2; exit 1; fi
  local image=${IMAGE:-}
  if [ -z "$image" ]; then
    local url; url=$(curl -fsS -m 30 "https://api.github.com/repos/$REPO/releases?per_page=5" | grep -o 'https://[^"]*/candidate.json' | head -1)
    [ -n "$url" ] || { echo '公開された最新の版を取得できませんでした（GitHubのAPI制限の可能性。しばらくして再実行するか、IMAGE=… を指定）。' >&2; exit 1; }
    image=$(curl -fsSL -m 30 "$url" | sed -n 's/.*"image": *"\([^"]*\)".*/\1/p' | head -1)
  fi
  [[ "$image" =~ ^ghcr\.io/jp-raub/sem@sha256:[0-9a-f]{64}$ ]] || { echo '版（イメージのdigest）の形が想定と違うため止めます。' >&2; exit 1; }
  echo "使う版: $image"
  dk pull -q "$image" >/dev/null
  local tmp; tmp=$(mktemp -d)
  cleanup_fail() { rc=$?; if [ $rc -ne 0 ]; then dk rm -f "$NAME" >/dev/null 2>&1 || true; dk volume rm "$DATA" "$CERTS" >/dev/null 2>&1 || true; echo '失敗したので、作りかけのものを片付けました。' >&2; fi; rm -rf "$tmp"; }
  trap cleanup_fail EXIT
  # 使い捨ての自己署名証明書（localhost 用。3日で失効）。ホストにopensslが無ければ、短命のコンテナで作る。
  printf '[req]\ndistinguished_name=dn\nx509_extensions=v3\nprompt=no\n[dn]\nCN=localhost\n[v3]\nsubjectAltName=DNS:localhost,IP:127.0.0.1\n' > "$tmp/o.cnf"
  if command -v openssl >/dev/null; then
    openssl req -x509 -newkey rsa:2048 -nodes -days 3 -config "$tmp/o.cnf" -keyout "$tmp/privkey.pem" -out "$tmp/fullchain.pem" >/dev/null 2>&1
  else
    dk run --rm -v "$tmp:/w" --entrypoint openssl alpine/openssl req -x509 -newkey rsa:2048 -nodes -days 3 -config /w/o.cnf -keyout /w/privkey.pem -out /w/fullchain.pem >/dev/null 2>&1
  fi
  dk volume create "$DATA" >/dev/null; dk volume create "$CERTS" >/dev/null
  dk run --rm --user 0 --entrypoint sh -v "$CERTS:/certs" -v "$tmp:/src:ro" "$image" -c 'cp /src/fullchain.pem /src/privkey.pem /certs/ && chmod 644 /certs/fullchain.pem /certs/privkey.pem' >/dev/null
  dk run -d --name "$NAME" --cap-drop ALL --security-opt no-new-privileges -p "127.0.0.1:$PORT:8443" \
    -v "$DATA:/data" -v "$CERTS:/certs:ro" \
    -e SEM_APPLICATION_MODE=authenticated -e "SEM_AUTH_ORIGIN=https://localhost:$PORT" \
    -e SEM_AUTH_DATABASE=/data/db/sem.sqlite -e SEM_AUTH_KEYS_DIRECTORY=/data/keys -e SEM_AUTH_BACKUP_DIRECTORY=/data/backup \
    -e ASPNETCORE_URLS='https://+:8443' -e ASPNETCORE_Kestrel__Certificates__Default__Path=/certs/fullchain.pem \
    -e ASPNETCORE_Kestrel__Certificates__Default__KeyPath=/certs/privkey.pem "$image" >/dev/null
  local n code=''
  for n in $(seq 1 45); do
    code=$(setup_code || true); [ -n "$code" ] && break
    [ "$(dk inspect -f '{{.State.Running}}' "$NAME")" = true ] || { echo '起動に失敗しました。ログの末尾:' >&2; dk logs --tail 15 "$NAME" 2>&1 | grep -v SEM_SETUP_CODE >&2; exit 1; }
    sleep 2
  done
  [ -n "$code" ] || { echo '初期設定コードが出ませんでした。ログの末尾:' >&2; dk logs --tail 15 "$NAME" 2>&1 | grep -v SEM_SETUP_CODE >&2; exit 1; }
  trap - EXIT; rm -rf "$tmp"
  echo; echo "起動しました。初期設定コード: $code （30分有効・一回限り）"
  echo "ブラウザーで https://localhost:$PORT を開きます（証明書の警告は「詳細設定→進む」。このコンテナだけの使い捨て証明書です）。"
  echo "NASへ手元のPCから入るときは、別のコマンドプロンプトで『ssh -L $PORT:127.0.0.1:$PORT <今と同じ接続先>』を実行し、その間 https://localhost:$PORT を開きます。"
}
cmd_code() { exists_container || { echo "$NAME がありません。" >&2; exit 1; }; local c; c=$(setup_code || true); if [ -n "$c" ]; then echo "初期設定コード: $c （起動から30分で失効。失効したら画面の『新しいコードを発行』か restart）"; else echo 'コードの行がありません（初期設定がすでに終わった可能性。status を見てください）。'; fi; }
cmd_status() {
  exists_container || { echo "$NAME がありません。" >&2; exit 1; }
  echo "コンテナ: $(dk inspect -f '{{.State.Status}}' "$NAME")  /health/ready: $(ready_code)"
  echo '初期設定の経過（固定語だけ。コード・メール・秘密は出しません）:'
  dk logs "$NAME" 2>&1 | grep -oE 'SEM_SETUP_[A-Z_]+( (stage|result|reason|mail)=[a-z-]+)?|SEM_PRODUCT_[A-Z_]+' | grep -v '^SEM_SETUP_CODE$' | uniq | tail -n 25
}
cmd_restart() { exists_container || { echo "$NAME がありません。" >&2; exit 1; }; dk restart "$NAME" >/dev/null; if wait_ready; then echo '再起動後、/health/ready は 200 です。'; else echo "再起動後、/health/ready は $(ready_code) です（まだ初期設定中なら正常。status を見てください）。"; fi; }
cmd_down() { dk rm -f "$NAME" >/dev/null 2>&1 || true; dk volume rm "$DATA" "$CERTS" >/dev/null 2>&1 || true; if exists_container || exists_volume "$DATA" || exists_volume "$CERTS"; then echo '一部が残っています。' >&2; exit 1; fi; echo "$NAME と volume を削除しました。"; }
case "${1:-}" in start) cmd_start;; code) cmd_code;; status) cmd_status;; restart) cmd_restart;; down) cmd_down;; *) echo '使い方: start|code|status|restart|down' >&2; exit 2;; esac
