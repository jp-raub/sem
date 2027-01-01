#!/usr/bin/env bash
# イベントのロールバック実行（QRQ18）を、指定した1イベントだけ有効にする／元へ戻す（設定は SEM_EVENT_ROLLBACK_EVENTS の1項目だけ）。
# 既定は確認だけ（何も変更しない）。変更は --enable --event <イベントID>／--disable を付けたときだけ。
#
# 確認だけ（NASのホストで。root が必要）:
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/event-rollback-switch.sh | sudo bash
# 有効にする（検証用イベントのIDだけ。SEMのコンテナだけを作り直す）:
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/event-rollback-switch.sh | sudo bash -s -- --enable --event <イベントID>
# 元に戻す（SEM_EVENT_ROLLBACK_EVENTS を消してSEMのコンテナだけを作り直す。別の枠で実行）:
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/event-rollback-switch.sh | sudo bash -s -- --disable
#
# 動きは sheet-import-switch.sh と同じ：更新の最中なら終わるまで待つ（上限40分）／更新役を一時停止／更新役の設定のうち最初のcomposeファイルの
# environment の SEM_EVENT_ROLLBACK_EVENTS だけを足す／消す／compose の構文確認／SEMのコンテナだけ作り直し／準備完了とコンテナの変数を確認。
# 失敗したら退避した設定へ戻して作り直す。データ・鍵・/secrets には触れない。全イベントで有効にする SEM_EVENT_ROLLBACK=1 はこのスクリプトでは扱わない。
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
EVENT=
while [ $# -gt 0 ]; do
  case "$1" in
    --enable) mode=enable; shift ;;
    --event) EVENT=${2:-}; shift 2 ;;
    --disable) mode=disable; shift ;;
    --wait) WAIT_MINUTES=${2:-}; printf '%s' "$WAIT_MINUTES" | grep -qE '^[0-9]+$' || die "--wait は分（整数）です"; shift 2 ;;
    *) die "不明な引数: $1" ;;
  esac
done
if [ "$mode" = enable ]; then
  printf '%s' "$EVENT" | grep -qE '^[A-Za-z0-9_-]{1,64}$' || die "--enable には --event <イベントID>（英数字・-・_、64文字以下）が要ります"
elif [ -n "$EVENT" ]; then die "--event は --enable と一緒に使います"; fi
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
KEEP="$STATE/event-rollback-backup"

compose() {
  local args=("$DOCKER" compose --project-name "$PROJECT" --project-directory "$PDIR")
  local f; for f in "${FILES[@]}"; do args+=(-f "$f"); done
  [ -z "$ENVFILE" ] || args+=(--env-file "$ENVFILE")
  [ ! -f "$OVERRIDE" ] || args+=(-f "$OVERRIDE")
  "${args[@]}" "$@"
}


# 設定ファイル（JSON）の SEM_EVENT_ROLLBACK_EVENTS を確かめる／足す／消す。足すのは指定したイベントID（英数字・-・_）だけ。
# scan: 各ファイルに SEM_EVENT_ROLLBACK_EVENTS が「ある／ない」。set: 最初のcomposeファイルのSEMサービスへ足す。unset: すべてのファイルから消す。
edit() { python3 -I - "$@" <<'PY'
import json, os, sys, tempfile
action, path, service = sys.argv[1], sys.argv[2], sys.argv[3]
KEY = 'SEM_EVENT_ROLLBACK_EVENTS'
VAL = sys.argv[4] if len(sys.argv) > 4 else ''
try: doc = json.load(open(path, 'r', encoding='utf-8'))
except Exception: print('UNREADABLE'); sys.exit(3)
svc = (doc.get('services') or {}).get(service)
if not isinstance(svc, dict): print('NOSERVICE'); sys.exit(0)
env = svc.get('environment')
present = (isinstance(env, dict) and KEY in env) or (isinstance(env, list) and any(str(x).split('=', 1)[0] == KEY for x in env))
changed = False
if action == 'set':
    if env is None: env = svc['environment'] = {}
    if isinstance(env, dict):
        if env.get(KEY) != VAL: env[KEY] = VAL; changed = True
    else:
        new = [x for x in env if str(x).split('=', 1)[0] != KEY] + [KEY + '=' + VAL]
        if sorted(new) != sorted(env): svc['environment'] = new; changed = True
if action == 'unset' and present:
    if isinstance(env, dict): del env[KEY]
    else: svc['environment'] = [x for x in env if str(x).split('=', 1)[0] != KEY]
    changed = True
print('PRESENT' if present else 'ABSENT')
if changed:
    st = os.stat(path)
    fd, tmp = tempfile.mkstemp(dir=os.path.dirname(path), prefix='.eventrollback-')
    with os.fdopen(fd, 'w', encoding='utf-8') as f: f.write(json.dumps(doc, ensure_ascii=False, indent=2) + '\n')
    os.chown(tmp, st.st_uid, st.st_gid); os.chmod(tmp, st.st_mode & 0o7777)
    os.replace(tmp, path)
    print('CHANGED')
PY
}

ALL=("${FILES[@]}")

# コンテナの環境の照合：有効にするときは指定のIDと一致、それ以外は（値を問わず）この変数があるか。
if [ "$mode" = enable ]; then CONTAINER_PATTERN="^SEM_EVENT_ROLLBACK_EVENTS=$EVENT\$"; else CONTAINER_PATTERN="^SEM_EVENT_ROLLBACK_EVENTS="; fi
cid_now() { compose ps -q "$SERVICE" 2>/dev/null | head -n 1; }
container_has() { local cid; cid=$(cid_now); [ -n "$cid" ] && "$DOCKER" inspect "$cid" --format '{{range .Config.Env}}{{println .}}{{end}}' | grep -q "$CONTAINER_PATTERN"; }

report() {
  echo "== 設定ファイル（更新役が使うもの）"
  local f out
  for f in "${ALL[@]}"; do
    out=$(edit scan "$f" "$SERVICE") || { echo "  $f: 読めません（JSONではない形式。手で確認が必要）"; continue; }
    echo "  $f: SEM_EVENT_ROLLBACK_EVENTS $(printf '%s\n' "$out" | grep -q '^PRESENT' && echo あり || echo なし)"
  done
  echo "== 稼働中のコンテナ"
  if container_has; then echo "      SEM_EVENT_ROLLBACK_EVENTS が設定されています（指定イベントだけロールバック実行が有効）"; else echo "      SEM_EVENT_ROLLBACK_EVENTS は設定されていません（ロールバック実行は無効）"; fi
}

if [ "$mode" = check ]; then
  report
  echo
  echo "確認だけです（何も変更していません）。有効にするには --enable、元に戻すには --disable を付けて実行します（別々に実行してください）。"
  exit 0
fi

# ---- 変更する（--enable／--disable）。共通：更新の最中なら中止、更新役を一時停止して、終わったら元の状態へ。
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


restore_files() {  # $1=退避ディレクトリ
  local dir=$1 orig n=0
  while IFS= read -r orig; do
    n=$((n+1)); cp -p "$dir/f$n" "$orig" || return 1
  done < "$dir/files.list"
}

# --enable／--disable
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

changed=0
if [ "$mode" = enable ]; then
  out=$(edit set "${ALL[0]}" "$SERVICE" "$EVENT") || die "編集に失敗しました: ${ALL[0]}（退避は $dir）"
  printf '%s\n' "$out" | grep -q '^CHANGED' && changed=1
  printf '%s\n' "$out" | grep -q '^NOSERVICE' && die "設定に $SERVICE のサービスがありません（何も変更していません）"
else
  for f in "${ALL[@]}"; do
    out=$(edit unset "$f" "$SERVICE") || die "編集に失敗しました: $f（退避は $dir）"
    printf '%s\n' "$out" | grep -q '^CHANGED' && changed=1
  done
fi
if [ "$changed" -eq 0 ]; then
  # 設定は変わらない。コンテナが設定と食い違っているとき（設定にはあるがコンテナにない／その逆）だけ作り直す。
  if [ "$mode" = enable ] && container_has; then echo "すでに有効です（設定は変更していません）。コンテナの作り直しも行いません。"; exit 0; fi
  if [ "$mode" = disable ] && ! container_has; then echo "すでに無効です（設定は変更していません）。コンテナの作り直しも行いません。"; exit 0; fi
  echo "設定は変更していませんが、コンテナと食い違っているため作り直します"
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
if [ "$mode" = enable ]; then
  container_has || fail "作り直したコンテナに SEM_EVENT_ROLLBACK_EVENTS=$EVENT がありません"
  echo "完了: イベント $EVENT だけロールバック実行を有効にしました（SEMは準備完了）"
  echo "元へ戻す（別の枠で）: curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/event-rollback-switch.sh | sudo bash -s -- --disable"
else
  if container_has; then fail "作り直したコンテナにまだ SEM_EVENT_ROLLBACK_EVENTS が残っています"; fi
  echo "完了: ロールバック実行を無効に戻しました（SEMは準備完了）"
fi
exit 0
