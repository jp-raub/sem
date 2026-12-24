#!/usr/bin/env bash
# Push（VAPID）と メール（SMTP）の実配置を、手元で1回で整えて確かめる補助。
# 値（秘密鍵・パスワード・ホスト・宛先）は画面にもログにも出さない。出すのは OK/NG の固定語と、公開鍵だけ。
#
#   vapid <保存先ディレクトリ>   VAPID鍵を作る（秘密鍵は0600。既にあれば何もしない）。公開鍵と、配置先へ入れる2行を出す
#   check                         このシェルの SEM_PUSH_* の環境変数を読み、形・鍵の一致を確かめる（メールは画面で設定するため対象外）
#   key-perms [--apply]           秘密鍵ファイルの権限を安全に狭める。引数なしは確認だけ（変更しない）。--apply は読めることを確かめながら変更し、失敗したら元へ戻す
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
warn() { printf '注意 %s\n' "$1"; warns=$((warns + 1)); }
warns=0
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
    *) warn "$name: 権限が広すぎます（送信はできます。安全面の注意）" ;;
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

# 動いているSEMコンテナを1つだけ特定する（docker ps／inspect だけ）。結果は変数 sem_id へ。
find_sem() {
  local docker="${CHECK_DOCKER:-docker}" id found=()
  while read -r id; do
    [ -n "$id" ] || continue
    [ "$("$docker" inspect -f '{{index .Config.Labels "org.opencontainers.image.source"}}' "$id" 2>/dev/null)" = "https://github.com/jp-raub/sem" ] && found+=("$id")
  done < <("$docker" ps -q 2>/dev/null)
  if [ "${#found[@]}" != 1 ]; then
    bad "稼働中のSEMコンテナを1つに特定できません（${#found[@]}件）。docker が使える権限（sudo）で実行してください"
    exit 2
  fi
  sem_id="${found[0]}"
}

# コンテナ内の秘密鍵ファイルのパスを、マウント元（ホスト側）のパスへ対応づける（無ければ空）。
host_key_path() { # $1=コンテナ内のパス
  local docker="${CHECK_DOCKER:-docker}" dest src host=""
  while IFS='|' read -r dest src; do
    [ -n "$dest" ] || continue
    case "$1" in "$dest"/*) host="$src${1#"$dest"}" ;; "$dest") host="$src" ;; esac
  done < <("$docker" inspect -f '{{range .Mounts}}{{.Destination}}|{{.Source}}{{println}}{{end}}' "$sem_id" 2>/dev/null)
  printf '%s' "$host"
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
      case "$(mode_of "$host")" in 600|400) ok "秘密鍵ファイル: 権限は所有者のみ" ;; *) warn "秘密鍵ファイル: 権限が広すぎます（送信はできます。安全面の注意。狭める手順: ... | sudo bash -s -- key-perms）" ;; esac
      [ "$(pub_from_private "$host")" = "$pub" ] && ok "公開鍵と秘密鍵が一致" || bad "公開鍵と秘密鍵が一致しません（送信時にNotConfiguredになります）"
    fi
  fi
  echo "（この確認は設定の有無と形です。実際に端末へ届くかは、アプリの画面のテスト通知で確かめます）"
}

# 秘密鍵ファイルの権限を 600 へ狭める。コンテナの実行ユーザーが読めなくなるなら変更しない。
# 確認の読み取りは、同じイメージを同じユーザーで使い捨て起動し、ファイルを :ro で渡して test -r するだけ（動いているSEMには触れない）。
cmd_keyperms() {
  need "${CHECK_DOCKER:-docker}"
  local docker="${CHECK_DOCKER:-docker}" apply=0
  case "${1:-}" in "") ;; --apply) apply=1 ;; *) echo "使い方: key-perms [--apply]" >&2; exit 2 ;; esac
  find_sem
  local priv image user host mode owner ids cuid cgid ruser
  priv="$("$docker" inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$sem_id" 2>/dev/null | grep -m1 '^SEM_PUSH_VAPID_PRIVATE_KEY_FILE=' | cut -d= -f2-)"
  [ -n "$priv" ] || { bad "SEM_PUSH_VAPID_PRIVATE_KEY_FILE が設定されていません（先に live で確認してください）"; exit 2; }
  host="$(host_key_path "$priv")"
  [ -n "$host" ] && [ -f "$host" ] || { bad "秘密鍵ファイルを、ホスト側のマウント元から見つけられません（変更しません）"; exit 2; }
  image="$("$docker" inspect -f '{{.Image}}' "$sem_id" 2>/dev/null)"
  user="$("$docker" inspect -f '{{.Config.User}}' "$sem_id" 2>/dev/null)"
  mode="$(mode_of "$host")"; owner="$(stat -c '%u' "$host" 2>/dev/null || stat -f '%u' "$host" 2>/dev/null)"
  ruser=(); [ -n "$user" ] && ruser=(--user "$user")
  ids="$("$docker" run --rm "${ruser[@]}" --entrypoint /bin/sh "$image" -c 'id -u; id -g' 2>/dev/null | tr '\n' ' ')"
  cuid="${ids%% *}"; cgid="${ids##* }"; cgid="${cgid% }"
  [[ "$cuid" =~ ^[0-9]+$ ]] || { bad "コンテナの実行ユーザーのIDを確かめられません（変更しません）"; exit 2; }
  can_read() { "$docker" run --rm --user "$cuid:$cgid" --entrypoint /bin/sh -v "$host:/vapid-key:ro" "$image" -c 'test -r /vapid-key' >/dev/null 2>&1; }
  echo "== 秘密鍵ファイルの権限（値・パスは表示しません） =="
  echo "現在の権限: $mode"
  [ "$owner" = "$cuid" ] && echo "所有者: コンテナの実行ユーザーと同じ" || echo "所有者: コンテナの実行ユーザーと違う"
  if can_read; then ok "いまの状態で、コンテナの実行ユーザーはこのファイルを読めます"; else bad "いまの状態で、コンテナの実行ユーザーがこのファイルを読めません（権限を変える前の問題です。変更しません）"; exit 1; fi
  case "$mode" in 600|400) ok "権限はすでに所有者のみです。変更は不要です"; exit 0 ;; esac
  if [ "$(ls -ld "$host" 2>/dev/null | cut -c11)" = "+" ]; then echo "INFO ACL が付いています。権限の変更で挙動が読めないため、変更しません"; exit 3; fi
  if [ "$cuid" != "0" ] && [ "$owner" != "$cuid" ]; then
    echo "INFO 所有者がコンテナの実行ユーザーと違うため、600にするとSEMが鍵を読めなくなります。変更しません"; exit 3
  fi
  if [ $apply -eq 0 ]; then echo "確認だけです（変更していません）。600へ狭めても読めると見込まれます。変更するには: ... | sudo bash -s -- key-perms --apply"; exit 0; fi
  chmod 600 "$host" || { bad "chmod に失敗しました（変更されていません）"; exit 1; }
  if can_read; then ok "権限を $mode から 600 へ狭めました。コンテナの実行ユーザーは、変更後も読めます"; echo "（別の使い捨てコンテナでの確認です。動いているSEMが次に鍵を読むときの結果ではありません。V13のテスト通知で送信を確かめてください）"
  else
    chmod "$mode" "$host"; bad "変更後に読めなくなったため、元の権限 $mode へ戻しました"; exit 1
  fi
}

check_mail() {
  echo "== メール（SMTP） =="
  echo "SKIP メールの送信設定は管理画面（DBの有効設定）で行います。環境変数 SEM_MAIL_* は読まれないため、この検査の対象外です"
}

result_line() {
  if [ $ng -ne 0 ]; then echo "結果: NGがあります（送信に必要な設定の不備）"
  elif [ $warns -gt 0 ]; then echo "結果: 送信に必要な設定はOK。ただし安全面の注意が${warns}件あります（送信そのものは未確認）"
  else echo "結果: すべてOK（送信そのものは未確認）"; fi
}

case "${1:-}" in
  vapid) shift; cmd_vapid "$@" ;;
  check) need openssl; check_push; check_mail; echo; result_line; exit $ng ;;
  live) need openssl; cmd_live; echo; result_line; exit $ng ;;
  key-perms) shift; need openssl; cmd_keyperms "$@" ;;
  *) echo "使い方: $0 vapid <ディレクトリ> | check | live | key-perms [--apply]" >&2; exit 2 ;;
esac
