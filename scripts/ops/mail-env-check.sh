#!/usr/bin/env bash
# メール送信設定の「環境変数廃止（T31）」の事前確認（設計 MAIL-SETTINGS-REWORK-DESIGN 5.3 の1）を、配置先のホストで1回で行う補助。
# 読むのは docker のコンテナの起動ログにある固定語 SEM_MAIL_ENV_RETIRED／SEM_MAIL_ENV_IGNORED／SEM_MAIL_ENV_IN_USE だけ。値（ホスト・パスワード・宛先）は読まない・出さない。何も変更しない。
#
# 使い方（SEMを動かしているホストで）:
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/mail-env-check.sh | bash
#   コンテナ名が分かる場合: ... | bash -s -- <コンテナ名>
set -uo pipefail
command -v docker >/dev/null 2>&1 || { echo "NG  docker が見つかりません（SEMを動かしているホストで実行してください）"; exit 2; }
if [ $# -ge 1 ]; then names="$1"; else names="$(docker ps --format '{{.Names}}' 2>/dev/null | grep -i 'sem' || true)"; fi
[ -n "$names" ] || { echo "NG  名前に sem を含む稼働中のコンテナがありません。コンテナ名を引数で渡してください"; exit 2; }
rc=0
for n in $names; do
  logs="$(docker logs "$n" 2>&1 | grep -o 'SEM_MAIL_ENV_RETIRED\|SEM_MAIL_ENV_IGNORED\|SEM_MAIL_ENV_IN_USE' | tail -n 1 || true)"
  case "$logs" in
    SEM_MAIL_ENV_RETIRED) echo "OK  $n: 環境変数 SEM_MAIL_* は読まれていません（送信はDBの設定だけ）。配置から削除してよい状態" ;;
    SEM_MAIL_ENV_IGNORED) echo "OK  $n: DBの設定で動作中（環境変数は使われていません。削除してよい状態）" ;;
    SEM_MAIL_ENV_IN_USE) echo "NG  $n: 環境変数で動作中です。先に管理画面でDBの設定を保存・承認・有効化してから、再起動して再実行してください"; rc=1 ;;
    *) echo "??  $n: 固定語が起動ログに見つかりません（ログが古い・メール設定なし・認証モードでない可能性。再起動後に再実行してください）"; rc=1 ;;
  esac
done
echo
echo "結果の返し方: 上の行をそのまま（コンテナ名を伏せてよい）返信してください。値は含まれません。"
exit $rc
