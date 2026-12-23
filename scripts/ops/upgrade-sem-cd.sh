#!/usr/bin/env bash
# sem-cd（更新役）のコードだけを、指定したコミットの版へ入れ替える。戻すときも同じ1行（古いコミットを指定）。
# アプリ・データ・設定（/etc/sem-cd）・鍵には触れない。入れ替えるのは /opt/sem-cd と /usr/local/sbin/sem-cd とsystemdの2ファイルだけ（scripts/cd/install.sh の再実行）。
#
# 使い方（NASのホストで。root が必要）:
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/upgrade-sem-cd.sh | sudo bash -s -- --rev <40桁のコミット>
# 直前のコードに戻す（この入れ替えの前に自動で退避した版）:
#   curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/upgrade-sem-cd.sh | sudo bash -s -- --restore-last
#
# 動き：更新の最中なら中止／入れ替え前の一時停止状態を覚える／コードを退避／指定コミットの scripts/cd を取得して
# 構文を確かめ install.sh を実行／入れ替え前が「稼働中」だったときだけ再開（元から停止中なら停止のまま）／状態を表示。
set -euo pipefail
export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
CHECK_REPO_URL=${CHECK_REPO_URL:-https://codeload.github.com/jp-raub/sem/tar.gz}
SEMCD=${CHECK_SEMCD:-/usr/local/sbin/sem-cd}
OPT=${CHECK_OPT:-/opt/sem-cd}
KEEP=${CHECK_KEEP:-/var/lib/sem-cd}

die() { echo "中止: $*" >&2; exit 1; }
[ "${CHECK_UID:-$(id -u)}" = 0 ] || die "root が必要です（sudo を付けて実行してください）"

mode=""; rev=""
while [ $# -gt 0 ]; do
  case "$1" in
    --rev) rev=${2:-}; mode=rev; shift 2 ;;
    --restore-last) mode=restore; shift ;;
    *) die "不明な引数: $1" ;;
  esac
done
[ -n "$mode" ] || die "--rev <40桁のコミット> か --restore-last を指定してください"
[ "$mode" != rev ] || printf '%s' "$rev" | grep -qE '^[0-9a-f]{40}$' || die "--rev は40桁の小文字16進のコミットです"
[ -x "$SEMCD" ] || die "sem-cd が入っていません（初回の導入は scripts/cd/install.sh を使います）"

st=$("$SEMCD" status 2>/dev/null) || die "sem-cd status を読めません"
# 最上位の項目だけを読む（last_update／timings の中にも "phase" があるため、行の検索では取り違える）。
field() { printf '%s' "$st" | python3 -I -c 'import json,sys
try: d=json.load(sys.stdin)
except Exception: sys.exit(0)
k=sys.argv[1]
if not isinstance(d,dict) or k not in d: sys.exit(0)
v=d[k]
print(v if isinstance(v,str) else json.dumps(v,ensure_ascii=False))' "$1" ; }
printf '%s' "$st" | python3 -I -c 'import json,sys; assert isinstance(json.load(sys.stdin),dict)' 2>/dev/null || die "sem-cd status の出力をJSONとして読めません"
phase=$(field phase); paused=$(field paused)
case "$phase" in stopping|backup|activating|health|migrating) die "更新の最中です（phase=$phase）。終わってからやり直してください" ;; esac
echo "入れ替え前: phase=$phase paused=$paused"

ts=$(date -u +%Y%m%dT%H%M%S%N)   # 同じ秒に続けて実行しても退避先が衝突しない（ナノ秒つき）
backup="$KEEP/code-before-$ts"
if [ "$mode" = restore ]; then
  last=$(ls -1d "$KEEP"/code-before-* 2>/dev/null | sort | tail -n 1 || true)
  [ -n "$last" ] || die "退避した版がありません（--rev で戻す版のコミットを指定してください）"
  src=$last
  echo "退避した版へ戻します: $(basename "$last")"
else
  work=$(mktemp -d)
  trap 'rm -rf "$work"' EXIT
  echo "取得: $rev"
  curl -fsSL "$CHECK_REPO_URL/$rev" | tar -xz -C "$work" --strip-components=1 --wildcards '*/scripts/cd/*' || die "取得に失敗しました（コミットが無いか、ネットワーク）"
  src="$work/scripts/cd"
  [ -f "$src/updater.py" ] && [ -f "$src/install.sh" ] || die "取得した内容に scripts/cd がありません"
  for f in updater.py release_gate.py initialize.py; do python3 -I -m py_compile "$src/$f" || die "$f の構文が不正です"; done
fi

# 現在のコードを退避（戻す用）。
install -d -m 0700 "$backup"
cp -a "$OPT/." "$backup/" 2>/dev/null || true
cp -a "$SEMCD" "$backup/sem-cd.bin" 2>/dev/null || true
echo "現在のコードを退避: $backup"

if [ "$mode" = restore ]; then
  own=""; [ "$(id -u)" = 0 ] && own="-o root -g root"   # 実機では root。検査（一般ユーザー）では所有者を変えない
  for f in updater.py release_gate.py initialize.py; do [ -f "$src/$f" ] && install $own -m 0644 "$src/$f" "$OPT/$f"; done
  [ -f "$src/sem-cd.bin" ] && install $own -m 0755 "$src/sem-cd.bin" "$SEMCD"
else
  [ "$paused" = true ] || "$SEMCD" pause >/dev/null || die "一時停止に失敗しました（更新が動いている可能性。あとでやり直してください）"
  bash "$src/install.sh" >/dev/null || die "install.sh が失敗しました。戻すには: --restore-last"
fi
if [ "$paused" != true ]; then "$SEMCD" resume >/dev/null || die "再開に失敗しました。手で: sudo sem-cd resume"; fi
echo "入れ替え後:"
"$SEMCD" status
echo "戻すとき: curl -fsSL https://raw.githubusercontent.com/jp-raub/sem/main/scripts/ops/upgrade-sem-cd.sh | sudo bash -s -- --restore-last"
