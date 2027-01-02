#!/usr/bin/env bash
# 検証用：公開版（NASで動いているSEM）のデータを全部リセットし、初回設定の画面からやり直せる状態にする。
# 既定は確認だけ（何も変更しない）。変更は --reset／--finish／--restore／--purge を付けたときだけ。
#
# 確認だけ（NASのホストで。root が必要）:
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/reset-data.sh | sudo bash
# リセットする（空にする前に、いまのデータを1か所へ退避する。初回設定が終わるまで待ち、終わったら更新役を再開する）:
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/reset-data.sh | sudo bash -s -- --reset
# 途中で画面を閉じたとき（初回設定のコードを表示し、終わったら更新役を再開する。別の枠で実行）:
#   … | sudo bash -s -- --finish
# リセット前へ戻す（いちばん新しい退避。いまのデータは先に別の退避へ移す。別の枠で実行）:
#   … | sudo bash -s -- --restore
# 退避を完全に消す（元に戻せない。別の枠で実行）:
#   … | sudo bash -s -- --purge
#
# 空にするもの：SEMのコンテナの /data（DB＝アカウント・イベント・設定・履歴、鍵、起動時の保全）と /backup（日次・手動・設定などのバックアップ）の中身。
# 作り直すもの：Push用の秘密鍵と公開鍵（前の鍵は消し、同じ場所へ新しい鍵を作る。設定の公開鍵も書き換える）。
# 外す設定：あとから足した環境変数（SEM_SHEET_IMPORT・SEM_EVENT_ROLLBACK・SEM_EVENT_ROLLBACK_EVENTS・SEM_MAIL_*）。
# 片付けるもの：更新役（sem-cd）の更新前バックアップと、ほかの運用スクリプトが残した設定の控え（退避へ移す）。
# 残すもの：SEMと自動更新が動くのに要る設定（公開URL・保存先・信頼プロキシ・Pushの連絡先・マウント・更新役の設定とプログラム）、イメージ。
# 退避先：更新役の backup_root の reset-<UTC時刻>（root だけが読める。DBと鍵を含むので秘密として扱う）。更新役の整理では消えない。
# 途中で失敗したら、退避から元へ戻して起動し直す。秘密値や保存した中身は表示しない（初回設定のコードだけは、入力に必要なので表示する）。
set -uo pipefail
export PATH=${CHECK_PATH:-/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin}
umask 077
CONFIG=${CHECK_CONFIG:-/etc/sem-cd/config.json}
SEMCD=${CHECK_SEMCD:-/usr/local/sbin/sem-cd}
DOCKER=${CHECK_DOCKER:-docker}
CURL=${CHECK_CURL:-curl}
SLEEPER=${CHECK_SLEEPER:-sleep}
START_TRIES=${CHECK_START_TRIES:-60}   # 起動の確認（5秒おき）
SETUP_MINUTES=${CHECK_SETUP_MINUTES:-90} # 初回設定が終わるのを待つ上限（分）
WAIT_MINUTES=40                        # 更新の最中なら、終わるまで待つ上限（分）
SELF='curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/reset-data.sh | sudo bash'

die() { echo "中止: $*" >&2; exit 1; }

# 更新役の固定設定から、名前とパスだけを読む。
cfg() { python3 -I -c 'import json,sys
v=json.load(open(sys.argv[1])).get(sys.argv[2],"")
print("\n".join(v) if isinstance(v,list) else (v or ""))' "$CONFIG" "$1"; }

compose() {
  local args=("$DOCKER" compose --project-name "$PROJECT" --project-directory "$PDIR") f
  for f in "${FILES[@]}"; do args+=(-f "$f"); done
  [ -z "$ENVFILE" ] || args+=(--env-file "$ENVFILE")
  [ ! -f "$STATE/image.override.json" ] || args+=(-f "$STATE/image.override.json")
  "${args[@]}" "$@"
}

insp() { "$DOCKER" inspect -f "$1" "$CID" 2>/dev/null; }
envof() { insp '{{range .Config.Env}}{{println .}}{{end}}' | grep -m1 "^$1=" | cut -d= -f2-; }
running() { [ "$(insp '{{.State.Running}}')" = true ]; }

# 設定ファイル（JSON）のSEMサービスの環境変数を調べる／書き換える。値は表示しない（出すのは外す変数の名前と、公開鍵の有無だけ）。
edit_config() { # $1=scan|apply $2=今の公開鍵 $3=新しい公開鍵
  python3 -I -c 'import json,re,sys
action,service,old,new=sys.argv[1:5]
DROP=re.compile("SEM_(SHEET_IMPORT|EVENT_ROLLBACK|EVENT_ROLLBACK_EVENTS|MAIL_[A-Z_]+)")
PUB="SEM_PUSH_VAPID_PUBLIC_KEY"
for path in sys.argv[5:]:
    doc=json.load(open(path,encoding="utf-8")); svc=(doc.get("services") or {}).get(service)
    env=svc.get("environment") if isinstance(svc,dict) else None
    if not env: continue
    pairs=list(env.items()) if isinstance(env,dict) else [tuple(str(x).split("=",1)) if "=" in str(x) else (str(x),None) for x in env]
    out=[]; changed=False
    for k,v in pairs:
        if DROP.fullmatch(k): print("DROP "+k); changed=True; continue
        if k==PUB and v is not None and v==old: print("PUB"); v=new; changed=True
        out.append((k,v))
    if action=="apply" and changed:
        svc["environment"]=dict(out) if isinstance(env,dict) else [k if v is None else k+"="+v for k,v in out]
        text=json.dumps(doc,ensure_ascii=False,indent=2)+"\n"
        with open(path,"r+",encoding="utf-8") as f: f.write(text); f.truncate()  # 所有者・権限はそのまま
' "$1" "$SERVICE" "$2" "$3" "${FILES[@]}"
}
extra_names() { insp '{{range .Config.Env}}{{println .}}{{end}}' | cut -d= -f1 | grep -E '^SEM_(SHEET_IMPORT|EVENT_ROLLBACK|EVENT_ROLLBACK_EVENTS|MAIL_[A-Z_]+)$' | sort -u; }

# Push用の鍵と設定ファイルが、このスクリプトで作り直せる形かを確かめる（読み取りだけ）。
inspect_settings() {
  local priv type name src dest rw scan
  PUSH_KEY="" PUSH_PUB=$(envof SEM_PUSH_VAPID_PUBLIC_KEY); priv=$(envof SEM_PUSH_VAPID_PRIVATE_KEY_FILE)
  scan=$(edit_config scan "$PUSH_PUB" "" 2>/dev/null) || die "SEMの設定ファイルを読めません（JSONではない形式）"
  [ "$(printf '%s\n' "$scan" | sed -n 's/^DROP //p' | sort -u)" = "$(extra_names)" ] || die "設定ファイルと、動いているSEMの環境変数が食い違っています"
  [ -n "$priv" ] || return 0
  command -v openssl >/dev/null 2>&1 || die "openssl が見つかりません（Push用の鍵を作り直せません）"
  while IFS='|' read -r type name src dest rw; do
    [ -n "$dest" ] || continue
    case "$priv" in "$dest") PUSH_KEY=$src ;; "$dest"/*) PUSH_KEY="$src${priv#"$dest"}" ;; esac
  done < <(insp '{{range .Mounts}}{{.Type}}|{{.Name}}|{{.Source}}|{{.Destination}}|{{.RW}}{{println}}{{end}}')
  [ -n "$PUSH_KEY" ] && [ -f "$PUSH_KEY" ] && [ ! -L "$PUSH_KEY" ] || die "Push用の秘密鍵の場所が分かりません"
  [ "$(printf '%s\n' "$scan" | grep -c '^PUB$')" = 1 ] || die "Push用の公開鍵を、設定ファイルから見つけられません"
}

renew_settings() { # 新しいPush用の鍵を作り、設定を書き換える（所有者・権限はそのまま）
  local pem="" pub=""
  if [ -n "$PUSH_KEY" ]; then
    pem=$(openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 2>/dev/null) || return 1
    pub=$(printf '%s\n' "$pem" | openssl pkey -pubout -outform DER 2>/dev/null | tail -c 65 | base64 -w0 | tr '+/' '-_' | tr -d '=')
    [[ "$pub" =~ ^[A-Za-z0-9_-]{87}$ ]] || return 1
    printf '%s\n' "$pem" > "$PUSH_KEY" || return 1
  fi
  NEW_PUB=$pub
  edit_config apply "$PUSH_PUB" "$pub" >/dev/null && compose config -q >/dev/null 2>&1
}

# 対象のコンテナと保存先を特定する。想定と違う配置なら、何も変更せずに止まる。
locate() {
  local ids line type name src dest rw p
  ids=$(compose ps -a -q "$SERVICE" 2>/dev/null)
  [ "$(printf '%s\n' "$ids" | grep -c .)" = 1 ] || die "SEMのコンテナを1つに特定できません"
  CID=$ids
  [ "$(insp '{{index .Config.Labels "org.opencontainers.image.source"}}')" = "https://github.com/jp-raub/sem" ] || die "SEMのイメージではありません"
  IMAGE=$(insp '{{.Image}}')
  [ "$(envof SEM_APPLICATION_MODE)" = authenticated ] || die "実認証モードの配置ではありません"
  [ "$(envof SEM_SETUP_WEB)" != disabled ] || die "初回設定の画面が無効（SEM_SETUP_WEB=disabled）です。空にすると起動できなくなります"
  DB=$(envof SEM_AUTH_DATABASE); KEYS=$(envof SEM_AUTH_KEYS_DIRECTORY); BOOT=$(envof SEM_AUTH_BACKUP_DIRECTORY)
  for p in "$DB" "$KEYS" "$BOOT"; do
    printf '%s' "$p" | grep -qE '^/data/[A-Za-z0-9._/-]+$' || die "保存先の設定が想定（/data の中）と違います"
    case "$p/" in *//*|*/../*|*/./*) die "保存先の設定の形が想定と違います" ;; esac
  done
  DATA_MOUNT="" BACKUP_MOUNT="" DATA_SRC="" BACKUP_SRC=""
  while IFS='|' read -r type name src dest rw; do
    case "$dest" in
      /data) [ "$rw" = true ] || die "/data に書き込めない配置です"
        DATA_SRC=$src; [ "$type" = volume ] && DATA_MOUNT=$name || DATA_MOUNT=$src ;;
      /backup) [ "$rw" = true ] || die "/backup に書き込めない配置です"
        BACKUP_SRC=$src; [ "$type" = volume ] && BACKUP_MOUNT=$name || BACKUP_MOUNT=$src ;;
      /data/*|/backup/*) die "/data か /backup の中に、別のマウントがあります（想定外の配置）" ;;
    esac
  done < <(insp '{{range .Mounts}}{{.Type}}|{{.Name}}|{{.Source}}|{{.Destination}}|{{.RW}}{{println}}{{end}}')
  [ -n "$DATA_MOUNT" ] || die "/data のマウントが見つかりません"
  # Push用の秘密鍵などが /data・/backup の中にあると、一緒に消してしまう。
  case "$(envof SEM_PUSH_VAPID_PRIVATE_KEY_FILE)" in /data/*|/backup/*) die "Push用の秘密鍵が /data か /backup の中にあります。先に別の場所へ移してください" ;; esac
  # 退避先が、空にする場所の中にあってはならない。
  local root s; root=$(realpath "$BACKUP_ROOT") || die "退避先が見つかりません"
  for s in "$DATA_SRC" "$BACKUP_SRC"; do
    [ -n "$s" ] || continue
    s=$(realpath -m "$s"); case "$root/" in "$s"/*) die "退避先が、空にする場所の中にあります（想定外の配置）" ;; esac
  done
  AREAS=(data); [ -z "$BACKUP_MOUNT" ] || AREAS+=(backup)
  inspect_settings
}

mount_of() { [ "$1" = data ] && printf '%s' "$DATA_MOUNT" || printf '%s' "$BACKUP_MOUNT"; }
# 同じイメージの使い捨てコンテナ（root・通信なし）で、対象の1か所だけを /area に見せて操作する。/secrets などは見せない。
box() { # $1=data|backup $2=ro|rw $3…=コマンド
  local area=$1 mode=$2; shift 2
  "$DOCKER" run --rm -i --network none --user 0 --workdir / -v "$(mount_of "$area"):/area:$mode" --entrypoint "$1" "$IMAGE" "${@:2}"
}
count_files() { box "$1" ro find /area -type f </dev/null 2>/dev/null | grep -c . ; }
has_db() { box data ro test -s "/area/${DB#/data/}" </dev/null 2>/dev/null; }

empty_area() { # フォルダーの骨組み（所有者・権限）は残し、中身だけを消す
  local area=$1 keep=() p
  if [ "$area" = data ]; then
    for p in "$(dirname "$DB")" "$KEYS" "$BOOT"; do
      while [ "$p" != /data ] && [ "$p" != / ]; do keep+=(! -path "/area/${p#/data/}"); p=$(dirname "$p"); done
    done
  fi
  box "$area" rw find /area -mindepth 1 -depth "${keep[@]}" -delete </dev/null || return 1
  [ -z "$(box "$area" ro find /area -mindepth 1 ! -type d </dev/null)" ]
}

archive() { # $1=退避の種類（reset／before-restore）。成功すると ARCHIVE に場所が入る
  local dir area
  dir="$BACKUP_ROOT/$1-$(date -u +%Y%m%dT%H%M%SZ)"
  mkdir -m 0700 "$dir" || return 1
  PARTIAL=$dir
  for area in "${AREAS[@]}"; do
    box "$area" ro tar -C /area --numeric-owner -cf - . </dev/null > "$dir/$area.tar" || return 1
    python3 -I -c 'import sys,tarfile
n=0
with tarfile.open(sys.argv[1],"r:") as t:
    for m in t:
        n+=1
        if m.isfile():
            f=t.extractfile(m)
            while f.read(1<<20): pass
sys.exit(0 if n else 1)' "$dir/$area.tar" || return 1
  done
  # 設定ファイルとPush用の秘密鍵（元の場所も控える）
  local f n=0
  mkdir "$dir/files" || return 1
  for f in "${FILES[@]}" ${PUSH_KEY:+"$PUSH_KEY"}; do
    n=$((n + 1)); cp -p -- "$f" "$dir/files/$n" && printf '%s\n' "$f" >> "$dir/files/list" || return 1
  done
  (cd "$dir" && find . -type f ! -name SHA256SUMS -exec sha256sum {} + > SHA256SUMS && sync) || return 1
  PARTIAL="" ARCHIVE=$dir
}

put_back() { # $1=退避の場所
  local area f n=0
  (cd "$1" && sha256sum -c --quiet SHA256SUMS) || return 1
  while IFS= read -r f; do n=$((n + 1)); cat -- "$1/files/$n" > "$f" || return 1; done < "$1/files/list"
  for area in "${AREAS[@]}"; do
    [ -f "$1/$area.tar" ] || continue
    box "$area" rw find /area -mindepth 1 -delete </dev/null || return 1
    box "$area" rw tar -C /area --numeric-owner -xpf - < "$1/$area.tar" || return 1
  done
}

# 更新役の更新前バックアップと、ほかの運用スクリプトが残した設定の控えを、退避へ移す／退避から戻す。
updater_backups() { find "$1" -mindepth 1 -maxdepth 1 -type d 2>/dev/null | grep -E '/[0-9]{8}T[0-9]{6}Z-[0-9a-f]{12}$'; }
NOTES=(sheet-import-backup event-rollback-backup mail-env-backup)
move_into() { # $1=移す先（なければ作る）。標準入力は移すもの。同じ名前があれば移さない
  local p
  while IFS= read -r p; do mkdir -p -m 0700 "$1" && [ ! -e "$1/$(basename "$p")" ] && mv -- "$p" "$1/" || return 1; done
}
tuck_away() {
  local d
  updater_backups "$BACKUP_ROOT" | move_into "$ARCHIVE/updater" || return 1
  for d in "${NOTES[@]}"; do [ ! -d "$STATE/$d" ] || printf '%s\n' "$STATE/$d" | move_into "$ARCHIVE/notes" || return 1; done
}
bring_out() { # $1=退避の場所
  local d
  updater_backups "$1/updater" | move_into "$BACKUP_ROOT" || return 1
  for d in "${NOTES[@]}"; do [ ! -d "$1/notes/$d" ] || find "$1/notes/$d" -mindepth 1 -maxdepth 1 | move_into "$STATE/$d" || return 1; done
}

health() { # 200 なら ready、503 なら固定語、それ以外は空
  local ip body code
  ip=$(insp '{{range .NetworkSettings.Networks}}{{.IPAddress}} {{end}}' | awk '{print $1}')
  [ -n "$ip" ] || return 0
  body=$("$CURL" -s --noproxy "$ip" -m 4 -w '\n%{http_code}' "http://$ip:8080/health/ready" 2>/dev/null) || return 0
  code=${body##*$'\n'}
  case "$code" in 200) echo ready ;; 503) printf '%s' "$body" | grep -o '"status":"[a-z-]*"' | head -n 1 | cut -d'"' -f4 ;; esac
}
# いまの設定でコンテナを作り直す（更新役と同じ引数。イメージは同じもの）。
recreate() {
  compose up -d --no-build --no-deps --pull never --force-recreate "$SERVICE" >/dev/null 2>&1 || return 1
  CID=$(compose ps -a -q "$SERVICE" 2>/dev/null | head -n 1)
  [ -n "$CID" ] && [ "$(insp '{{.Image}}')" = "$IMAGE" ]
}
start_and_wait() { # $1=期待する語（|区切り） $2=same なら作り直さず、同じコンテナを起動する
  local i
  STARTED=$(date +%s)
  if [ "${2:-}" = same ]; then "$DOCKER" start "$CID" >/dev/null || return 1; else recreate || return 1; fi
  for i in $(seq 1 "$START_TRIES"); do
    WORD=$(health)
    if [ -n "$WORD" ]; then case "|$1|" in *"|$WORD|"*) return 0 ;; esac; fi
    running || return 1
    "$SLEEPER" 5
  done
  return 1
}
stop_app() {
  if running; then "$DOCKER" stop -t 60 "$CID" >/dev/null || return 1; fi
  ! running
}

read_status() {
  local st
  st=$("$SEMCD" status 2>/dev/null) || die "sem-cd status を読めません"
  { read -r PHASE; read -r PAUSED; read -r BLOCKED; read -r INPROG; } < <(printf '%s' "$st" | python3 -I -c 'import json,sys
d=json.load(sys.stdin)
for k in ("phase","paused","blocked","in_progress"):
    v=d.get(k); print(v if isinstance(v,str) else json.dumps(v))') || die "sem-cd status の出力を読めません"
}
# 更新の最中なら終わるまで待ち、更新役を一時停止する（pause は更新と同時には成功しない）。
hold_updater() {
  local waited=0
  read_status
  while [ "$INPROG" = true ]; do
    [ "$waited" -lt $((WAIT_MINUTES * 60)) ] || die "更新が${WAIT_MINUTES}分たっても終わりません。何も変更していません。あとでやり直してください"
    echo "更新の最中です（$PHASE）。終わるまで待ちます（$((waited / 60))分経過）"
    "$SLEEPER" 15; waited=$((waited + 15)); read_status
  done
  [ "$BLOCKED" = false ] || die "更新役が止まっています（phase=$PHASE）。先にこの状態を解消してください。何も変更していません"
  case "$PHASE" in stopping|backup|activating|health|migrating|interrupted) die "更新の途中（phase=$PHASE）で止まった状態が残っています。何も変更していません" ;; esac
  WAS_PAUSED=$PAUSED
  [ "$PAUSED" = true ] || "$SEMCD" pause >/dev/null || die "更新役の一時停止に失敗しました。何も変更していません。あとでやり直してください"
  locate  # 待っている間の更新でコンテナが入れ替わっていることがある
}
release_updater() {
  if [ "${WAS_PAUSED:-false}" = true ]; then echo "更新役は、始める前から一時停止中だったので、そのままにします（再開: sudo sem-cd resume）"
  elif "$SEMCD" resume >/dev/null; then echo "更新役（sem-cd）を再開しました"
  else echo "注意: 更新役の再開に失敗しました。手で: sudo sem-cd resume"; fi
}

check_space() {
  local area kb need=524288 free
  for area in "${AREAS[@]}"; do
    kb=$(box "$area" ro du -sk /area </dev/null | cut -f1); [[ "$kb" =~ ^[0-9]+$ ]] || return 1
    need=$((need + kb + kb / 10))
  done
  free=$(df -Pk "$BACKUP_ROOT" | awk 'NR==2{print $4}')
  [ "$free" -ge "$need" ]
}

back_out() { # まだ空にしていない段階の失敗
  echo "失敗: $1。データは変更していません。元のまま起動し直します" >&2
  [ -z "${PARTIAL:-}" ] || rm -rf -- "$PARTIAL"
  start_and_wait "$ANY" same || echo "起動を確認できません。docker logs と sudo sem-cd status を確認してください" >&2
  release_updater; exit 1
}
roll_back() { # 空にし始めた後の失敗：退避から戻す
  echo "失敗: $1。退避から元へ戻します" >&2
  if stop_app && put_back "$ARCHIVE" && start_and_wait "$ANY"; then
    echo "元のデータで復旧しました（退避も残しています: $ARCHIVE）" >&2; release_updater
  else
    echo "元へ戻せませんでした。更新役は一時停止のままです。退避は残っています（消さないでください）: $ARCHIVE" >&2
  fi
  exit 1
}

setup_code() { "$DOCKER" logs ${STARTED:+--since "$STARTED"} "$CID" 2>&1 | grep -o 'SEM_SETUP_CODE code=[0-9A-Z-]*' | tail -n 1 | sed 's/.*code=//'; }
wait_setup() { # 初回設定が終わるのを待ち、終わったら更新役を再開する
  local origin shown="" code i word
  exec 9>&-  # 待つだけの間は、ほかの操作（--finish・--restore）を妨げない
  origin=$(envof SEM_AUTH_ORIGIN)
  echo
  echo "$origin を開き、下のコードを入れて初回設定を進めてください。この画面は開いたままにします（最大${SETUP_MINUTES}分待ちます）。"
  echo "閉じてしまったら、次を実行すると続きから待てます: $SELF -s -- --finish"
  for i in $(seq 1 $((SETUP_MINUTES * 12))); do
    word=$(health)
    if [ "$word" = ready ]; then
      echo "初回設定が終わり、SEMが通常どおり起動しました。管理者のパスキー登録は、届いたメールのリンクから行います。"
      release_updater; return 0
    fi
    code=$(setup_code)
    if [ "$word" = setup-pending ] && [ -n "$code" ] && [ "$code" != "$shown" ]; then echo "初回設定のコード: $code （30分有効）"; shown=$code; fi
    running || { echo "SEMのコンテナが止まりました。docker logs を確認してください。更新役は一時停止のままです" >&2; return 1; }
    "$SLEEPER" 5
  done
  echo "まだ初回設定が終わっていません。更新役は一時停止のままです。終わったら実行: $SELF -s -- --finish" >&2
  return 1
}

archives() { find "$BACKUP_ROOT" -mindepth 1 -maxdepth 1 -type d -name "$1" 2>/dev/null | grep -E '/(reset|before-restore)-[0-9]{8}T[0-9]{6}Z$' | sort; }

do_check() {
  local area a n
  read_status
  echo "== 対象"
  echo "  $(envof SEM_AUTH_ORIGIN)（コンテナ $(insp '{{.Name}}' | tr -d /)）"
  echo "  状態: $(health | grep . || echo 応答なし)／更新役: phase=$PHASE paused=$PAUSED blocked=$BLOCKED"
  echo "== リセットで空になるもの（空にする前に退避する）"
  for area in "${AREAS[@]}"; do
    [ "$area" = data ] && a="アカウント・イベント・設定・履歴・鍵" || a="画面に出るバックアップすべて"
    echo "  /$area（$a）: $(count_files "$area")ファイル、$(box "$area" ro du -sh /area </dev/null | cut -f1)"
  done
  n=$(updater_backups "$BACKUP_ROOT" | grep -c .)
  echo "  自動更新が更新前に取ったバックアップ: ${n}件"
  echo "  あとから足した設定: $(extra_names | paste -sd ' ' - | grep . || echo なし)"
  echo "== 新しく作り直すもの"
  [ -n "$PUSH_KEY" ] && echo "  Push用の秘密鍵と公開鍵" || echo "  なし（Pushは未設定）"
  echo "== そのまま残るもの"
  echo "  SEMと自動更新が動くのに要る設定（公開URL・保存先・プロキシ・マウントなど）"
  if [ -n "$PUSH_KEY" ]; then
    a=$(find "$(dirname "$PUSH_KEY")" -mindepth 1 -maxdepth 1 ! -path "$PUSH_KEY" -printf '%f ' 2>/dev/null)
    [ -z "$a" ] || echo "  Push用の秘密鍵と同じ場所にある、ほかのファイル: $a"
  fi
  echo "== 退避（これまでのリセット）"
  a=$(archives '*'); [ -n "$a" ] && printf '%s\n' "$a" | sed 's/^/  /' || echo "  なし"
  check_space && echo "退避先の空き容量: 足ります" || echo "退避先の空き容量: 足りません（リセットは始まりません）"
  echo; echo "確認だけです（何も変更していません）。"
}

do_reset() {
  hold_updater
  has_db || { release_updater; die "データがすでにありません（初回設定待ちの状態です）。コードは --finish で表示できます"; }
  check_space || { release_updater; die "退避先の空き容量が足りないか、大きさを調べられません。何も変更していません"; }
  trap '' INT TERM HUP PIPE  # ここから起動の確認までは、画面を閉じても途中で止めない
  echo "SEMを止めて、いまのデータを退避します"
  stop_app || back_out "コンテナを止められません"
  archive reset || back_out "退避に失敗しました"
  echo "退避しました: $ARCHIVE"
  local area
  for area in "${AREAS[@]}"; do empty_area "$area" || roll_back "/$area を空にできません"; done
  renew_settings || roll_back "Push用の鍵と設定を作り直せません"
  echo "空にしました。起動し直します"
  start_and_wait setup-pending || roll_back "初回設定の画面が起動しません"
  [ "$(envof SEM_PUSH_VAPID_PUBLIC_KEY)" = "$NEW_PUB" ] && [ -z "$(extra_names)" ] || roll_back "作り直した設定が、起動したSEMに反映されていません"
  tuck_away || echo "注意: 自動更新のバックアップか設定の控えの一部を、退避へ移せませんでした（リセットは終わっています）"
  trap - INT TERM HUP PIPE
  echo "リセットが終わりました。"
  wait_setup
}

do_finish() {
  read_status; WAS_PAUSED=false
  running || die "SEMのコンテナが動いていません"
  STARTED=""; wait_setup
}

do_restore() {
  local from=${1:-}
  if [ -z "$from" ]; then from=$(archives 'reset-*' | tail -n 1); else
    printf '%s' "$from" | grep -qE '^(reset|before-restore)-[0-9]{8}T[0-9]{6}Z$' || die "退避の名前が不正です"; from="$BACKUP_ROOT/$from"; fi
  [ -n "$from" ] && [ -f "$from/data.tar" ] && [ -f "$from/SHA256SUMS" ] || die "戻せる退避がありません。何も変更していません"
  (cd "$from" && sha256sum -c --quiet SHA256SUMS) || die "退避が壊れています。何も変更していません"
  # リセットの直後は、この処理自身が更新役を一時停止したままのことがある。戻し終えたら再開する。
  hold_updater; WAS_PAUSED=false
  check_space || { release_updater; die "退避先の空き容量が足りないか、大きさを調べられません。何も変更していません"; }
  trap '' INT TERM HUP PIPE
  echo "SEMを止めて、いまのデータを先に退避します"
  stop_app || back_out "コンテナを止められません"
  archive before-restore || back_out "退避に失敗しました"
  echo "いまのデータを退避しました: $ARCHIVE"
  put_back "$from" || roll_back "戻す処理に失敗しました"
  start_and_wait "$ANY" || roll_back "戻したデータで起動しません"
  trap - INT TERM HUP PIPE
  bring_out "$from" || echo "注意: 自動更新のバックアップか設定の控えの一部は、退避に残っています（データは戻っています）"
  echo "戻しました: $(basename "$from")"
  case "$WORD" in migration-*) echo "リセット後に更新があったため、マイグレーションの適用待ちです。画面から適用してください。" ;; esac
  release_updater
}

do_purge() {
  local list d
  list=$(archives '*'); [ -n "$list" ] || { echo "退避はありません（何も変更していません）"; return 0; }
  [ "$(health)" = ready ] || die "SEMが通常どおり動いていないため、退避を消しません（戻せなくなるため）"
  while IFS= read -r d; do rm -rf -- "$d" || die "消せませんでした: $d"; echo "消しました: $d"; done <<< "$list"
  echo "退避を完全に消しました。リセット前へは戻せません。"
}

main() {
  local mode=check name=""
  while [ $# -gt 0 ]; do
    case "$1" in
      --reset|--finish|--purge) [ "$mode" = check ] || die "操作は1つだけ指定してください"; mode=${1#--}; shift ;;
      --restore) [ "$mode" = check ] || die "操作は1つだけ指定してください"; mode=restore; shift
        case "${1:-}" in ''|--*) ;; *) name=$1; shift ;; esac ;;
      *) die "不明な引数: $1" ;;
    esac
  done
  [ "${CHECK_UID:-$(id -u)}" = 0 ] || die "root が必要です（sudo を付けて実行してください）"
  local c; for c in "$DOCKER" python3 "$CURL" sha256sum realpath flock; do command -v "$c" >/dev/null 2>&1 || die "$c が見つかりません（SEMを動かしているホストで実行してください）"; done
  [ -f "$CONFIG" ] || die "更新役の設定が見つかりません: $CONFIG"
  PROJECT=$(cfg project); SERVICE=$(cfg service); PDIR=$(cfg project_directory); ENVFILE=$(cfg env_file); STATE=$(cfg state_directory); BACKUP_ROOT=$(cfg backup_root)
  mapfile -t FILES < <(cfg compose_files)
  [ -n "$PROJECT" ] && [ -n "$SERVICE" ] && [ -n "$STATE" ] && [ -d "$BACKUP_ROOT" ] && [ -n "${FILES[0]:-}" ] || die "更新役の設定を読めません"
  ANY='ready|migration-held|migration-applying|migration-failed|setup-pending'
  NEW_PUB="" STARTED="" PARTIAL="" ARCHIVE="" WORD=""
  if [ "$mode" != check ] && [ "$mode" != finish ]; then
    exec 9>"$STATE/reset-data.lock" && flock -n 9 || die "このスクリプトが別の画面で動いています（先にそちらを Ctrl+C で閉じてください）"
  fi
  locate
  case "$mode" in check) do_check ;; reset) do_reset ;; finish) do_finish ;; restore) do_restore "$name" ;; purge) do_purge ;; esac
}
# 取得が途中で切れたときに一部だけ実行しないよう、最後の行まで届いてから始める。
main "$@"; exit $?
