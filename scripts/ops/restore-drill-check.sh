#!/usr/bin/env bash
# restore-drill.sh の流れを、root 以外の実行者・偽の docker で通しで確かめる（コンテナ内の実動作は対象外）。
# 偽の docker は「root コンテナで chown した」状態を、実行者の書き込み権限を外して再現する（実行者は chown できないため）。
# 確かめること：コピーは所有変更の前／app 実行は所有変更の後／終了時（成功・失敗とも）作業領域が残らない／0777 にしない。
set -uo pipefail
[ "$(id -u)" != 0 ] || { echo "root 以外で実行してください" >&2; exit 2; }
t=$(mktemp -d); trap 'chmod -R u+rwx "$t" 2>/dev/null; rm -rf "$t"' EXIT
mkdir -p "$t/bk/auto-20260101T000000000" "$t/tmp" "$t/bin"; echo '{}' >"$t/bk/auto-20260101T000000000/verified.json"
cat >"$t/bin/docker" <<'DK'
#!/usr/bin/env bash
[ "$1" = run ] || exit 1
w=""; sv=""; root=0; args=("$@")
for ((i=0;i<${#args[@]};i++)); do
  [ "${args[i]}" = --user ] && [ "${args[i+1]}" = root ] && root=1
  [ "${args[i]}" = -v ] && case "${args[i+1]}" in *:/w) w=${args[i+1]%:/w} ;; *:/src:ro) sv=${args[i+1]%:/src:ro} ;; esac
done
if [ "$root" = 1 ]; then
  case "${args[*]}" in
    *"/src"*) # 置き場を :ro で読む呼び出し：コンテナ内のパスを実パスへ読み替えて実行する（-c の次が本文、その次が $0）
      for ((i=0;i<${#args[@]};i++)); do [ "${args[i]}" = -c ] && { body=${args[i+1]}; arg0=${args[i+2]:-}; break; }; done
      body=${body//\/src/$sv}; body=${body//\/w\//$w/}
      /bin/sh -c "$body" "$arg0"; exit $? ;;
    *"rm -rf"*) chmod -R u+rwx "$w"; rm -rf "$w/data" "$w/pre" "$w/backup"; echo cleanup >>"$FAKE_LOG" ;;
    *) chmod -R a-w "$w/data" "$w/pre" "$w/backup"; chmod 500 "$w/data" "$w/pre" "$w/backup"; echo prepare >>"$FAKE_LOG" ;;
  esac
  exit 0
fi
# app 実行：所有後の領域が 0777 でないこと、実行者が書けない（=app の所有に変わった）ことを確かめる。
for d in data pre backup; do
  m=$(for a in "${args[@]}"; do case "$a" in *":/$d") echo "${a%:/$d}"; esac; done)
  [ -n "$m" ] && [ "$(stat -c %a "$m")" = 500 ] || { echo "権限が想定外: $d" >&2; exit 1; }
done
echo "op ${args[*]: -2}" >>"$FAKE_LOG"; [ "${FAKE_FAIL:-0}" = 1 ] && exit 1; exit 0
DK
chmod +x "$t/bin/docker"
here=$(cd "$(dirname "$0")" && pwd); rc=0
for fail in 0 1; do
  : >"$t/log"; rm -rf "$t/tmp"/*
  FAKE_LOG="$t/log" FAKE_FAIL=$fail DRILL_DOCKER="$t/bin/docker" TMPDIR="$t/tmp" bash "$here/restore-drill.sh" --image x --backup-dir "$t/bk" >/dev/null 2>&1; st=$?
  [ "$fail" = 0 ] && [ "$st" != 0 ] && { echo "NG: 成功時の終了コード $st"; rc=1; }
  [ "$fail" = 1 ] && [ "$st" = 0 ] && { echo "NG: 失敗時に成功終了"; rc=1; }
  grep -q '^prepare' "$t/log" && grep -q '^cleanup' "$t/log" || { echo "NG: prepare/cleanup が呼ばれない (fail=$fail)"; rc=1; }
  [ -z "$(ls -A "$t/tmp")" ] || { echo "NG: 作業領域が残った (fail=$fail)"; rc=1; }
done
[ "$rc" = 0 ] && echo "OK: restore-drill（root以外・偽docker）"
exit "$rc"
