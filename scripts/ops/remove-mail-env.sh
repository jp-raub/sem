#!/usr/bin/env bash
# 使われていないメールの環境変数（SEM_MAIL_*）を、配置の設定ファイルから削除する補助（MAIL-SETTINGS-REWORK-DESIGN 5.3 の2〜4）。
# 既定は確認だけ（何も変更しない）。変更は --apply を付けたときだけ。値（ホスト・ユーザー名・差出人・パスワード）は表示しない。出すのは変数名とパスワードファイルの「場所」だけ。
#
# 確認だけ（NASのホストで。root が必要）:
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/remove-mail-env.sh | sudo bash
# 削除して作り直す:
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/remove-mail-env.sh | sudo bash -s -- --apply
# 元へ戻す（直前の --apply で退避した設定へ戻して作り直す）:
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/remove-mail-env.sh | sudo bash -s -- --restore
#
# 動き（--apply）：更新の最中なら終わるまで待つ（上限40分。--wait <分>。上限で何も変えずに終了）／更新役を一時停止（元から停止中なら停止のまま）／設定ファイルを退避（権限・所有者を保つ）／
# 各設定ファイルの SEM_MAIL_ の項目だけを消す（環境変数の項目。ほかは触れない）／compose の構文を確かめる／更新役と同じ引数でSEMのコンテナだけを作り直す／
# 準備完了と「変数が消えたこと」を確かめる。失敗したら退避した設定へ戻して作り直す。パスワードファイル本体・/secrets のマウント・データには触れない。
set -uo pipefail
export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
CONFIG=${CHECK_CONFIG:-/etc/sem-cd/config.json}
SEMCD=${CHECK_SEMCD:-/usr/local/sbin/sem-cd}
DOCKER=${CHECK_DOCKER:-docker}
CURL=${CHECK_CURL:-curl}
READY_TRIES=${CHECK_READY_TRIES:-60}
WAIT_MINUTES=40        # 更新の最中なら、終わるまで待つ上限（分）。--wait <分> で変える。0なら待たずに中止
WAIT_SLEEP=${CHECK_WAIT_SLEEP:-15}
SLEEPER=${CHECK_SLEEPER:-sleep}

die() { echo "中止: $*" >&2; exit 1; }
[ "${CHECK_UID:-$(id -u)}" = 0 ] || die "root が必要です（sudo を付けて実行してください）"
command -v "$DOCKER" >/dev/null 2>&1 || die "docker が見つかりません（SEMを動かしているホストで実行してください）"
command -v python3 >/dev/null 2>&1 || die "python3 が見つかりません"

mode=check
while [ $# -gt 0 ]; do
  case "$1" in
    --apply) mode=apply; shift ;;
    --restore) mode=restore; shift ;;
    --wait) WAIT_MINUTES=${2:-}; printf '%s' "$WAIT_MINUTES" | grep -qE '^[0-9]+$' || die "--wait は分（整数）です"; shift 2 ;;
    *) die "不明な引数: $1" ;;
  esac
done
[ -f "$CONFIG" ] || die "更新役の設定が見つかりません: $CONFIG"

# 更新役の固定設定から、作り直しに必要な値を読む（値のうち秘密になりうるものは無い：名前とパス）。
cfg() { python3 -I - "$CONFIG" "$1" <<'PY'
import json, sys
c = json.load(open(sys.argv[1]))
v = c.get(sys.argv[2], '')
if isinstance(v, list): print('\n'.join(v))
else: print(v or '')
PY
}
PROJECT=$(cfg project); SERVICE=$(cfg service); PDIR=$(cfg project_directory); ENVFILE=$(cfg env_file); STATE=$(cfg state_directory)
mapfile -t FILES < <(cfg compose_files)
[ -n "$PROJECT" ] && [ -n "$SERVICE" ] && [ "${#FILES[@]}" -gt 0 ] || die "更新役の設定を読めません"
OVERRIDE="$STATE/image.override.json"
KEEP="$STATE/mail-env-backup"

compose() {
  local args=("$DOCKER" compose --project-name "$PROJECT" --project-directory "$PDIR")
  local f; for f in "${FILES[@]}"; do args+=(-f "$f"); done
  [ -z "$ENVFILE" ] || args+=(--env-file "$ENVFILE")
  [ ! -f "$OVERRIDE" ] || args+=(-f "$OVERRIDE")
  "${args[@]}" "$@"
}

# 設定ファイルの中の SEM_MAIL_ の項目（名前だけ）を数える／削除する。値は出さない。
# scan: ファイルごとに「名前」を1行ずつ。remove: 削除して、消した名前を出す。env_file は KEY=VALUE の行を扱う。
edit() { python3 -I - "$@" <<'PY'
import json, os, re, sys, tempfile
action, path = sys.argv[1], sys.argv[2]
PFX = 'SEM_MAIL_'
def is_mail(k): return k.startswith(PFX)
raw = open(path, 'r', encoding='utf-8').read()
names = []
if path.endswith('.json') or raw.lstrip().startswith('{'):
    try: doc = json.loads(raw)
    except Exception: print('UNREADABLE'); sys.exit(3)
    for svc in (doc.get('services') or {}).values():
        env = svc.get('environment') if isinstance(svc, dict) else None
        if isinstance(env, dict):
            for k in list(env):
                if is_mail(k): names.append(k);
                if is_mail(k) and action == 'remove': del env[k]
        elif isinstance(env, list):
            keep = []
            for item in env:
                k = str(item).split('=', 1)[0]
                if is_mail(k): names.append(k)
                else: keep.append(item)
            if action == 'remove': svc['environment'] = keep
    out = json.dumps(doc, ensure_ascii=False, indent=2) + '\n'
else:
    lines = raw.splitlines(keepends=True)
    keep = []
    for ln in lines:
        m = re.match(r'\s*(?:export\s+)?([A-Za-z0-9_]+)\s*=', ln)
        if m and is_mail(m.group(1)): names.append(m.group(1))
        else: keep.append(ln)
    out = ''.join(keep)
for n in names: print('NAME ' + n)
if action == 'remove' and names:
    st = os.stat(path)
    fd, tmp = tempfile.mkstemp(dir=os.path.dirname(path), prefix='.mailenv-')
    with os.fdopen(fd, 'w', encoding='utf-8') as f: f.write(out)
    os.chown(tmp, st.st_uid, st.st_gid); os.chmod(tmp, st.st_mode & 0o7777)
    os.replace(tmp, path)
left = len(re.findall(PFX, out))
print('LEFT %d' % left)
PY
}

ALL=("${FILES[@]}"); [ -z "$ENVFILE" ] || ALL+=("$ENVFILE")

report() {
  echo "== 設定ファイル（更新役が使うもの）"
  local f out total=0
  for f in "${ALL[@]}"; do
    out=$(edit scan "$f") || { echo "  $f: 読めません（JSONでもenvでもない形式。手で確認が必要）"; continue; }
    local n; n=$(printf '%s\n' "$out" | grep -c '^NAME ')
    total=$((total + n))
    echo "  $f: SEM_MAIL_ の項目 $n 件"
    printf '%s\n' "$out" | grep '^NAME ' | sed 's/^NAME /      /'
    local left; left=$(printf '%s\n' "$out" | sed -n 's/^LEFT //p')
    [ "$n" -eq 0 ] && [ "${left:-0}" -gt 0 ] && echo "      注意: 環境変数の項目以外に SEM_MAIL_ の文字が ${left} 件あります（この道具では消しません。手で確認してください）"
  done
  echo "== コンテナに残る変数名"
  local cid; cid=$(compose ps -q "$SERVICE" 2>/dev/null | head -n 1)
  if [ -n "$cid" ]; then
    "$DOCKER" inspect "$cid" --format '{{range .Config.Env}}{{println .}}{{end}}' | grep '^SEM_MAIL_' | cut -d= -f1 | sed 's/^/      /'
    echo "== パスワードファイル（本体は消しません）"
    local pf; pf=$("$DOCKER" inspect "$cid" --format '{{range .Config.Env}}{{println .}}{{end}}' | sed -n 's/^SEM_MAIL_SMTP_PASSWORD_FILE=//p' | head -n 1)
    if [ -n "$pf" ]; then
      echo "      コンテナ内の場所: $pf"
      local mounts; mounts=$("$DOCKER" inspect "$cid" --format '{{range .Mounts}}{{println .Source .Destination}}{{end}}')
      local host; host=$(printf '%s\n' "$mounts" | awk -v p="$pf" '{ d=$2; if (index(p, d "/")==1 || p==d) { print $1 substr(p, length(d)+1); exit } }')
      [ -z "$host" ] || echo "      ホスト側の場所: $host"
      local refs=0 f
      for f in "${ALL[@]}"; do
        if grep -qF -- "$(basename "$pf")" "$f" 2>/dev/null; then refs=$((refs+1)); echo "      注意: $f がこのファイル名を含んでいます（SEM_MAIL_ の項目以外から参照されている可能性）"; fi
      done
      [ "$refs" -gt 0 ] || echo "      ほかの設定ファイルからの参照: 見つかりません（削除は別の手順で行います）"
    else
      echo "      SEM_MAIL_SMTP_PASSWORD_FILE がコンテナにありません"
    fi
  else
    echo "      SEMのコンテナが見つかりません"
  fi
  echo "== 消す対象の合計: $total 件"
  return 0
}

if [ "$mode" = check ]; then
  report
  echo
  echo "確認だけです（何も変更していません）。変更するには --apply を付けて実行します。"
  exit 0
fi

# ---- 変更する（--apply／--restore）。共通：更新の最中なら中止、更新役を一時停止して、終わったら元の状態へ。
# 更新の最中かどうか。status の in_progress（更新役がロックを持っている間だけ true）で判断する。
# 段階名（phase）だけでは判断しない：更新役が止まったあと phase が古いまま残ることがあるため。
read_status() {
  st=$("$SEMCD" status 2>/dev/null) || die "sem-cd status を読めません"
  # 最上位の項目だけを読む（last_update／timings の中にも "phase" があるため、行の検索では取り違える）。
  printf '%s' "$st" | python3 -I -c 'import json,sys; assert isinstance(json.load(sys.stdin),dict)' 2>/dev/null || die "sem-cd status の出力をJSONとして読めません"
  field() { printf '%s' "$st" | python3 -I -c 'import json,sys
try: d=json.load(sys.stdin)
except Exception: sys.exit(0)
k=sys.argv[1]
if not isinstance(d,dict) or k not in d: sys.exit(0)
v=d[k]
print(v if isinstance(v,str) else json.dumps(v,ensure_ascii=False))' "$1" ; }
  phase=$(field phase); paused=$(field paused); inprog=$(field in_progress)
}
read_status
waited=0; limit=$((WAIT_MINUTES * 60))
while [ "$inprog" = true ]; do
  if [ "$waited" -ge "$limit" ]; then
    die "更新が${WAIT_MINUTES}分たっても終わりません（phase=$phase）。何も変更していません。あとでやり直してください"
  fi
  echo "更新の最中です（phase=$phase）。終わるまで待ちます（$((waited / 60))分経過／上限${WAIT_MINUTES}分）"
  "$SLEEPER" "$WAIT_SLEEP"; waited=$((waited + WAIT_SLEEP)); read_status
done
[ "$waited" -eq 0 ] || echo "更新が終わりました（phase=$phase）。続けます"
case "$phase" in
  stopping|backup|activating|health|migrating)
    die "更新役は動いていませんが、更新の途中（phase=$phase）で止まった状態が残っています。アプリが止まっている可能性があるため、何も変更しません（sem-cd status と docker ps を確認してください）" ;;
  pulling) echo "注意: phase=pulling が残っていますが更新役は動いていません（取得の途中で止まった古い表示。アプリは止まっていません）。続けます" ;;
esac
echo "開始前: phase=$phase paused=$paused"
[ "$paused" = true ] || "$SEMCD" pause >/dev/null || die "更新役の一時停止に失敗しました（更新が動いている可能性。あとでやり直してください）"
finish() { if [ "$paused" != true ]; then "$SEMCD" resume >/dev/null || echo "注意: 更新役の再開に失敗しました。手で: sudo sem-cd resume"; fi; }
trap finish EXIT

recreate() { compose up -d --no-build --no-deps --pull never --force-recreate "$SERVICE" >/dev/null 2>&1; }

ready() {
  local cid ip i
  for i in $(seq 1 "$READY_TRIES"); do
    cid=$(compose ps -q "$SERVICE" 2>/dev/null | head -n 1)
    if [ -n "$cid" ] && [ "$("$DOCKER" inspect "$cid" --format '{{.State.Running}}' 2>/dev/null)" = true ]; then
      ip=$("$DOCKER" inspect "$cid" --format '{{range .NetworkSettings.Networks}}{{.IPAddress}} {{end}}' 2>/dev/null | awk '{print $1}')
      if [ -n "$ip" ] && "$CURL" -fsS -m 3 "http://$ip:8080/health/ready" >/dev/null 2>&1; then return 0; fi
    fi
    sleep "${CHECK_READY_SLEEP:-5}"
  done
  return 1
}

no_mail_vars() {
  local cid; cid=$(compose ps -q "$SERVICE" 2>/dev/null | head -n 1)
  [ -n "$cid" ] || return 1
  ! "$DOCKER" inspect "$cid" --format '{{range .Config.Env}}{{println .}}{{end}}' | grep -q '^SEM_MAIL_'
}

restore_files() {  # $1=退避ディレクトリ
  local dir=$1 line orig n=0
  while IFS= read -r orig; do
    n=$((n+1)); cp -p "$dir/f$n" "$orig" || return 1
  done < "$dir/files.list"
}

if [ "$mode" = restore ]; then
  last=$(ls -1d "$KEEP"/* 2>/dev/null | sort | tail -n 1 || true)
  [ -n "$last" ] || die "退避した設定がありません"
  echo "退避した設定へ戻します: $(basename "$last")"
  restore_files "$last" || die "設定の復元に失敗しました（退避は $last に残っています）"
  recreate || die "作り直しに失敗しました（設定は戻してあります。退避: $last）"
  ready && echo "戻しました（準備完了）" || die "戻しましたが準備完了を確認できません。sem-cd status と docker logs を確認してください"
  exit 0
fi

# --apply
ts=$(date -u +%Y%m%dT%H%M%S%N)
dir="$KEEP/$ts"
install -d -m 0700 "$KEEP" "$dir" || die "退避先を作れません: $dir"
: > "$dir/files.list"
n=0
for f in "${ALL[@]}"; do
  n=$((n+1)); cp -p "$f" "$dir/f$n" || die "退避に失敗しました: $f"
  printf '%s\n' "$f" >> "$dir/files.list"
done
echo "設定を退避: $dir"

removed=0
for f in "${ALL[@]}"; do
  out=$(edit remove "$f") || die "編集に失敗しました: $f（退避から戻す: --restore）"
  c=$(printf '%s\n' "$out" | grep -c '^NAME ')
  removed=$((removed + c))
  echo "  $f: $c 件を削除"
done
if [ "$removed" -eq 0 ]; then
  echo "削除する項目はありませんでした（設定は変更していません）。コンテナの作り直しも行いません。"
  exit 0
fi

fail() {
  echo "失敗: $1。退避した設定へ戻します" >&2
  restore_files "$dir" || { echo "設定の復元にも失敗しました。退避: $dir" >&2; exit 1; }
  recreate || { echo "戻した設定での作り直しにも失敗しました。退避: $dir" >&2; exit 1; }
  ready && echo "元の設定で復旧しました" >&2 || echo "元の設定へ戻しましたが準備完了を確認できません。sem-cd status と docker logs を確認してください" >&2
  exit 1
}

compose config -q >/dev/null 2>&1 || fail "compose の設定が不正になりました"
recreate || fail "コンテナの作り直しに失敗しました"
ready || fail "作り直したコンテナが準備完了になりません"
no_mail_vars || fail "作り直したコンテナにまだ SEM_MAIL_ の変数が残っています"
echo "完了: SEM_MAIL_ の変数は消え、SEMは準備完了です（削除 $removed 件）"
echo "次の確認: curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/mail-env-check.sh | bash   （「??」の案内でかまいません）"
echo "元へ戻す: curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/remove-mail-env.sh | sudo bash -s -- --restore"
exit 0
