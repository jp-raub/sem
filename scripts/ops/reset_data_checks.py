#!/usr/bin/env python3
"""reset-data.sh の検査。偽の docker／sem-cd／curl・一時ディレクトリの合成データだけを使い、実ホスト・実データには触れない。"""
import base64, json, os, subprocess, sys, tempfile
from pathlib import Path

SCRIPT = Path(__file__).with_name('reset-data.sh')
failures = []


def check(ok, label, out=''):
    print(('OK   ' if ok else 'FAIL ') + label)
    if not ok: failures.append(label); print(out)


FAKE_DOCKER = r'''#!/usr/bin/env python3
import json, os, subprocess, sys
root = os.environ['FAKE_ROOT']; a = sys.argv[1:]
open(root + '/docker.log', 'a').write(' '.join(a) + '\n')
c = json.load(open(root + '/container.json')); run = root + '/running'
if a[0] == 'compose':
    if 'ps' in a: print('abc123def456')
    if 'up' in a:
        if os.path.exists(run) or os.environ.get('FAKE_UP_RC'): sys.exit(1)
        e = json.load(open(a[a.index('-f') + 1]))['services']['sem']['environment']
        c['env'] = [f'{k}={v}' for k, v in e.items()] if isinstance(e, dict) else e
        json.dump(c, open(root + '/container.json', 'w')); open(run, 'w').close()
    sys.exit(0)
if a[0] == 'inspect':
    f = a[2]
    if 'image.source' in f: print('https://github.com/jp-raub/sem')
    elif 'Config.Env' in f: print('\n'.join(c['env']) + '\n')
    elif '.Mounts' in f: print('\n'.join('|'.join(m) for m in c['mounts']) + '\n')
    elif 'State.Running' in f: print('true' if os.path.exists(run) else 'false')
    elif 'IPAddress' in f: print('127.0.0.1 ')
    elif '.Name' in f: print('/sem-dev-sem-1')
    elif '.Image' in f: print('sha256:x')
    sys.exit(0)
if a[0] == 'stop': os.path.exists(run) and os.remove(run); sys.exit(0)
if a[0] == 'start': open(run, 'w').close(); sys.exit(0)
if a[0] == 'logs': print('SEM_SETUP_CODE code=AAAA-BBBB-CCCC-DDDD generation=1 expiresInMinutes=30'); sys.exit(0)
if a[0] == 'run':
    src = a[a.index('-v') + 1].split(':')[0]; i = a.index('--entrypoint'); tool = a[i + 1]; rest = a[i + 3:]
    if os.environ.get('FAKE_FAIL') == tool + ('-w' if ':rw' in ' '.join(a) else ''):
        sys.exit(1)
    if '-delete' in rest and os.path.exists(run): sys.exit('データを使っている最中に消そうとした')
    sys.exit(subprocess.run([tool] + [x.replace('/area', src, 1) if x.startswith('/area') else x for x in rest]).returncode)
sys.exit(9)
'''
FAKE_CURL = r'''#!/usr/bin/env python3
import os, sys
root = os.environ['FAKE_ROOT']; n = root + '/polls'
polls = int(open(n).read()) if os.path.exists(n) else 0
if not os.path.exists(root + '/running'): sys.exit(7)
if os.path.exists(root + '/data/db/sem.sqlite'): print('{"status":"ready"}\n200', end=''); sys.exit(0)
if os.environ.get('FAKE_NO_SETUP'): print('{"status":"setup-failed"}\n503', end=''); sys.exit(0)
open(n, 'w').write(str(polls + 1))
if polls >= 2 and not os.environ.get('FAKE_NEVER_SETUP'):
    open(root + '/data/db/sem.sqlite', 'w').write('new')
print('{"status":"setup-pending"}\n503', end='')
'''
FAKE_SEMCD = r'''#!/usr/bin/env python3
import json, os, sys
p = os.environ['FAKE_ROOT'] + '/semcd.json'; d = json.load(open(p)); a = sys.argv[1]
if a in ('pause', 'resume'): d['paused'] = a == 'pause'; d.setdefault('log', []).append(a); json.dump(d, open(p, 'w'))
print(json.dumps({k: v for k, v in d.items() if k != 'log'}, indent=2))
'''


def vapid(path):  # 合成の鍵を作り、公開鍵を返す
    subprocess.run(['openssl', 'genpkey', '-algorithm', 'EC', '-pkeyopt', 'ec_paramgen_curve:P-256', '-out', path], check=True, capture_output=True)
    return public(path)


def public(path):
    der = subprocess.run(['openssl', 'pkey', '-in', path, '-pubout', '-outform', 'DER'], check=True, capture_output=True).stdout
    return base64.urlsafe_b64encode(der[-65:]).decode().rstrip('=')


def setup(t, style='dict', **semcd):
    root = Path(t)
    for d in ('bin', 'state', 'proj', 'cd-backups/20270101T000000Z-0123456789ab', 'data/db', 'data/keys', 'data/backup/startup-1', 'data/old', 'backup/auto-1/keys', 'secrets'): (root / d).mkdir(parents=True)
    for f, v in (('data/db/sem.sqlite', 'old'), ('data/db/sem.sqlite-wal', 'w'), ('data/keys/key-1.xml', 'k'), ('data/backup/startup-1/database.sqlite', 'b'), ('data/old/x', 'x'),
                 ('backup/auto-1/database.sqlite', 'b'), ('backup/backup-status.json', '{}'), ('secrets/other', 'o'), ('cd-backups/20270101T000000Z-0123456789ab/data.tar', 't'), ('running', '')): (root / f).write_text(v)
    (root / 'data/keys').chmod(0o700)
    pub = vapid(root / 'secrets/vapid.pem'); (root / 'secrets/vapid.pem').chmod(0o640)
    (root / 'state/sheet-import-backup/1').mkdir(parents=True); (root / 'state/sheet-import-backup/1/f1').write_text('n')
    env = ['SEM_APPLICATION_MODE=authenticated', 'SEM_AUTH_ORIGIN=https://sem.invalid', 'SEM_AUTH_DATABASE=/data/db/sem.sqlite', 'SEM_AUTH_KEYS_DIRECTORY=/data/keys',
                'SEM_AUTH_BACKUP_DIRECTORY=/data/backup', 'SEM_PUSH_VAPID_PRIVATE_KEY_FILE=/secrets/vapid.pem',
           'SEM_PUSH_VAPID_PUBLIC_KEY=' + pub, 'SEM_PUSH_VAPID_SUBJECT=https://sem.invalid', 'SEM_SHEET_IMPORT=1', 'SEM_EVENT_ROLLBACK_EVENTS=ev-1']
    dep = root / 'proj/deployment.json'
    dep.write_text(json.dumps({'services': {'sem': {'image': 'x', 'environment': dict(x.split('=', 1) for x in env) if style == 'dict' else env}}})); dep.chmod(0o600)
    (root / 'container.json').write_text(json.dumps({'env': env,
        'mounts': [['bind', '', str(root / 'data'), '/data', 'true'], ['bind', '', str(root / 'backup'), '/backup', 'true'], ['bind', '', str(root / 'secrets'), '/secrets', 'false']]}))
    (root / 'config.json').write_text(json.dumps({'project': 'sem-dev', 'service': 'sem', 'project_directory': str(root / 'proj'), 'compose_files': [str(dep)], 'env_file': '',
                                                  'state_directory': str(root / 'state'), 'backup_root': str(root / 'cd-backups')}))
    (root / 'semcd.json').write_text(json.dumps({'paused': False, 'blocked': False, 'phase': 'up-to-date', **semcd}))
    for n, b in (('docker', FAKE_DOCKER), ('curl', FAKE_CURL), ('sem-cd', FAKE_SEMCD), ('nosleep', '#!/bin/sh\n:\n')):
        (root / 'bin' / n).write_text(b); (root / 'bin' / n).chmod(0o755)
    return root


def run(root, *args, **extra):
    b = root / 'bin'
    (root / 'polls').unlink(missing_ok=True)
    env = {**os.environ, 'CHECK_PATH': os.environ['PATH'], 'CHECK_UID': '0', 'CHECK_CONFIG': str(root / 'config.json'), 'CHECK_SEMCD': str(b / 'sem-cd'), 'CHECK_DOCKER': str(b / 'docker'),
           'CHECK_CURL': str(b / 'curl'), 'CHECK_SLEEPER': str(b / 'nosleep'), 'CHECK_START_TRIES': '3', 'CHECK_SETUP_MINUTES': '1', 'FAKE_ROOT': str(root), **extra}
    r = subprocess.run(['bash', '-s', '--', *args], stdin=open(SCRIPT), capture_output=True, text=True, env=env, timeout=60)
    return r.returncode, r.stdout + r.stderr


def tree(root): return {str(p.relative_to(root)): (p.read_text() if p.is_file() else None, p.stat().st_mode) for d in ('data', 'backup', 'secrets', 'proj') for p in sorted((root / d).rglob('*'))}
def envs(root): return dict(x.split('=', 1) for x in json.loads((root / 'container.json').read_text())['env'])
def semcd(root): return json.loads((root / 'semcd.json').read_text())
def kept(root, pattern='reset-*'): return sorted((root / 'cd-backups').glob(pattern))


def whole(style):
    with tempfile.TemporaryDirectory() as t:
        root = setup(t, style); before = tree(root); envs0 = envs(root); old = 'cd-backups/20270101T000000Z-0123456789ab'
        rc, out = run(root)
        check(rc == 0 and tree(root) == before and 'log' not in semcd(root) and (root / 'running').exists() and not kept(root) and '足ります' in out, '確認だけ：何も変更しない', out)
        rc, out = run(root, '--reset')
        now = tree(root)
        files = [k for k, v in now.items() if v[0] is not None]
        check(rc == 0 and files == ['data/db/sem.sqlite', 'secrets/other', 'secrets/vapid.pem', 'proj/deployment.json'] and now['data/db/sem.sqlite'][0] == 'new', '--reset：/data と /backup が空になる', out + str(now))
        check((root / 'data/keys').stat().st_mode & 0o777 == 0o700 and (root / 'data/backup').is_dir() and not (root / 'data/old').exists(), '--reset：フォルダーの骨組みと権限は残す', str(now))
        check(out.count('AAAA-BBBB-CCCC-DDDD') == 1 and semcd(root)['log'] == ['pause', 'resume'] and not semcd(root)['paused'], '--reset：コードを1回表示し、初回設定が終わったら更新役を再開する', out)
        e = envs(root); gone = {'SEM_SHEET_IMPORT', 'SEM_EVENT_ROLLBACK_EVENTS'}; pub = e['SEM_PUSH_VAPID_PUBLIC_KEY']
        check(pub != envs0['SEM_PUSH_VAPID_PUBLIC_KEY'] and pub == public(root / 'secrets/vapid.pem') and now['secrets/vapid.pem'][1] == before['secrets/vapid.pem'][1] and now['secrets/other'] == before['secrets/other'],
              f'--reset（{style}）：Push用の鍵を作り直し、設定の公開鍵と一致する。権限は保つ', str(e))
        check(set(envs0) - set(e) == gone and all(e[k] == envs0[k] for k in e if 'PUBLIC' not in k) and now['proj/deployment.json'][1] == before['proj/deployment.json'][1], f'--reset（{style}）：あとから足した設定だけを外す', str(e))
        a = kept(root)
        check(len(a) == 1 and a[0].stat().st_mode & 0o777 == 0o700 and (a[0] / 'updater' / Path(old).name / 'data.tar').exists() and not (root / old).exists() and not (root / 'state/sheet-import-backup').exists(),
              '--reset：自動更新のバックアップと設定の控えを退避へ移す')
        rc, out = run(root, '--restore')
        check(rc == 0 and tree(root) == before and envs(root) == envs0 and (root / old / 'data.tar').exists() and (root / 'state/sheet-import-backup/1/f1').exists() and kept(root, 'before-restore-*') and not semcd(root)['paused'], '--restore：中身と権限が元どおりになり、直前のデータも退避する', out)
        rc, out = run(root, '--purge')
        check(rc == 0 and not kept(root) and not kept(root, 'before-restore-*') and (root / 'cd-backups/20270101T000000Z-0123456789ab').exists() and tree(root) == before, '--purge：退避だけを消す', out)
        rc, out = run(root, '--restore')
        check(rc != 0 and tree(root) == before, '--restore：退避がなければ何もしない', out)


whole('dict'); whole('list')

with tempfile.TemporaryDirectory() as t:
    root = setup(t); before = tree(root)
    rc, out = run(root, '--reset', FAKE_UP_RC='1')
    check(rc != 0 and tree(root) == before and kept(root) and semcd(root)['paused'] and '退避は残っています' in out, 'コンテナを作り直せなければ、データ・鍵・設定を戻し、退避を残す', out)

for fail, label in (('tar', '退避の失敗'), ('find-w', '空にする処理の失敗')):
    with tempfile.TemporaryDirectory() as t:
        root = setup(t); before = tree(root)
        rc, out = run(root, '--reset', FAKE_FAIL=fail)
        ok = rc != 0 and tree(root) == before
        if fail == 'tar': ok = ok and (root / 'running').exists() and not kept(root) and not semcd(root)['paused']
        else: ok = ok and kept(root) and semcd(root)['paused'] and '退避は残っています' in out
        check(ok, f'{label}：データは元のまま', out)

with tempfile.TemporaryDirectory() as t:
    root = setup(t); before = tree(root)
    rc, out = run(root, '--reset', FAKE_NO_SETUP='1')
    check(rc != 0 and tree(root) == before and (root / 'running').exists() and not semcd(root)['paused'] and '復旧しました' in out, '初回設定の画面が起動しなければ、退避から元へ戻す', out)

with tempfile.TemporaryDirectory() as t:
    root = setup(t)
    rc, out = run(root, '--reset', FAKE_NEVER_SETUP='1')
    check(rc != 0 and semcd(root)['paused'] and '--finish' in out, '初回設定が終わらなければ、更新役を止めたまま続きの手順を示す', out)
    rc, out = run(root, '--purge', FAKE_NEVER_SETUP='1')
    check(rc != 0 and kept(root), '--purge：初回設定が終わるまでは退避を消さない', out)
    rc, out = run(root, '--reset', FAKE_NEVER_SETUP='1')
    check(rc != 0 and len(kept(root)) == 1 and '初回設定待ち' in out, '--reset：空の状態でもう一度実行しても何もしない', out)
    rc, out = run(root, '--finish')
    check(rc == 0 and not semcd(root)['paused'] and 'AAAA-BBBB-CCCC-DDDD' in out, '--finish：コードを表示し、終わったら更新役を再開する', out)

with tempfile.TemporaryDirectory() as t:
    root = setup(t, paused=True)
    rc, out = run(root, '--reset')
    check(rc == 0 and semcd(root)['paused'], '始める前から一時停止中なら、停止のままにする', out)


def refuse(label, change=None, args=('--reset',), **kw):
    with tempfile.TemporaryDirectory() as t:
        root = setup(t, **kw); before = tree(root)
        if change:
            p = root / 'container.json'; c = json.loads(p.read_text()); change(root, c); p.write_text(json.dumps(c))
        rc, out = run(root, *args)
        check(rc != 0 and tree(root) == before and (root / 'running').exists() and not kept(root), label, out)


def setenv(k, v): return lambda root, c: c.__setitem__('env', [x for x in c['env'] if not x.startswith(k + '=')] + [f'{k}={v}'])
refuse('更新役が止まっているときは中止', blocked=True, phase='failed-after-start')
refuse('初回設定の画面が無効なら中止', setenv('SEM_SETUP_WEB', 'disabled'))
refuse('Push用の秘密鍵が /data の中なら中止', setenv('SEM_PUSH_VAPID_PRIVATE_KEY_FILE', '/data/vapid.pem'))
refuse('公開鍵が設定ファイルになければ中止', setenv('SEM_PUSH_VAPID_PUBLIC_KEY', 'x'))
refuse('設定ファイルと環境変数が食い違えば中止', setenv('SEM_EVENT_ROLLBACK', '1'))
refuse('DBの場所が /data の外なら中止', setenv('SEM_AUTH_DATABASE', '/data/../etc/x'))
refuse('実認証モードでなければ中止', setenv('SEM_APPLICATION_MODE', 'demo'))
refuse('退避先が空にする場所の中なら中止', lambda root, c: c['mounts'][1].__setitem__(2, str(root / 'cd-backups')))
refuse('/data の中に別のマウントがあれば中止', lambda root, c: c['mounts'].append(['bind', '', str(root / 'secrets'), '/data/keys', 'true']))
refuse('不明な引数は中止', args=('--bogus',))
refuse('操作を2つ指定したら中止', args=('--reset', '--purge'))

print('失敗: %d' % len(failures) if failures else '全て成功')
sys.exit(1 if failures else 0)
