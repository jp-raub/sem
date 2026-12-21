#!/usr/bin/env bash
# dotnetのコンソール検査を、ビルド1回→並列実行する（テスト高速化 手順2）。
# 使い方: scripts/run-dotnet-checks.sh <並列数> <Sem.X.Checks>...   （長い検査を先に並べると終わりが揃う）
# 各検査は一時SQLite・ランダムportで独立している（ローカル実測：3並列で成功・1本あたりの所要は逐次と同等）。
# 出力は検査ごとにまとめ、成功は末尾3行・失敗は末尾80行を出す。1本でも失敗すれば終了コード1。
set -uo pipefail
parallel=$1; shift
out=$(mktemp -d)
export out
for p in "$@"; do
  dotnet build "tests/$p" -c Release -v q -nologo >"$out/build.log" 2>&1 || { echo "ビルド失敗: $p"; grep -E "error" "$out/build.log" | head -n 30; exit 1; }
done
run_one() {
  p=$1; s=$(date +%s)
  dotnet run --no-build --project "tests/$p" -c Release >"$out/$p.log" 2>&1
  echo $? >"$out/$p.rc"; echo $(( $(date +%s) - s )) >"$out/$p.sec"
}
export -f run_one
printf '%s\n' "$@" | xargs -P "$parallel" -I{} bash -c 'run_one {}'
failed=0
for p in "$@"; do
  rc=$(cat "$out/$p.rc" 2>/dev/null || echo 255); sec=$(cat "$out/$p.sec" 2>/dev/null || echo "?")
  echo "== $p rc=$rc ${sec}秒"
  if [ "$rc" = 0 ]; then tail -n 3 "$out/$p.log"; else failed=1; tail -n 80 "$out/$p.log"; fi
done
exit $failed
