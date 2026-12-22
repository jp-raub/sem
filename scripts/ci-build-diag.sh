#!/usr/bin/env bash
# CIの検証用ビルド（dotnet publish）を、上限つきで実行し、遅い・失敗したときに原因を調べられる記録を残す。
# 使い方: scripts/ci-build-diag.sh dotnet publish <プロジェクト> …（引数をそのまま実行する）
# 背景：stepの timeout-minutes で打ち切られると、シェルごと止まり、何が遅かったかの記録が残らない（2026-12-22 main 2345c7a の
# acceptance-browser-events は、同じコミットのほかの3ジョブが32〜43秒で終わったビルドが2分を超えて打ち切られた）。
# ここでは step の上限より短い上限（既定270秒）で自分で打ち切り、そのときの負荷・上位プロセス・ディスクを出す。成功時は経過秒数だけ出す。
set -uo pipefail
limit=${CI_BUILD_LIMIT_SECONDS:-270}
echo "ビルド前: cpu=$(nproc) load=$(cut -d' ' -f1-3 /proc/loadavg 2>/dev/null) memAvailMB=$(awk '/MemAvailable/{printf "%d", $2/1024}' /proc/meminfo 2>/dev/null) diskFreeGB=$(df -BG --output=avail / 2>/dev/null | tail -n 1 | tr -dc 0-9)"
start=$SECONDS
# 30秒ごとに、負荷と上位プロセスを1行出す（遅いときに、どの時点で何が重かったかが残る）。
( while sleep 30; do echo "  [経過$((SECONDS - start))秒] load=$(cut -d' ' -f1-3 /proc/loadavg 2>/dev/null) 上位: $(ps -eo pcpu,comm --sort=-pcpu 2>/dev/null | sed -n 2,4p | tr -s ' ' | tr '\n' ',')"; done ) &
sampler=$!
timeout --signal=TERM --kill-after=10 "$limit" "$@"
rc=$?
kill "$sampler" 2>/dev/null; wait "$sampler" 2>/dev/null
elapsed=$((SECONDS - start))
if [ "$rc" -ne 0 ]; then
  echo "::error title=ビルドが失敗または上限を超えました::終了コード ${rc}、経過 ${elapsed}秒（上限 ${limit}秒。124なら上限超過）。下の負荷と上位プロセスを確認してください。"
  echo "ビルド後: load=$(cut -d' ' -f1-3 /proc/loadavg 2>/dev/null)"
  ps -eo pid,pcpu,pmem,etimes,comm --sort=-pcpu 2>/dev/null | head -n 8
  exit "$rc"
fi
echo "ビルド成功: ${elapsed}秒"
