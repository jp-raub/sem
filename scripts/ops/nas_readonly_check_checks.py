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


def run(journal_body, extra_env=None):
    with tempfile.TemporaryDirectory() as d:
        docker = shim(d, 'docker', r'''
            case "$*" in
              "ps -q") echo abc123 ;;
              *"org.opencontainers.image.source"*) echo https://github.com/jp-raub/sem ;;
              *".Name"*) echo /sem ;;
              *"State.Status"*) echo running ;;
              *"image.revision"*) echo 0123456789abcdef ;;
              *"range .Config.Env"*) echo SEM_APPLICATION_MODE=authenticated ;;
              *"Destination"*) echo ;;
              logs*) echo SEM_MAIL_ENV_IGNORED ;;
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
if failures:
    print('失敗:', len(failures)); sys.exit(1)
print('nas-readonly-check 実行履歴の検査: 成功')
