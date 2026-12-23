#!/usr/bin/env python3
"""upgrade-sem-cd.sh の検査。偽の sem-cd・偽の取得先（file://）・一時ディレクトリだけを使い、実ホスト・実設定には触れない。"""
import io, os, stat, subprocess, sys, tarfile, tempfile, textwrap
from pathlib import Path

SCRIPT = Path(__file__).with_name('upgrade-sem-cd.sh')
REV = 'a' * 40
failures = []


def check(ok, label):
    print(('OK   ' if ok else 'FAIL ') + label)
    if not ok: failures.append(label)


REAL_STATUS = r'''{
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
'''


def make(root, paused='false', phase='ready', syntax_ok=True, install_rc=0, real=False):
    root = Path(root)
    (root / 'opt').mkdir(); (root / 'keep').mkdir(); (root / 'src').mkdir()
    (root / 'opt' / 'updater.py').write_text('OLD\n')
    log = root / 'calls.log'
    semcd = root / 'sem-cd'
    semcd.write_text(textwrap.dedent(f'''\
        #!/usr/bin/env bash
        echo "$1" >> "{log}"
        case "$1" in status) printf '{{\\n  "paused": {paused},\\n  "phase": "{phase}"\\n}}\\n' ;; esac
    '''))
    if real:
        (root / 'status.real.json').write_text(REAL_STATUS)
        semcd.write_text(f'#!/usr/bin/env bash\necho "$1" >> "{log}"\ncase "$1" in status) cat "{root}/status.real.json" ;; esac\n')
    semcd.chmod(0o755)
    # 偽の取得物：<repo>/scripts/cd/*
    buf = io.BytesIO()
    with tarfile.open(fileobj=buf, mode='w:gz') as t:
        def add(name, text):
            data = text.encode(); info = tarfile.TarInfo('sem-' + REV + '/scripts/cd/' + name); info.size = len(data); info.mode = 0o755
            t.addfile(info, io.BytesIO(data))
        for f in ('updater.py', 'release_gate.py', 'initialize.py'):
            add(f, 'x = 1\n' if syntax_ok else 'def (:\n')
        add('install.sh', f'#!/usr/bin/env bash\necho INSTALL >> "{log}"\ncp "$(dirname "$0")/updater.py" "{root}/opt/updater.py"\nexit {install_rc}\n')
    (root / 'src' / REV).write_bytes(buf.getvalue())
    return log


def run(root, *args):
    env = {**os.environ, 'CHECK_UID': '0', 'CHECK_REPO_URL': 'file://' + str(Path(root) / 'src'), 'CHECK_SEMCD': str(Path(root) / 'sem-cd'),
           'CHECK_OPT': str(Path(root) / 'opt'), 'CHECK_KEEP': str(Path(root) / 'keep')}
    r = subprocess.run(['bash', str(SCRIPT), *args], capture_output=True, text=True, env=env, timeout=60)
    return r.returncode, r.stdout + r.stderr


def calls(log): return log.read_text().split() if log.exists() else []


with tempfile.TemporaryDirectory() as d:
    log = make(d)
    code, out = run(d, '--rev', REV)
    c = calls(log)
    check(code == 0 and 'INSTALL' in c and c.count('resume') == 1 and (Path(d) / 'opt' / 'updater.py').read_text() == 'x = 1\n', '稼働中だった更新役は、入れ替えて再開する')
    check(c.index('pause') < c.index('INSTALL') < c.index('resume'), '順序：一時停止 → 入れ替え → 再開')
    backups = list((Path(d) / 'keep').glob('code-before-*'))
    check(len(backups) == 1 and (backups[0] / 'updater.py').read_text() == 'OLD\n', '入れ替え前のコードを退避する')
    code, out = run(d, '--restore-last')
    check(code == 0 and (Path(d) / 'opt' / 'updater.py').read_text() == 'OLD\n' and '退避した版へ戻します' in out, '--restore-last で退避した版へ戻る')

with tempfile.TemporaryDirectory() as d:
    log = make(d, paused='true')
    code, out = run(d, '--rev', REV)
    check(code == 0 and 'resume' not in calls(log), '元から停止中なら、入れ替え後も停止のまま（勝手に再開しない）')

with tempfile.TemporaryDirectory() as d:
    log = make(d, real=True)
    code, out = run(d, '--rev', REV)
    check(code == 0 and 'phase=up-to-date' in out and 'INSTALL' in calls(log), '実機のstatusの形：最上位の phase を読み、入れ子の phase（pulling 等）に惑わされない')

for phase in ('stopping', 'backup', 'activating', 'health', 'migrating'):
    with tempfile.TemporaryDirectory() as d:
        log = make(d, phase=phase)
        code, out = run(d, '--rev', REV)
        check(code != 0 and 'INSTALL' not in calls(log) and 'pause' not in calls(log), f'更新の最中（{phase}）は何も変えずに中止する')

with tempfile.TemporaryDirectory() as d:
    log = make(d, syntax_ok=False)
    code, out = run(d, '--rev', REV)
    check(code != 0 and 'INSTALL' not in calls(log) and (Path(d) / 'opt' / 'updater.py').read_text() == 'OLD\n', '構文が不正な取得物は入れ替えない')

with tempfile.TemporaryDirectory() as d:
    log = make(d, install_rc=1)
    code, out = run(d, '--rev', REV)
    check(code != 0 and 'resume' not in calls(log) and '--restore-last' in out, 'install.sh が失敗したら再開せず、戻し方を案内する')

with tempfile.TemporaryDirectory() as d:
    make(d)
    check(run(d, '--rev', 'zz')[0] != 0 and run(d)[0] != 0 and run(d, '--rev', 'b' * 40)[0] != 0, '不正なコミット・引数なし・存在しないコミットは中止する')
    r = subprocess.run(['bash', str(SCRIPT), '--rev', REV], capture_output=True, text=True, env={**os.environ, 'CHECK_UID': '1000'})
    check(r.returncode != 0 and 'root が必要' in r.stderr, 'root でなければ中止する')

if failures:
    print('失敗:', len(failures)); sys.exit(1)
print('upgrade-sem-cd 検査: 成功')
