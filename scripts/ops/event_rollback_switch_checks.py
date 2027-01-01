#!/usr/bin/env python3
"""event-rollback-switch.sh の検査。偽の docker／sem-cd／curl・一時ディレクトリだけを使い、実ホスト・実設定には触れない。"""
import hashlib, json, os, subprocess, sys, tempfile, textwrap
from pathlib import Path

SCRIPT = Path(__file__).with_name('event-rollback-switch.sh')
failures = []


def check(ok, label):
    print(('OK   ' if ok else 'FAIL ') + label)
    if not ok: failures.append(label)


def sha(p): return hashlib.sha256(Path(p).read_bytes()).hexdigest()


FAKE_DOCKER = r'''#!/usr/bin/env python3
import json, os, sys
root = os.environ['FAKE_ROOT']; a = sys.argv[1:]
open(root + '/docker.log', 'a').write(' '.join(a) + '\n')
def env_of(files):
    env = []
    for f in files:
        d = json.load(open(f))
        e = (d.get('services', {}).get('sem') or {}).get('environment') or {}
        env += [f'{k}={v}' for k, v in e.items()] if isinstance(e, dict) else list(e)
    return env
if a[0] == 'compose':
    files = [a[i + 1] for i, x in enumerate(a) if x == '-f' and a[i + 1].endswith('deployment.private.json')]
    if 'ps' in a: print('abc123def456'); sys.exit(0)
    if 'config' in a: sys.exit(int(os.environ.get('FAKE_CONFIG_RC', '0')))
    if 'up' in a:
        open(root + '/container.env', 'w').write('\n'.join(env_of(files)) + '\n')
        sys.exit(int(os.environ.get('FAKE_UP_RC', '0')))
if a[0] == 'exec': sys.exit(int(os.environ.get('FAKE_EGRESS_RC', '0')))
if a[0] == 'inspect':
    f = ' '.join(a)
    if 'Config.Env' in f: print(open(root + '/container.env').read(), end='')
    elif 'State.Running' in f: print('true')
    elif 'IPAddress' in f: print('127.0.0.1 ')
    sys.exit(0)
'''
FAKE_CURL = r'''#!/usr/bin/env python3
import os, sys
sys.exit(1 if os.environ.get('FAKE_NOT_READY') == '1' and 'SEM_EVENT_ROLLBACK_EVENTS' in open(os.environ['FAKE_ROOT'] + '/container.env').read() else 0)
'''


def setup(root, paused='false', env_style='dict', enabled=False):
    root = Path(root)
    for d in ('bin', 'state', 'proj'): (root / d).mkdir()
    other = {'SEM_APPLICATION_MODE': 'authenticated', 'ASPNETCORE_URLS': 'http://+:8080'}
    if enabled: other['SEM_EVENT_ROLLBACK_EVENTS'] = 'ev-1'
    env = other if env_style == 'dict' else [f'{k}={v}' for k, v in other.items()]
    dep = root / 'proj' / 'deployment.private.json'
    dep.write_text(json.dumps({'services': {'sem': {'image': 'x', 'environment': env}}}, indent=2)); dep.chmod(0o600)
    cfg = root / 'config.json'
    cfg.write_text(json.dumps({'project': 'sem-dev', 'service': 'sem', 'project_directory': str(root / 'proj'), 'compose_files': [str(dep)],
                               'env_file': '', 'state_directory': str(root / 'state')}))
    (root / 'container.env').write_text('\n'.join(f'{k}={v}' for k, v in other.items()) + '\n')
    for name, body in (('docker', FAKE_DOCKER), ('curl', FAKE_CURL), ('nosleep', '#!/usr/bin/env bash\n:\n')):
        (root / 'bin' / name).write_text(body); (root / 'bin' / name).chmod(0o755)
    semcd = root / 'sem-cd'
    semcd.write_text(textwrap.dedent(f'''\
        #!/usr/bin/env bash
        echo "$1" >> "{root}/semcd.log"
        case "$1" in status) printf '{{"paused": {paused}, "phase": "up-to-date"}}\\n' ;; esac
    '''))
    semcd.chmod(0o755)
    return root, dep, cfg, semcd


def run(root, cfg, semcd, *args, **extra):
    env = {**os.environ, 'CHECK_UID': '0', 'CHECK_CONFIG': str(cfg), 'CHECK_SEMCD': str(semcd), 'CHECK_DOCKER': str(root / 'bin' / 'docker'),
           'FAKE_ROOT': str(root), 'CHECK_CURL': str(root / 'bin' / 'curl'), 'CHECK_READY_TRIES': '2', 'CHECK_READY_SLEEP': '0',
           'CHECK_SLEEPER': str(root / 'bin' / 'nosleep'), 'PATH': str(root / 'bin') + os.pathsep + os.environ['PATH']}
    env.update({k: str(v) for k, v in extra.items()})
    r = subprocess.run(['bash', str(SCRIPT), *args], capture_output=True, text=True, env=env, timeout=60)
    return r.returncode, r.stdout + r.stderr


def envs(dep):
    e = json.loads(Path(dep).read_text())['services']['sem']['environment']
    return e if isinstance(e, dict) else dict(x.split('=', 1) for x in e)


def semcd_log(root): return (Path(root) / 'semcd.log').read_text().split() if (Path(root) / 'semcd.log').exists() else []


EV = 'ev-verify-1'
for style in ('dict', 'list'):
    with tempfile.TemporaryDirectory() as t:
        root, dep, cfg, semcd = setup(t, env_style=style)
        before = sha(dep)
        rc, out = run(root, cfg, semcd)
        check(rc == 0 and sha(dep) == before and '無効）' in out and not any(x in semcd_log(root) for x in ('pause', 'resume')), f'確認だけ（{style}）：何も変更せず、無効と表示する')
        rc, out = run(root, cfg, semcd, '--enable')
        check(rc != 0 and sha(dep) == before, f'--enable（{style}）：--event なしは中止')
        rc, out = run(root, cfg, semcd, '--enable', '--event', 'bad id;x')
        check(rc != 0 and sha(dep) == before, f'--enable（{style}）：不正なIDは中止')
        rc, out = run(root, cfg, semcd, '--enable', '--event', EV)
        check(rc == 0 and envs(dep).get('SEM_EVENT_ROLLBACK_EVENTS') == EV and envs(dep)['SEM_APPLICATION_MODE'] == 'authenticated' and '完了' in out and 'pause' in semcd_log(root) and 'resume' in semcd_log(root), f'--enable（{style}）：指定IDだけを足し、ほかは変えず、停止→再開する')
        check(oct(dep.stat().st_mode & 0o777) == '0o600' and list((root / 'state' / 'event-rollback-backup').glob('*/f1')), f'--enable（{style}）：権限を保ち、退避を残す')
        rc, out = run(root, cfg, semcd, '--enable', '--event', EV)
        check(rc == 0 and 'すでに有効' in out, f'--enable（{style}）：同じIDの2回目は何もしない')
        rc, out = run(root, cfg, semcd, '--enable', '--event', 'ev-other')
        check(rc == 0 and envs(dep).get('SEM_EVENT_ROLLBACK_EVENTS') == 'ev-other', f'--enable（{style}）：別のIDなら置き換える')
        rc, out = run(root, cfg, semcd, '--disable')
        check(rc == 0 and 'SEM_EVENT_ROLLBACK_EVENTS' not in envs(dep) and envs(dep)['SEM_APPLICATION_MODE'] == 'authenticated' and '無効に戻しました' in out, f'--disable（{style}）：変数だけを消す')
        rc, out = run(root, cfg, semcd, '--disable')
        check(rc == 0 and 'すでに無効' in out, f'--disable（{style}）：2回目は何もしない')

with tempfile.TemporaryDirectory() as t:
    root, dep, cfg, semcd = setup(t, paused='true')
    rc, out = run(root, cfg, semcd, '--enable', '--event', EV)
    check(rc == 0 and 'resume' not in semcd_log(root), '元から停止中なら、停止のままにする')

with tempfile.TemporaryDirectory() as t:
    root, dep, cfg, semcd = setup(t)
    before = sha(dep)
    rc, out = run(root, cfg, semcd, '--enable', '--event', EV, FAKE_CONFIG_RC=1)
    check(rc != 0 and sha(dep) == before and 'SEM_EVENT_ROLLBACK_EVENTS' not in envs(dep), 'composeが不正なら、退避した設定へ戻す')
    rc, out = run(root, cfg, semcd, '--enable', '--event', EV, FAKE_NOT_READY=1)
    check(rc != 0 and sha(dep) == before and 'resume' in semcd_log(root), '準備完了にならなければ、元の設定へ戻し、更新役を再開する')

with tempfile.TemporaryDirectory() as t:
    root, dep, cfg, semcd = setup(t)
    rc, out = run(root, cfg, semcd, '--bogus')
    check(rc != 0 and '不明な引数' in out, '不明な引数は中止')
    rc, out = run(root, cfg, semcd, CHECK_UID=1)
    check(rc != 0 and 'root' in out, 'root以外は中止')

print('失敗: %d' % len(failures) if failures else '全て成功')
sys.exit(1 if failures else 0)
