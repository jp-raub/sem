#!/usr/bin/env python3
"""nas-readonly-check.sh の「sem-cd の実行履歴」節の検査。偽の docker／journalctl／systemctl だけを使い、実ホスト・実ログには触れない。"""
import os, stat, subprocess, tempfile, textwrap, sys
from pathlib import Path

SCRIPT = Path(__file__).with_name('nas-readonly-check.sh')


def shim(directory, name, body):
    path = Path(directory) / name
    path.write_text('#!/usr/bin/env bash\n' + textwrap.dedent(body))
    path.chmod(path.stat().st_mode | stat.S_IXUSR)
    return str(path)


def run(journal_body, extra_env=None, ls_body=None):
    with tempfile.TemporaryDirectory() as d:
        if ls_body: shim(d, 'ls', ls_body)
        docker = shim(d, 'docker', r'''
            case "$*" in
              "ps -q") echo abc123 ;;
              *"org.opencontainers.image.source"*) echo https://github.com/jp-raub/sem ;;
              *".Name"*) echo /sem ;;
              *"State.Status"*) echo running ;;
              *"image.revision"*) echo 0123456789abcdef ;;
              *"range .Config.Env"*) echo SEM_APPLICATION_MODE=authenticated ;;
              *"Destination"*) echo "$CHECK_BACKUP_SRC" ;;
              logs*) echo "${CHECK_MAIL_WORD:-SEM_MAIL_ENV_IGNORED}" ;;
            esac
        ''')
        systemctl = shim(d, 'systemctl', 'printf "NEXT LEFT LAST PASSED UNIT ACTIVATES\\nTue 2026-12-22 21:10:00 JST 3min left Tue 2026-12-22 21:05:00 JST 1min ago sem-cd.timer sem-cd.service\\n"\n')
        journal = shim(d, 'journalctl', journal_body) if journal_body is not None else str(Path(d) / 'no-journalctl')
        env = {**os.environ, 'CHECK_DOCKER': docker, 'CHECK_JOURNALCTL': journal, 'CHECK_SEMCD': str(Path(d) / 'no-sem-cd'), 'CHECK_CURL': 'false', 'PATH': d + os.pathsep + os.environ['PATH']}
        env.update(extra_env or {})
        r = subprocess.run(['bash', str(SCRIPT)], capture_output=True, text=True, env=env, timeout=60)
        return r.returncode, r.stdout + r.stderr


failures = []
def check(ok, label):
    print(('OK   ' if ok else 'FAIL ') + label)
    if not ok: failures.append(label)

HISTORY = r'''
if [ "$1" = "-u" ] && [ "$3" = "-n" ]; then exit 0; fi
cat <<'EOF'
2026-12-22T20:00:00+0900 nas systemd[1]: Starting SEM verified-image pull CD...
2026-12-22T20:00:30+0900 nas sem-cd[100]: SECRET-BODY image=registry.example.invalid/secret:tag token=abc
2026-12-22T20:00:45+0900 nas systemd[1]: sem-cd.service: Deactivated successfully.
2026-12-22T20:00:45+0900 nas systemd[1]: Finished SEM verified-image pull CD.
2026-12-22T20:05:50+0900 nas systemd[1]: Starting SEM verified-image pull CD...
2026-12-22T20:19:20+0900 nas systemd[1]: sem-cd.service: Deactivated successfully.
2026-12-22T20:19:20+0900 nas systemd[1]: Finished SEM verified-image pull CD.
EOF
'''
code, out = run(HISTORY)
check('sem-cd の実行履歴' in out and '完了した起動：2回' in out, '履歴の節が出て、完了した起動を数える')
check('45秒  成功' in out and '810秒  成功' in out, '各回のかかった時間（45秒・810秒）が出る')
check('最長 810秒' in out and '12分を超える更新があります' in out, '12分（720秒）を超える更新があれば、更新処理の長さが主因の可能性を示す')
check('SECRET-BODY' not in out and 'registry.example.invalid' not in out and 'token=' not in out, 'sem-cd の本文（イメージ名・値）は出さない')

# T31 段1：PR-4以降の版は固定語 SEM_MAIL_ENV_RETIRED を出す（環境変数は読まれていない）。以前の IGNORED と同じく OK 扱い。
code, out = run(HISTORY, extra_env={'CHECK_MAIL_WORD': 'SEM_MAIL_ENV_RETIRED'})
check('環境変数 SEM_MAIL_* は読まれていません' in out and '環境変数で動作中' not in out, '固定語 SEM_MAIL_ENV_RETIRED は「読まれていない（削除してよい）」として出る')
check('次のタイマー起動の予定' in out and code == 0, '次のタイマー予定を出し、NGが無ければ終了コード0')

code, out = run(HISTORY.replace('20:19:20+0900 nas systemd[1]: sem-cd.service: Deactivated successfully.', '20:19:20+0900 nas systemd[1]: sem-cd.service: Failed with result \'exit-code\'.').replace('20:19:20+0900 nas systemd[1]: Finished', '20:19:21+0900 nas systemd[1]: Failed to start'))
check('失敗（systemdの結果' in out and 'NG  sem-cd の起動に失敗した記録があります' in out and code == 1, '失敗した起動があればNGにして終了コード1')

code, out = run('exit 1\n')
check('実行履歴を読めません' in out and '結果：NG なし' in out and code == 0, '履歴を読めなくても他の確認は続き、?? として案内する（NGにしない）')
code, out = run(None)
check('実行履歴を読めません' in out and '結果：NG なし' in out and code == 0, 'journalctl が無くても他の確認は続く')
code, out = run('if [ "$1" = "-u" ] && [ "$3" = "-n" ]; then exit 0; fi\nexit 0\n')
check('直近24時間の起動の記録がありません' in out and code == 0, '記録が空なら情報として案内する')
code, out = run('if [ "$1" = "-u" ] && [ "$3" = "-n" ]; then exit 0; fi\ncat <<\'EOF\'\n2026-12-22T20:00:00+0900 nas systemd[1]: Starting SEM verified-image pull CD...\nEOF\n')
check('完了した起動はありません' in out and code == 0, '実行中（終了の行がまだ無い）なら完了した起動なしとして案内する')
# 権限がなく journalctl が「自分の記録だけ」を見て成功終了する場合は、「記録なし」ではなく「読めない」と案内する
code, out = run('if [ "$1" = "-u" ] && [ "$3" = "-n" ]; then echo "Hint: You are currently not seeing messages from other users and the system." >&2; exit 0; fi\nexit 0\n')
check('実行履歴を読めません' in out and '直近24時間の起動の記録がありません' not in out and code == 0, '権限不足のヒントが出たら「記録なし」ではなく「読めない」と案内する')

# バックアップの保管先：読めない（権限）と、読めて本当に0件を区別する
with tempfile.TemporaryDirectory() as bk:
    code, out = run(HISTORY, {'CHECK_BACKUP_SRC': bk})
    check('0件' in out and 'バックアップが本当に0件です' in out and code == 0, '保管先が読めて空なら「本当に0件」と案内する')
    Path(bk, 'auto-20261222').mkdir()
    code, out = run(HISTORY, {'CHECK_BACKUP_SRC': bk})
    check('auto-*: 1件' in out and '本当に0件' not in out, '保管先に1件あれば件数を出し、0件の案内は出さない')
    code, out = run(HISTORY, {'CHECK_BACKUP_SRC': bk}, ls_body='#!/usr/bin/env bash\nfor a in "$@"; do case "$a" in -*) ;; *) exit 2;; esac; done\n/bin/ls "$@"\n')
    code, out = run(HISTORY, {'CHECK_BACKUP_SRC': bk}, ls_body='for a in "$@"; do if [ "$a" = "' + bk + '" ]; then echo denied >&2; exit 2; fi; done\n/bin/ls "$@"\n')
    check('保管先の一覧を読めません' in out and '0件ではありません' in out and 'pre-migrate-*: 0件' not in out and code == 0, '保管先を読めない（権限）ときは「0件」と出さず「不明」と案内する（NGにはしない）')
# 更新役のstatus：更新の最中の段階と、直近の更新の段階別の所要時間を出す（固定語と秒数だけ）
with tempfile.TemporaryDirectory() as sd:
    cd = Path(sd) / 'sem-cd'
    cd.write_text('#!/usr/bin/env bash\ncat <<EOF\n{"phase": "backup", "paused": false, "blocked": false, "observed_running": true, "in_progress": true, "phase_seconds": 95, "message": "x",\n "last_update": {"commit": "' + 'a' * 40 + '", "seconds": 409, "result": "ready", "stages": [{"phase": "pulling", "seconds": 120}, {"phase": "backup", "seconds": 200}]}}\nEOF\n')
    cd.chmod(0o755)
    code, out = run(HISTORY, {'CHECK_SEMCD': str(cd)})
    check('更新の最中です：段階=backup、この段階で95秒' in out and '直近の更新：aaaaaaaaaaaa 合計409秒（ready） pulling=120秒 backup=200秒' in out, '更新の最中の段階と、直近の更新の段階別の所要時間を出す')
# 実機の status の形（最上位 phase は up-to-date。入れ子の last_update／timings にも "phase" と、last_update に "commit" がある）
with tempfile.TemporaryDirectory() as sd:
    cd = Path(sd) / 'sem-cd'
    cd.write_text('#!/usr/bin/env bash\ncat <<'+"'EOF'"+'\n'+r'''{
  "blocked": false,
  "candidate_commit": "48747838bd459a5474cf6c088739799b87fcd733",
  "candidate_image": "ghcr.io/jp-raub/sem@sha256:cf5a549d9ca235a84b0841211e12316b38c289ee319281aa296bb1e3070f00fe",
  "current_commit": "48747838bd459a5474cf6c088739799b87fcd733",
  "current_image": "ghcr.io/jp-raub/sem@sha256:cf5a549d9ca235a84b0841211e12316b38c289ee319281aa296bb1e3070f00fe",
  "last_update": {
    "commit": "48747838bd459a5474cf6c088739799b87fcd733",
    "result": "ready",
    "seconds": 19,
    "stages": [
      {"phase": "pulling", "seconds": 5},
      {"phase": "stopping", "seconds": 1},
      {"phase": "backup", "seconds": 2},
      {"phase": "activating", "seconds": 0},
      {"phase": "health", "seconds": 10}
    ],
    "started_at": "2026-12-23T09:07:40.131275+00:00"
  },
  "message": "Running current main 48747838bd45",
  "paused": false,
  "phase": "up-to-date",
  "phase_started_at": "2026-12-23T09:13:06.693715+00:00",
  "timings": [
    {"phase": "pulling", "seconds": 5},
    {"phase": "stopping", "seconds": 1}
  ],
  "updated_at": "2026-12-23T09:13:06.693715+00:00",
  "observed_running": true,
  "observed_commit": "48747838bd459a5474cf6c088739799b87fcd733"
}
'''+'\nEOF\n')
    cd.chmod(0o755)
    code, out = run(HISTORY, {'CHECK_SEMCD': str(cd)})
    check('phase=up-to-date paused=false' in out and 'message: Running current main 48747838bd45' in out, '実機のstatusの形：最上位の phase・message を読む（入れ子の同名項目に惑わされない）')
if failures:
    print('失敗:', len(failures)); sys.exit(1)
print('nas-readonly-check 実行履歴の検査: 成功')
