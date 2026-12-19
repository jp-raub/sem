#!/usr/bin/env bash
# Push（VAPID）と メール（SMTP）の実配置を、手元で1回で整えて確かめる補助。
# 値（秘密鍵・パスワード・ホスト・宛先）は画面にもログにも出さない。出すのは OK/NG の固定語と、公開鍵だけ。
#
#   vapid <保存先ディレクトリ>   VAPID鍵を作る（秘密鍵は0600。既にあれば何もしない）。公開鍵と、配置先へ入れる2行を出す
#   check                         SEM_PUSH_* と SEM_MAIL_* の環境変数を読み、形・鍵の一致・SMTPへのTLS接続を確かめる
#
# 使い方（リポジトリを取らずに1回だけ実行する場合）:
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/push-mail-setup.sh | bash -s -- vapid "$HOME/sem-secrets"
#   （その後、配置先と同じ環境変数を export してから）
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/push-mail-setup.sh | bash -s -- check
set -uo pipefail

ng=0
ok() { printf 'OK  %s\n' "$1"; }
bad() { printf 'NG  %s\n' "$1"; ng=1; }
need() { command -v "$1" >/dev/null 2>&1 || { bad "コマンド $1 が見つかりません"; exit 2; }; }

pub_from_private() { # PKCS#8 PEM -> base64url(65バイトの非圧縮公開点)
  openssl pkey -in "$1" -pubout -outform DER 2>/dev/null | tail -c 65 | base64 -w0 | tr '+/' '-_' | tr -d '='
}

mode_of() { stat -c '%a' "$1" 2>/dev/null || stat -f '%Lp' "$1" 2>/dev/null; }

cmd_vapid() {
  need openssl
  local dir="${1:-}"
  [ -n "$dir" ] || { echo "使い方: vapid <保存先ディレクトリ>" >&2; exit 2; }
  umask 077
  mkdir -p "$dir" && chmod 700 "$dir" || { bad "保存先を作れません"; exit 1; }
  local priv="$dir/vapid-private.pem"
  if [ -e "$priv" ]; then
    bad "vapid-private.pem は既にあります。上書きしません（作り直すと既存の購読が無効になります）"
    exit 1
  fi
  local tmp; tmp="$(mktemp "$dir/.vapid-ec.XXXXXX")" || exit 1
  openssl ecparam -name prime256v1 -genkey -noout -out "$tmp" 2>/dev/null \
    && openssl pkcs8 -topk8 -nocrypt -in "$tmp" -out "$priv" 2>/dev/null
  local rc=$?
  rm -f "$tmp"
  [ $rc -eq 0 ] && [ -s "$priv" ] || { rm -f "$priv"; bad "鍵を作れませんでした"; exit 1; }
  chmod 600 "$priv"
  local abs; abs="$(cd "$dir" && pwd)/vapid-private.pem"
  ok "秘密鍵を作りました（0600）。中身は表示しません。バックアップはパスワード管理など別経路で"
  echo
  echo "# 配置先の設定へ入れる（SEM_PUSH_VAPID_SUBJECT は mailto:連絡先 か https://自サイトURL に置き換える）"
  echo "SEM_PUSH_VAPID_PUBLIC_KEY=$(pub_from_private "$priv")"
  echo "SEM_PUSH_VAPID_PRIVATE_KEY_FILE=$abs"
  echo "SEM_PUSH_VAPID_SUBJECT=mailto:（運用者の連絡先）"
}

check_file_private() { # $1=名前 $2=パス
  local name="$1" path="$2"
  if [ ! -f "$path" ]; then bad "$name: ファイルが無い、または絶対パスではありません"; return 1; fi
  if [ ! -r "$path" ]; then bad "$name: 読めません"; return 1; fi
  case "$(mode_of "$path")" in
    600|400) ok "$name: 権限は所有者のみ" ;;
    *) bad "$name: 権限が広すぎます（chmod 600 にしてください）" ;;
  esac
  [ -s "$path" ] && ok "$name: 空ではない" || { bad "$name: 空です"; return 1; }
  return 0
}

check_push() {
  echo "== Push（VAPID） =="
  local pub="${SEM_PUSH_VAPID_PUBLIC_KEY:-}" priv="${SEM_PUSH_VAPID_PRIVATE_KEY_FILE:-}" sub="${SEM_PUSH_VAPID_SUBJECT:-}"
  if [ -z "$pub$priv$sub" ]; then bad "3つとも未設定です（Pushは何も送りません）"; return; fi
  [ -n "$pub" ] && [ -n "$priv" ] && [ -n "$sub" ] || { bad "3つのうち一部だけの設定です（起動を拒否されます）"; return; }
  [[ "$pub" =~ ^[A-Za-z0-9_-]{87}$ ]] && ok "公開鍵: 形は87文字のbase64url" || bad "公開鍵: 87文字のbase64urlではありません"
  [[ "$sub" =~ ^(mailto:[^[:space:]]+@[^[:space:]]+|https://[^[:space:]]+)$ ]] && ok "subject: 形は正しい" || bad "subject: mailto:… か https://… ではありません"
  if check_file_private "秘密鍵ファイル" "$priv"; then
    local size; size="$(wc -c <"$priv")"
    [ "$size" -le 4096 ] && ok "秘密鍵ファイル: 4KB以下" || bad "秘密鍵ファイル: 4KBを超えています"
    if [ "$(pub_from_private "$priv")" = "$pub" ]; then ok "公開鍵と秘密鍵が一致"; else bad "公開鍵と秘密鍵が一致しません（送信時にNotConfiguredになります）"; fi
  fi
}

check_mail() {
  echo "== メール（SMTP） =="
  local host="${SEM_MAIL_SMTP_HOST:-}" from="${SEM_MAIL_FROM:-}" port="${SEM_MAIL_SMTP_PORT:-587}"
  local sec="${SEM_MAIL_SMTP_SECURITY:-StartTls}" user="${SEM_MAIL_SMTP_USERNAME:-}" pwf="${SEM_MAIL_SMTP_PASSWORD_FILE:-}"
  if [ -z "$host$from$user$pwf${SEM_MAIL_SMTP_PORT:-}${SEM_MAIL_SMTP_SECURITY:-}" ]; then
    echo "SKIP 環境変数は未設定です。メール設定を画面（DBの有効設定）で入れている場合は、この検査は対象外です"; return
  fi
  [ -n "$host" ] && [ -n "$from" ] || { bad "SEM_MAIL_SMTP_HOST と SEM_MAIL_FROM は必須です"; return; }
  local re_from='^[^[:space:]<>@]+@[^[:space:]<>@]+$'
  [[ "$from" =~ $re_from ]] && ok "差出人: 形は正しい（表示名なし）" || bad "差出人: 表示名なしのアドレスにしてください"
  [[ "$port" =~ ^[0-9]+$ ]] && [ "$port" -ge 1 ] && [ "$port" -le 65535 ] && ok "ポート: 形は正しい" || bad "ポート: 1〜65535の数字ではありません"
  case "$sec" in StartTls|SslOnConnect) ok "接続方式: $sec" ;; *) bad "接続方式: StartTls か SslOnConnect だけです（平文は指定できません）" ;; esac
  if [ -n "$user$pwf" ]; then
    [ -n "$user" ] && [ -n "$pwf" ] || bad "ユーザー名とパスワードファイルは両方指定します"
    [ -n "$pwf" ] && check_file_private "パスワードファイル" "$pwf"
  fi
  need openssl
  local out rc
  if [ "$sec" = "SslOnConnect" ]; then
    out="$(echo QUIT | timeout 15 openssl s_client -connect "$host:$port" -verify_return_error -verify_hostname "$host" -quiet 2>&1)"; rc=$?
  else
    out="$(echo QUIT | timeout 15 openssl s_client -starttls smtp -connect "$host:$port" -verify_return_error -verify_hostname "$host" -quiet 2>&1)"; rc=$?
  fi
  if [ $rc -eq 0 ] && ! grep -qi 'verify error' <<<"$out"; then
    ok "SMTPへのTLS接続と証明書の検証に成功（認証・送信は試していません）"
  else
    bad "SMTPへのTLS接続または証明書の検証に失敗しました（ホスト・ポート・接続方式を確認。到達できない場所で実行していないかも確認）"
  fi
}

case "${1:-}" in
  vapid) shift; cmd_vapid "$@" ;;
  check) need openssl; check_push; check_mail; echo; [ $ng -eq 0 ] && echo "結果: すべてOK（送信そのものは未確認）" || echo "結果: NGがあります"; exit $ng ;;
  *) echo "使い方: $0 vapid <ディレクトリ> | check" >&2; exit 2 ;;
esac
