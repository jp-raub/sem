#!/usr/bin/env bash
# NASで打つ実機確認のうち、読み取りだけで済むものを1回で行う補助（A1の手順1、A2、V1の手順1・5・6、V8の手順3、V9の手順1・2・3の観察）。
# 何も変更しない：コンテナ・sem-cd・設定・データには書かない（docker inspect／docker logs／curl（GET）／ls／sem-cd status／journalctl（読み取り）だけ）。
# 秘密値は出さない：環境変数は SEM_APPLICATION_MODE の値だけ、ログは固定語の有無と件数だけ（メンテナンス用コード・初回設定コードの行は件数だけで、コードは出ない）。
#
# 使い方（SEMを動かしているNASのホストで。sem-cd status は root が必要なため、sudo を使える場合だけ読む）:
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/nas-readonly-check.sh | bash
#   公開URLの応答も見る場合: ... | bash -s -- --url https://（sem-devまたは公開版のURL）
#   コンテナ名が分かる場合: ... | bash -s -- --container <コンテナ名>
#
# sem-cd の実行履歴（journalctl）を読む権限がなくても、ほかの確認は続く（「??」で案内する）。
# 終了コード: 0＝NG なし／1＝NG あり／2＝前提の誤り。「??」「--」は情報で、NG ではない。
set -uo pipefail

docker=${CHECK_DOCKER:-docker}
semcd=${CHECK_SEMCD:-sem-cd}
journal=${CHECK_JOURNALCTL:-journalctl}
curlbin=${CHECK_CURL:-curl}
url="" name=""
while [ $# -gt 0 ]; do
  case "$1" in
    --url) url=${2:-}; shift 2 ;;
    --container) name=${2:-}; shift 2 ;;
    *) echo "使い方: $0 [--url <https://…>] [--container <名前>]" >&2; exit 2 ;;
  esac
done
url=${url%/}
command -v "$docker" >/dev/null 2>&1 || { echo "NG  docker が見つかりません（SEMを動かしているホストで実行してください）"; exit 2; }

ng=0
ok() { printf 'OK  %s\n' "$1"; }
bad() { printf 'NG  %s\n' "$1"; ng=1; }
info() { printf -- '--  %s\n' "$1"; }
unk() { printf '??  %s\n' "$1"; }

# --- コンテナを読み取りだけで探す（イメージのラベルが https://github.com/jp-raub/sem のもの） ---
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

echo "== コンテナ"
cname=$(insp '{{.Name}}'); cname=${cname#/}
[ -n "$cname" ] || { echo "NG  コンテナが見つかりません: $name"; exit 2; }
state=$(insp '{{.State.Status}}')
[ "$state" = running ] && ok "状態: running" || bad "状態: ${state:-不明}（running ではありません）"
rev=$(insp '{{index .Config.Labels "org.opencontainers.image.revision"}}')
info "稼働中のコミット: ${rev:0:12}${rev:+（ラベル）}"

# A1の手順1：実認証モードか（この1つの環境変数の値だけを読む。ほかの環境変数は読まない）
mode=$(insp '{{range .Config.Env}}{{println .}}{{end}}' | grep -m1 '^SEM_APPLICATION_MODE=' | cut -d= -f2-)
case "$mode" in
  authenticated) ok "SEM_APPLICATION_MODE=authenticated（実認証モード）" ;;
  "") unk "SEM_APPLICATION_MODE が未設定です（demo のまま。Push・メールの送信ワーカーは動きません）" ;;
  *) bad "SEM_APPLICATION_MODE=$mode（authenticated ではありません。Push・メールの送信ワーカーは動きません）" ;;
esac

echo
echo "== 起動ログの固定語（値は出さない）"
logs=$("$docker" logs "$name" 2>&1)
# A2：メール設定が、DBの設定で動いているか
w=$(printf '%s\n' "$logs" | grep -o 'SEM_MAIL_ENV_RETIRED\|SEM_MAIL_ENV_IGNORED\|SEM_MAIL_ENV_IN_USE' | tail -n 1)
case "$w" in
  SEM_MAIL_ENV_RETIRED) ok "メール：環境変数 SEM_MAIL_* は読まれていません（送信はDBの設定だけ。配置から削除してよい状態）" ;;
  SEM_MAIL_ENV_IGNORED) ok "メール：DBの設定で動作中（環境変数は使われていません。削除してよい状態）" ;;
  SEM_MAIL_ENV_IN_USE) bad "メール：環境変数で動作中。管理画面（#/admin/mail）でDBの設定を保存→承認→有効化し、再起動してから再実行してください" ;;
  *) unk "メール：固定語が見つかりません（ログが古い・メール設定なし・認証モードでない可能性。再起動後に再実行してください）" ;;
esac
# V1：保留画面のコードが出ているか（コードは出さない。件数だけ）
mc=$(printf '%s\n' "$logs" | grep -c 'SEM_MAINTENANCE_CODE')
sc=$(printf '%s\n' "$logs" | grep -c 'SEM_SETUP_CODE')
info "メンテナンス用コードの行：${mc}件（0なら今は保留画面ではありません。コードの中身はここには出しません）"
info "初回設定コードの行：${sc}件（0なら今は初回設定待ちではありません）"

if [ -n "$url" ]; then
  echo
  echo "== 応答（GET。$url）"
  tmp=$(mktemp) || exit 2
  code=$("$curlbin" -s -m 10 -o "$tmp" -w '%{http_code}' "$url/health/ready" 2>/dev/null) || code=000
  word=$(grep -o '"status":"[^"]*"' "$tmp" 2>/dev/null | head -n 1 | cut -d'"' -f4); rm -f "$tmp"
  case "$code" in
    200) ok "/health/ready: 200${word:+（$word）}" ;;
    503) info "/health/ready: 503${word:+（$word。migrationの保留か初回設定待ちなら期待どおり）}" ;;
    000) bad "/health/ready: 応答なし（URL・ネットワーク・プロキシを確認してください）" ;;
    *) bad "/health/ready: $code" ;;
  esac
  vcommit=$("$curlbin" -s -m 10 "$url/api/version" 2>/dev/null | grep -o '"commit":"[0-9a-f]*"' | head -n 1 | cut -d'"' -f4)
  if [ -n "$vcommit" ]; then
    info "公開応答のコミット: ${vcommit:0:12}"
    if [ -n "$rev" ] && [ "${rev:0:12}" != "${vcommit:0:12}" ]; then bad "公開応答のコミットが、稼働中のコンテナのコミットと違います"; fi
  else unk "/api/version からコミットを読めませんでした（開発版・保留中・応答なしの可能性）"; fi
fi

echo
echo "== バックアップの保管先（名前だけ。中身は読まない）"
bdir=$(insp '{{range .Mounts}}{{if eq .Destination "/backup"}}{{.Source}}{{end}}{{end}}')
if [ -z "$bdir" ]; then unk "/backup が mount されていません（日次バックアップが未設定）"
elif [ ! -d "$bdir" ]; then unk "保管先がこのホストで見えません（別のホスト・権限）"
else
  info "保管先（ホスト側）: $bdir"
  # 権限がなくて読めないときに「0件」と出さない（読めない＝??、読めて本当に無い＝0件）。
  if ! ls -1 "$bdir" >/dev/null 2>&1; then
    unk "保管先の一覧を読めません（権限）。件数は不明です（0件ではありません）。root か、パスワード不要の sudo で実行してください"
  else
    pm=$(ls -1d "$bdir"/pre-migrate-* 2>/dev/null | wc -l); au=$(ls -1d "$bdir"/auto-* 2>/dev/null | wc -l); mn=$(ls -1d "$bdir"/manual-* 2>/dev/null | wc -l)
    info "pre-migrate-*: ${pm}件／auto-*: ${au}件／manual-*: ${mn}件"
    [ $((pm + au + mn)) -eq 0 ] && info "  保管先は読めていて、バックアップが本当に0件です（保管先の中身の数だけ。他の場所にある可能性は、この確認では分かりません）"
  fi
  ls -1d "$bdir"/pre-migrate-* 2>/dev/null | tail -n 3 | while read -r p; do info "  最新の pre-migrate: $(basename "$p")"; done
  ls -1d "$bdir"/auto-* "$bdir"/manual-* 2>/dev/null | sed 's#.*/##' | sort | tail -n 1 | while read -r p; do info "  最新の自動・手動: $p"; done
fi

echo
echo "== sem-cd の状態（読み取りだけ）"
runcd=""
if command -v "$semcd" >/dev/null 2>&1; then
  if [ "$(id -u)" = 0 ]; then runcd="$semcd"
  elif command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null; then runcd="sudo -n $semcd"
  fi
fi
if [ -z "$runcd" ]; then unk "sem-cd を読めません（root か、パスワード不要の sudo が必要。手で: sudo sem-cd status）"
else
  js=$($runcd status 2>/dev/null)
  if [ -z "$js" ]; then unk "sem-cd status が読めませんでした"
  else
    # 最上位の項目だけを読む（last_update／last_failure／timings の中にも同名の項目があるため）。
    g() { printf '%s' "$js" | python3 -I -c 'import json,sys
try: d=json.load(sys.stdin)
except Exception: sys.exit(0)
k=sys.argv[1]
if not isinstance(d,dict) or k not in d: sys.exit(0)
v=d[k]
print(v if isinstance(v,str) else json.dumps(v,ensure_ascii=False))' "$1" ; }
    phase=$(g phase); paused=$(g paused); blocked=$(g blocked); running=$(g observed_running)
    info "phase=$phase paused=$paused blocked=$blocked observed_running=$running"
    # 更新役が書く固定の説明（待ちの理由など）と、反映済み・候補のコミット（先頭12桁）。値・秘密は含まれない。
    msg=$(g message); [ -n "$msg" ] && info "message: $msg"
    cur=$(g current_commit | cut -c1-12); cand=$(g candidate_commit | cut -c1-12)
    [ -n "$cur" ] && [ "$cur" != null ] && info "更新役が反映済みのコミット: $cur"
    [ -n "$cand" ] && [ "$cand" != null ] && info "更新役の候補のコミット: $cand"
    # 更新の最中の段階と、直近の更新の段階別の所要時間（固定語と秒数だけ）。
    if command -v python3 >/dev/null 2>&1; then
      printf '%s' "$js" | python3 -I -c '
import json, sys
try: d = json.load(sys.stdin)
except Exception: sys.exit(0)
if d.get("in_progress"): print("更新の最中です：段階=%s、この段階で%s秒" % (d.get("phase"), d.get("phase_seconds")))
f = d.get("last_failure")
if isinstance(f, dict): print("直近の失敗：%s 段階=%s 理由=%s" % (f.get("at"), f.get("stage"), f.get("message")))
u = d.get("last_update")
if isinstance(u, dict):
    st = " ".join("%s=%s秒" % (x.get("phase"), x.get("seconds")) for x in u.get("stages", []) if isinstance(x, dict))
    print("直近の更新：%s 合計%s秒（%s） %s" % (str(u.get("commit"))[:12], u.get("seconds"), u.get("result"), st))
' 2>/dev/null | while IFS= read -r line; do info "$line"; done
    fi
    case "$phase" in
      ready|up-to-date) [ "$blocked" = false ] && ok "sem-cd: 通常（$phase）" || bad "sem-cd: $phase なのに blocked=$blocked" ;;
      migration-held) info "sem-cd: migrationの保留中（コンテナは止まりません。適用後、約5分で ready に戻れば V9 合格）" ;;
      setup-pending) info "sem-cd: 初回設定待ち（失敗ではありません。完了後に acknowledge-failure で解く）" ;;
      waiting|superseded|acknowledged) info "sem-cd: $phase" ;;
      failed-before-start|failed-after-start|interrupted|preflight-failed|manual-required) bad "sem-cd: $phase（人の確認が必要。sem-cd は止まっています）" ;;
      *) unk "sem-cd: phase=$phase" ;;
    esac
    [ "$paused" = true ] && info "paused=true：sem-cd は一時停止中です（意図した停止でなければ sudo sem-cd resume）"
    [ "$running" = false ] && bad "sem-cd から見て、コンテナが動いていません（observed_running=false）"
  fi
fi

echo
echo "== sem-cd の実行履歴（直近24時間。起動時刻・かかった時間・結果だけ。journalctl で読み取り）"
# systemd が書く起動・終了の行だけを使い、sem-cd が出す本文（イメージ名・メッセージ等）は読まない・出さない。
# 公開版の反映待ちが12分を超えた原因が「更新役の5分周期の取りこぼし」か「1回の更新処理の長さ」かを切り分けるための観察。
jc=""
if command -v "$journal" >/dev/null 2>&1; then
  # 権限がないと journalctl は「自分の記録だけ」を見て成功終了することがある。その場合は「記録なし」ではなく「読めない」として扱う。
  probe=$("$journal" -u sem-cd.service -n 1 --no-pager 2>&1); prc=$?
  if [ $prc -eq 0 ] && ! printf '%s' "$probe" | grep -qiE 'insufficient permissions|not seeing messages|No journal files|Hint:'; then jc="$journal"
  elif command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null; then
    probe=$(sudo -n "$journal" -u sem-cd.service -n 1 --no-pager 2>&1); prc=$?
    if [ $prc -eq 0 ] && ! printf '%s' "$probe" | grep -qiE 'insufficient permissions|not seeing messages|No journal files|Hint:'; then jc="sudo -n $journal"; fi
  fi
fi
if [ -z "$jc" ]; then unk "実行履歴を読めません（journalctl が無いか、root・systemd-journal グループ・パスワード不要の sudo が必要。ここまでの確認には影響しません。手で: sudo journalctl -u sem-cd.service --since -24h）"
else
  hist=$($jc -u sem-cd.service --since "-24 hours" -o short-iso --no-pager 2>/dev/null | grep -E 'sem-cd\.service: (Deactivated successfully|Failed with result|Main process exited)|Starting |Started |Finished |Failed to start' )
  if [ -z "$hist" ]; then info "直近24時間の起動の記録がありません（タイマーが動いていないか、ログが保持されていません。sudo systemctl list-timers sem-cd.timer）"
  else
    ticks=$(printf '%s\n' "$hist" | awk '
      function epoch(t,   cmd, v) { cmd = "date -d \"" t "\" +%s 2>/dev/null"; cmd | getline v; close(cmd); return v + 0 }
      /Starting / { st = $1; se = epoch($1); next }
      /Deactivated successfully|Finished / { if (se) { printf "%s\t%d\tOK\n", st, epoch($1) - se; se = 0 } next }
      /Failed with result|Failed to start|Main process exited/ { if (se) { printf "%s\t%d\tNG\n", st, epoch($1) - se; se = 0 } next }')
    n=$(printf '%s\n' "$ticks" | grep -c .)
    if [ "$n" = 0 ]; then info "直近24時間に完了した起動はありません（実行中、またはログの形式が想定と違います）"
    else
      info "完了した起動：${n}回（新しい順に最大12回。時刻はこのホストの時刻）"
      printf '%s\n' "$ticks" | tail -n 12 | sort -r | while IFS=$'\t' read -r t d r; do
        if [ "$r" = OK ]; then info "  ${t}  ${d}秒  成功"; else info "  ${t}  ${d}秒  失敗（systemdの結果。詳細は sudo journalctl -u sem-cd.service）"; fi
      done
      maxd=$(printf '%s\n' "$ticks" | cut -f2 | sort -n | tail -n 1)
      failn=$(printf '%s\n' "$ticks" | grep -c "	NG$")
      info "最長 ${maxd}秒（1回の更新が12分=720秒を超えていれば、待ち時間ではなく更新処理そのものが長引いています）／失敗 ${failn}回"
      [ "${maxd:-0}" -gt 720 ] && info "  → 12分を超える更新があります。公開版の反映待ちの失敗は、5分周期の取りこぼしより更新の長さが主因の可能性が高いです"
      [ "$failn" -gt 0 ] && bad "sem-cd の起動に失敗した記録があります（直近24時間に${failn}回）"
    fi
  fi
  nextrun=$(systemctl list-timers sem-cd.timer --no-pager 2>/dev/null | sed -n '2p' | awk '{print $1" "$2" "$3}')
  [ -n "$nextrun" ] && info "次のタイマー起動の予定: $nextrun"
fi

echo
if [ "$ng" = 0 ]; then echo "結果：NG なし（?? と -- は情報です）"; else echo "結果：NG あり（上の NG の行を返信してください）"; fi
echo "返し方：上の出力をそのまま（コンテナ名・URL は伏せてよい）返信してください。パスワード・鍵・コード・メールアドレスは含まれません。"
exit "$ng"
