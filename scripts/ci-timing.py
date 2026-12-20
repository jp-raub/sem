#!/usr/bin/env python3
"""CIの所要時間を集計する（読み取りのみ。テスト高速化 手順1：現状の計測を固定する）。

使い方:
  python3 scripts/ci-timing.py <run_id> [--repo OWNER/REPO] [--min-step 20]
  python3 scripts/ci-timing.py --jobs-json jobs.json          # `gh api .../runs/<id>/jobs` の保存結果
出力: ジョブ別の所要（長い順）と、--min-step 秒以上のstep。実行は `gh api` のみ（秘密値は扱わない）。
"""
import argparse
import json
import subprocess
import sys
from datetime import datetime


def parse(value):
    return datetime.fromisoformat(value.replace('Z', '+00:00'))


def seconds(item):
    start, end = item.get('started_at'), item.get('completed_at')
    if not start or not end:
        return None
    return int((parse(end) - parse(start)).total_seconds())


def summarize(document, min_step):
    lines = []
    jobs = sorted(((seconds(j), j) for j in document.get('jobs', [])), key=lambda x: -(x[0] or -1))
    queue = []
    for total, job in jobs:
        label = '未完了' if total is None else f'{total // 60}分{total % 60:02d}秒'
        lines.append(f"{job['name']}: {job.get('conclusion') or job.get('status')} {label}")
        if job.get('created_at') and job.get('started_at'):
            queue.append(int((parse(job['started_at']) - parse(job['created_at'])).total_seconds()))
        for step in job.get('steps', []):
            s = seconds(step)
            if s is not None and s >= min_step:
                lines.append(f"    {s:>5}s {step['name'][:70]}")
    if queue:
        lines.append(f"ジョブの待ち（作成→開始）: 最大{max(queue)}秒")
    if jobs and jobs[0][0] is not None:
        lines.append(f"最長ジョブ（PRが待つ時間の目安）: {jobs[0][0]}秒")
    return '\n'.join(lines)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('run_id', nargs='?')
    ap.add_argument('--repo', default='jp-raub/sem')
    ap.add_argument('--min-step', type=int, default=20)
    ap.add_argument('--jobs-json')
    args = ap.parse_args()
    if args.jobs_json:
        document = json.load(open(args.jobs_json, encoding='utf-8'))
    elif args.run_id and args.run_id.isdigit():
        out = subprocess.run(['gh', 'api', f'repos/{args.repo}/actions/runs/{args.run_id}/jobs?per_page=100'],
                             capture_output=True, text=True, check=False)
        if out.returncode != 0:
            print('gh api に失敗しました。run_idと権限を確認してください。', file=sys.stderr)
            return 1
        document = json.loads(out.stdout)
    else:
        ap.error('run_id か --jobs-json が必要です')
    print(summarize(document, args.min_step))
    return 0


if __name__ == '__main__':
    sys.exit(main())
