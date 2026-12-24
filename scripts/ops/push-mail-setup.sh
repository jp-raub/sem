#!/usr/bin/env bash
# Push（VAPID）と メール（SMTP）の実配置を、手元で1回で整えて確かめる補助。
# 値（秘密鍵・パスワード・ホスト・宛先）は画面にもログにも出さない。出すのは OK/NG の固定語と、公開鍵だけ。
#
#   vapid <保存先ディレクトリ>   VAPID鍵を作る（秘密鍵は0600。既にあれば何もしない）。公開鍵と、配置先へ入れる2行を出す
#   check                         このシェルの SEM_PUSH_* の環境変数を読み、形・鍵の一致を確かめる（メールは画面で設定するため対象外）
#   live                          NASで動いているSEMのコンテナの設定を docker inspect で読み取り、Pushの3項目が設定されているかを確かめる
#                                 （export 不要・読み取りだけ・値は表示しない。docker が使える権限で：sudo bash -s -- live）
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
  if [ -z "$pub$priv$sub" ]; then
    bad "このシェルでは3つとも未設定です（Pushは何も送りません）"
    echo "    ※これは、いま実行しているシェルの環境変数が空という意味です。NASで動いているSEMの設定は読んでいません。"
    echo "    ※動いているSEMの設定を確かめるには、export せずに次を実行します: ... | sudo bash -s -- live"
    return
  fi
  [ -n "$pub" ] && [ -n "$priv" ] && [ -n "$sub" ] || { bad "3つのうち一部だけの設定です（起動を拒否されます）"; return; }
  [[ "$pub" =~ ^[A-Za-z0-9_-]{87}$ ]] && ok "公開鍵: 形は87文字のbase64url" || bad "公開鍵: 87文字のbase64urlではありません"
  [[ "$sub" =~ ^(mailto:[^[:space:]]+@[^[:space:]]+|https://[^[:space:]]+)$ ]] && ok "subject: 形は正しい" || bad "subject: mailto:… か https://… ではありません"
  if check_file_private "秘密鍵ファイル" "$priv"; then
    local size; size="$(wc -c <"$priv")"
    [ "$size" -le 4096 ] && ok "秘密鍵ファイル: 4KB以下" || bad "秘密鍵ファイル: 4KBを超えています"
    if [ "$(pub_from_private "$priv")" = "$pub" ]; then ok "公開鍵と秘密鍵が一致"; else bad "公開鍵と秘密鍵が一致しません（送信時にNotConfiguredになります）"; fi
  fi
}

# 動いているSEMコンテナの Config.Env を読む（docker inspect だけ。exec・変更なし）。値は出さず、設定あり／なしと形の判定だけを出す。
cmd_live() {
  need "${CHECK_DOCKER:-docker}"
  local docker="${CHECK_DOCKER:-docker}" id found=() env
  while read -r id; do
    [ -n "$id" ] || continue
    [ "$("$docker" inspect -f '{{index .Config.Labels "org.opencontainers.image.source"}}' "$id" 2>/dev/null)" = "https://github.com/jp-raub/sem" ] && found+=("$id")
  done < <("$docker" ps -q 2>/dev/null)
  if [ "${#found[@]}" != 1 ]; then
    bad "稼働中のSEMコンテナを1つに特定できません（${#found[@]}件）。docker が使える権限（sudo）で実行してください"
    exit 2
  fi
  env="$("$docker" inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "${found[0]}" 2>/dev/null)"
  getv() { printf '%s\n' "$env" | grep -m1 "^$1=" | cut -d= -f2-; }
  echo "== 動いているSEMのPush（VAPID）設定（値は表示しません） =="
  local pub priv sub
  pub="$(getv SEM_PUSH_VAPID_PUBLIC_KEY)"; priv="$(getv SEM_PUSH_VAPID_PRIVATE_KEY_FILE)"; sub="$(getv SEM_PUSH_VAPID_SUBJECT)"
  [ -n "$pub" ] && ok "SEM_PUSH_VAPID_PUBLIC_KEY: 設定あり" || bad "SEM_PUSH_VAPID_PUBLIC_KEY: 未設定"
  [ -n "$priv" ] && ok "SEM_PUSH_VAPID_PRIVATE_KEY_FILE: 設定あり" || bad "SEM_PUSH_VAPID_PRIVATE_KEY_FILE: 未設定"
  [ -n "$sub" ] && ok "SEM_PUSH_VAPID_SUBJECT: 設定あり" || bad "SEM_PUSH_VAPID_SUBJECT: 未設定"
  if [ -n "$pub$priv$sub" ] && { [ -z "$pub" ] || [ -z "$priv" ] || [ -z "$sub" ]; }; then bad "3つのうち一部だけの設定です（起動を拒否されます）"; fi
  if [ -n "$pub" ]; then [[ "$pub" =~ ^[A-Za-z0-9_-]{87}$ ]] && ok "公開鍵: 形は87文字のbase64url" || bad "公開鍵: 87文字のbase64urlではありません"; fi
  if [ -n "$sub" ]; then [[ "$sub" =~ ^(mailto:[^[:space:]]+@[^[:space:]]+|https://[^[:space:]]+)$ ]] && ok "subject: 形は正しい" || bad "subject: mailto:… か https://… ではありません"; fi
  if [ -n "$priv" ]; then
    # 秘密鍵ファイルのコンテナ内のパスを、マウント元（ホスト側）へ対応づけて、読めれば公開鍵との一致を見る。
    local host="" dest src
    while IFS='|' read -r dest src; do
      [ -n "$dest" ] || continue
      case "$priv" in "$dest"/*) host="$src${priv#"$dest"}" ;; "$dest") host="$src" ;; esac
    done < <("$docker" inspect -f '{{range .Mounts}}{{.Destination}}|{{.Source}}{{println}}{{end}}' "${found[0]}" 2>/dev/null)
    if [ -z "$host" ]; then echo "INFO 秘密鍵ファイルは、ホストからマウントされた場所にありません（コンテナ内の鍵ファイルは、ここでは確かめません）"
    elif [ ! -r "$host" ]; then echo "INFO 秘密鍵ファイルを、このユーザーでは読めません（sudo で実行すると、公開鍵との一致まで確かめます）"
    else
      case "$(mode_of "$host")" in 600|400) ok "秘密鍵ファイル: 権限は所有者のみ" ;; *) bad "秘密鍵ファイル: 権限が広すぎます" ;; esac
      [ "$(pub_from_private "$host")" = "$pub" ] && ok "公開鍵と秘密鍵が一致" || bad "公開鍵と秘密鍵が一致しません（送信時にNotConfiguredになります）"
    fi
  fi
  echo "（この確認は設定の有無と形です。実際に端末へ届くかは、アプリの画面のテスト通知で確かめます）"
}

check_mail() {
  echo "== メール（SMTP） =="
  echo "SKIP メールの送信設定は管理画面（DBの有効設定）で行います。環境変数 SEM_MAIL_* は読まれないため、この検査の対象外です"
}

case "${1:-}" in
  vapid) shift; cmd_vapid "$@" ;;
  check) need openssl; check_push; check_mail; echo; [ $ng -eq 0 ] && echo "結果: すべてOK（送信そのものは未確認）" || echo "結果: NGがあります"; exit $ng ;;
  live) need openssl; cmd_live; echo; [ $ng -eq 0 ] && echo "結果: すべてOK（送信そのものは未確認）" || echo "結果: NGがあります"; exit $ng ;;
  *) echo "使い方: $0 vapid <ディレクトリ> | check | live" >&2; exit 2 ;;
esac
