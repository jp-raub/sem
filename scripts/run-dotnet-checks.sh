#!/usr/bin/env bash
# dotnetのコンソール検査を、ビルド1回→並列実行する（テスト高速化 手順2）。
# 使い方: scripts/run-dotnet-checks.sh <並列数> <Sem.X.Checks[@区画]>...   （長い検査を先に並べると終わりが揃う）
# `Sem.X.Checks@part` は、そのプロジェクトへ `--part part` を渡して1区画だけ実行する（例：Sem.EventAdmin.Checks@core）。
# 各検査は一時SQLite・ランダムportで独立している（ローカル実測：3並列で成功・1本あたりの所要は逐次と同等）。
# 出力は検査ごとにまとめ、成功は末尾3行・失敗は末尾80行を出す。1本でも失敗すれば終了コード1。
set -uo pipefail
parallel=$1; shift
out=$(mktemp -d)
export out
for item in "$@"; do
  p=${item%%@*}
  case " ${built:-} " in *" $p "*) continue;; esac
  built="${built:-} $p"
  dotnet build "tests/$p" -c Release -v q -nologo >"$out/build.log" 2>&1 || { echo "ビルド失敗: $p"; grep -E "error" "$out/build.log" | head -n 30; exit 1; }
done
run_once() {
  item=$1; p=${item%%@*}
  if [[ "$item" == *@* ]]; then
    dotnet run --no-build --project "tests/$p" -c Release -- --part "${item#*@}" >"$out/$item.log" 2>&1
  else
    dotnet run --no-build --project "tests/$p" -c Release >"$out/$item.log" 2>&1
  fi
}
run_one() {
  item=$1; s=$(date +%s)
  run_once "$item"; rc=$?
  # 検査ごとの空きport選び（bind→解放→再bind）は、並列の別プロセスの通信と同じ番号に当たると「Address already in use」で起動に失敗する。
  # この起動失敗（AddressInUseException）だけは、検査の判定ではなく環境の競合なので1回だけやり直す（それ以外の失敗は再実行しない）。
  if [ "$rc" != 0 ] && grep -q "AddressInUseException" "$out/$item.log"; then
    cp "$out/$item.log" "$out/$item.first.log"; echo "[再実行] $item: 起動時のport競合（AddressInUse）を検知したため1回だけやり直す" >&2
    run_once "$item"; rc=$?
    { echo "[再実行] 1回目はport競合で起動に失敗したためやり直した"; } >>"$out/$item.log"
  fi
  echo $rc >"$out/$item.rc"; echo $(( $(date +%s) - s )) >"$out/$item.sec"
}
export -f run_once run_one
printf '%s\n' "$@" | xargs -P "$parallel" -I{} bash -c 'run_one {}'
failed=0
for p in "$@"; do
  rc=$(cat "$out/$p.rc" 2>/dev/null || echo 255); sec=$(cat "$out/$p.sec" 2>/dev/null || echo "?")
  echo "== $p rc=$rc ${sec}秒"
  if [ "$rc" = 0 ]; then tail -n 3 "$out/$p.log"; else failed=1; tail -n 80 "$out/$p.log"; why=$(grep -m1 -E "検査失敗|Unhandled exception|ビルド失敗" "$out/$p.log" | cut -c1-240); echo "::error title=${p} が失敗::${why:-（原因の行なし。上の末尾80行を見る）}"; fi # 失敗の原因を注釈にも出す（成否の一覧に「エラー行なし」と出ないように）
done
exit $failed
