#!/usr/bin/env bash
# 実プロキシが、接続元IPを付けてSEMへ転送しているか（V8の縮めた確認）を、読み取りだけで確かめる補助。
# 何も変更しない：設定・コンテナ・データへは書かない。パケットは「受け取って、ヘッダー名を数えるだけ」で、保存も表示もしない
#   （数えるのはパケットごとの有無だけ。値・Cookie・本文は、どこにも残さない）。
# 秘密値・IPアドレスは出さない：信頼プロキシの設定は件数と、含まれるか否かだけ。
#
# 使い方（SEMを動かしているNASのホストで。パケットの観察に root（または sudo）と tcpdump が要る）:
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/proxy-ip-check.sh | sudo bash -s -- --url https://（公開URL）
#   コンテナ名が分かる場合: ... --container <コンテナ名>　観察の秒数: ... --seconds 12（既定12）
#
# 公開URLへ GET /health/ready を3回だけ送る（認証なし・何も変わらない。目印の問い合わせ文字列を付ける）。その3回が、プロキシ経由でコンテナへ届く様子だけを見る。
# 終了コード: 0＝合格／1＝NG あり／2＝前提の誤り／3＝判定できず（合格ではない）。「??」「--」は情報で、NG ではない。
set -uo pipefail

docker=${CHECK_DOCKER:-docker}
tcpdump=${CHECK_TCPDUMP:-tcpdump}
curlbin=${CHECK_CURL:-curl}
url="" name="" seconds=12
while [ $# -gt 0 ]; do
  case "$1" in
    --url) url=${2:-}; shift 2 ;;
    --container) name=${2:-}; shift 2 ;;
    --seconds) seconds=${2:-}; shift 2 ;;
    *) echo "使い方: $0 --url <https://…> [--container <名前>] [--seconds <秒>]" >&2; exit 2 ;;
  esac
done
url=${url%/}
case "$url" in https://*) ;; *) echo "NG  --url に https:// で始まる公開URLを渡してください" >&2; exit 2 ;; esac
case "$seconds" in ''|*[!0-9]*) echo "NG  --seconds は数字で渡してください" >&2; exit 2 ;; esac
[ "$seconds" -ge 6 ] && [ "$seconds" -le 60 ] || { echo "NG  --seconds は 6〜60 にしてください" >&2; exit 2; }
command -v "$docker" >/dev/null 2>&1 || { echo "NG  docker が見つかりません（SEMを動かしているホストで実行してください）"; exit 2; }
command -v python3 >/dev/null 2>&1 || { echo "NG  python3 が見つかりません"; exit 2; }

ng=0
unresolved=0
ok() { printf 'OK  %s\n' "$1"; }
bad() { printf 'NG  %s\n' "$1"; ng=1; }
info() { printf -- '--  %s\n' "$1"; }
unk() { printf '??  %s\n' "$1"; }

if [ -z "$name" ]; then
  found=()
  while read -r id; do
    [ -n "$id" ] || continue
    label=$("$docker" inspect -f '{{index .Config.Labels "org.opencontainers.image.source"}}' "$id" 2>/dev/null)
    [ "$label" = "https://github.com/jp-raub/sem" ] && found+=("$id")
  done < <("$docker" ps -q 2>/dev/null)
  if [ "${#found[@]}" = 1 ]; then name=${found[0]}
  else echo "NG  稼働中のSEMコンテナを1つに特定できません（${#found[@]}件）。--container <名前> を渡してください"; exit 2; fi
fi
insp() { "$docker" inspect -f "$1" "$name" 2>/dev/null; }

echo "== 信頼プロキシの設定（値は出さない）"
trusted=$(insp '{{range .Config.Env}}{{println .}}{{end}}' | grep -m1 '^SEM_AUTH_TRUSTED_PROXIES=' | cut -d= -f2-)
nets=$(insp '{{range .NetworkSettings.Networks}}{{.Gateway}} {{.IPAddress}}{{println}}{{end}}')
cip=$(printf '%s\n' "$nets" | awk 'NF>=2 && $2!="" {print $2}' | head -n 1)
if [ -z "$trusted" ]; then
  bad "SEM_AUTH_TRUSTED_PROXIES が未設定です（転送ヘッダーを一切信頼しない設定。プロキシ越しの接続元IPは使われず、全員が同じ接続元に見えます）"
else
  # 件数と、コンテナのネットワークのゲートウェイ・自身のアドレスが範囲に入るかだけを出す（アドレスそのものは出さない）。
  res=$(CHECK_TRUSTED="$trusted" CHECK_NETS="$nets" python3 -I - <<'PY'
import ipaddress, os
raw = os.environ['CHECK_TRUSTED']
entries = []
for part in raw.split(','):
    part = part.strip()
    try:
        entries.append(ipaddress.ip_network(part, strict=True) if '/' in part else ipaddress.ip_network(part + ('/32' if ':' not in part else '/128')))
    except ValueError:
        print('invalid'); raise SystemExit
gw_in = gw_total = 0
for line in os.environ['CHECK_NETS'].splitlines():
    f = line.split()
    if not f: continue
    gw_total += 1
    try:
        g = ipaddress.ip_address(f[0])
    except ValueError:
        continue
    if any(g.version == n.version and g in n for n in entries): gw_in += 1
print(f'{len(entries)} {gw_in} {gw_total}')
PY
)
  if [ "$res" = invalid ]; then bad "SEM_AUTH_TRUSTED_PROXIES の形が正しくありません"
  else
    set -- $res
    ok "SEM_AUTH_TRUSTED_PROXIES：$1件（IPまたは範囲）"
    if [ "$3" = 0 ]; then unk "コンテナのネットワークのゲートウェイを読めませんでした（host ネットワークなどの可能性）"
    elif [ "$2" -ge 1 ]; then ok "ネットワークのゲートウェイが、信頼範囲に入っています（プロキシからの接続はこの経路のことが多い。目安）"
    else info "ネットワークのゲートウェイは、信頼範囲に入っていません（プロキシが別のアドレスから接続する構成なら問題ありません。下の観察で確かめます）"; fi
  fi
fi

echo
echo "== プロキシが付けるヘッダーの観察（名前だけ数える。値は見ない・残さない）"
as=""
if [ "$(id -u)" = 0 ]; then as=""
elif command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null; then as="sudo -n"
else as="none"; fi
if [ "$as" = none ]; then
  unresolved=1; unk "root か、パスワード不要の sudo が必要です（sudo を付けて、同じ1行をもう一度実行してください）"
elif ! command -v "$tcpdump" >/dev/null 2>&1; then
  unresolved=1; unk "tcpdump が見つかりません。パケットの観察はできません（このNASには入っていない可能性。別の方法の相談が必要です）"
else
  [ -n "$cip" ] || info "コンテナのアドレスを読めませんでした。ポート指定なしで観察します"
  ports=$("$docker" port "$name" 2>/dev/null | sed -n 's/.*:\([0-9][0-9]*\)$/\1/p' | sort -u | tr '\n' ' ')
  filter="tcp"
  parts=()
  [ -n "$cip" ] && parts+=("host $cip")
  for p in $ports; do parts+=("dst port $p"); done
  if [ "${#parts[@]}" -gt 0 ]; then
    filter="tcp and ($(printf '%s or ' "${parts[@]}" | sed 's/ or $//'))"
  fi
  out=$(mktemp) || exit 2
  trap 'rm -f "$out"' EXIT
  nonce=${CHECK_NONCE:-sem$RANDOM$RANDOM$RANDOM}
  # 先頭700バイトだけを受け取り、パケットごとに「HTTPか／X-Forwarded-For／Proto／この確認の目印を含むか」の有無だけを数える。
  # Cookie・本文・ヘッダーの値は、パイプの中で捨てる（残るのは件数の1行だけ）。
  ( $as timeout "$seconds" "$tcpdump" -l -nn -A -s 700 -i any "$filter" 2>/dev/null | awk -v n="proxy-ip-check=$nonce" '
      function flush() { if (!pk) return; t++; if (h) H++; if (x) X++; if (p) P++; if (m) { M++; if (x) MX++; if (p) MP++ } }
      /^[0-9][0-9]:[0-9][0-9]:[0-9][0-9]\./ { flush(); pk = 1; h = x = p = m = 0 }
      { l = tolower($0); if (index(l, " http/1.") || index(l, "http: ")) h = 1
        if (index(l, "x-forwarded-for:")) x = 1; if (index(l, "x-forwarded-proto:")) p = 1; if (index($0, n)) m = 1 }
      END { flush(); print t + 0, H + 0, X + 0, P + 0, M + 0, MX + 0, MP + 0 }' > "$out" ) &
  cap=$!
  sleep 3
  for i in 1 2 3; do "$curlbin" -s -m 8 -o /dev/null "$url/health/ready?proxy-ip-check=$nonce" 2>/dev/null; sleep 1; done
  wait "$cap" 2>/dev/null
  read -r t h x p m mx mp < "$out" 2>/dev/null
  t=${t:-0}; h=${h:-0}; x=${x:-0}; p=${p:-0}; m=${m:-0}; mx=${mx:-0}; mp=${mp:-0}
  info "観察したパケット：全体${t}件／HTTPと読めたもの${h}件／X-Forwarded-Forを含むもの${x}件（うちこの確認のもの${mx}件）／X-Forwarded-Protoを含むもの${p}件（うちこの確認のもの${mp}件）／この確認のリクエスト${m}件"
  info "  （同じ通信が複数のネットワーク面で重複して数えられることがあります。件数は目安です）"
  if [ "$m" -ge 1 ]; then
    [ "$mx" -ge 1 ] && ok "この確認のリクエストに、プロキシは X-Forwarded-For（接続元IP）を付けています" \
      || bad "この確認のリクエストに X-Forwarded-For がありません（全員が同じ接続元に見え、回数制限が全員で共有されます）"
    [ "$mp" -ge 1 ] && ok "この確認のリクエストに、プロキシは X-Forwarded-Proto（https）を付けています" \
      || info "この確認のリクエストに X-Forwarded-Proto がありませんでした（ログインが動いているなら、別の方法で付いている可能性）"
  else
    unresolved=1
    if [ "$t" -eq 0 ]; then unk "パケットが1件も観察できませんでした（観察の対象が合っていない。別のネットワーク面・ホストのプロキシの可能性）"
    elif [ "$h" -eq 0 ]; then unk "パケットは観察できましたが、HTTPとして読めません（プロキシとコンテナの間が暗号化されている可能性）"
    else unk "HTTPは読めましたが、この確認のリクエストは見えませんでした（別のコンテナ・別の経路へ届いている、または間にキャッシュがある可能性）。X-Forwarded-For が付いた別の通信（${x}件）があっても、この確認の結果とは言えません"; fi
    info "合否は決められません。上の件数を、そのまま貼って連絡してください"
  fi
fi

echo
if [ "$ng" != 0 ]; then echo "== 結果: NGあり"; exit 1
elif [ "$unresolved" != 0 ]; then echo "== 結果: 判定できず（合格ではありません。上の「??」を見てください）"; exit 3
else echo "== 結果: 合格（NGなし）"; exit 0; fi
