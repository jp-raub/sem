#!/usr/bin/env python3
"""remove-mail-env.sh の検査。偽の docker／sem-cd／curl・一時ディレクトリだけを使い、実ホスト・実設定には触れない。"""
import hashlib, json, os, stat, subprocess, sys, tempfile, textwrap
from pathlib import Path

SCRIPT = Path(__file__).with_name('remove-mail-env.sh')
SENTINELS = ['hostsentinel.example', 'usersentinel', 'fromsentinel', 'pwsentinel']
failures = []


def check(ok, label):
    print(('OK   ' if ok else 'FAIL ') + label)
    if not ok: failures.append(label)


def sha(p): return hashlib.sha256(Path(p).read_bytes()).hexdigest()


# 実機の sem-cd status の形（NASの実出力から、秘密を含まない固定語・コミット・秒数だけ）。入れ子の last_update／timings にも "phase" がある。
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


FAKE_DOCKER = r'''#!/usr/bin/env python3
import json, os, sys
root = os.environ['FAKE_ROOT']; a = sys.argv[1:]
log = open(root + '/docker.log', 'a'); log.write(' '.join(a) + '\n'); log.close()
def env_of(files):
    env = []
    for f in files:
        if not f.endswith('.json'): continue
        d = json.load(open(f))
        e = (d.get('services', {}).get('sem') or {}).get('environment') or {}
        env += [f'{k}={v}' for k, v in e.items()] if isinstance(e, dict) else list(e)
    return env
if a[0] == 'compose':
    files = [a[i + 1] for i, x in enumerate(a) if x == '-f']
    if 'ps' in a: print('abc123def456'); sys.exit(0)
    if 'config' in a: sys.exit(int(os.environ.get('FAKE_CONFIG_RC', '0')))
    if 'up' in a:
        open(root + '/container.env', 'w').write('\n'.join(env_of(files)) + '\n')
        sys.exit(int(os.environ.get('FAKE_UP_RC', '0')))
if a[0] == 'inspect':
    f = ' '.join(a)
    if 'Config.Env' in f: print(open(root + '/container.env').read(), end='')
    elif 'State.Running' in f: print('true')
    elif 'IPAddress' in f: print('127.0.0.1 ')
    elif 'Mounts' in f: print(os.environ['FAKE_SECRETS'] + ' /secrets')
    sys.exit(0)
'''
FAKE_CURL = r'''#!/usr/bin/env python3
import os, sys
env = open(os.environ['FAKE_ROOT'] + '/container.env').read()
broken = os.environ.get('FAKE_BREAK') == '1' and 'SEM_MAIL_' not in env
sys.exit(1 if broken else 0)
'''


def setup(root, paused='false', phase='ready', env_style='dict', extra_env_file=False, seq=None, real_status=False):
    root = Path(root)
    for d in ('bin', 'state', 'proj', 'secrets'): (root / d).mkdir()
    (root / 'secrets' / 'smtp-password').write_text('pwsentinel\n')
    mail = {'SEM_MAIL_SMTP_HOST': 'hostsentinel.example', 'SEM_MAIL_SMTP_PORT': '587', 'SEM_MAIL_SMTP_USERNAME': 'usersentinel',
            'SEM_MAIL_FROM': 'fromsentinel', 'SEM_MAIL_SMTP_SECURITY': 'starttls',
            'SEM_MAIL_SMTP_PASSWORD_FILE': '/secrets/smtp-password'}
    other = {'SEM_APPLICATION_MODE': 'authenticated', 'ASPNETCORE_URLS': 'http://+:8080'}
    env = {**other, **mail} if env_style == 'dict' else [f'{k}={v}' for k, v in {**other, **mail}.items()]
    dep = root / 'proj' / 'deployment.private.json'
    dep.write_text(json.dumps({'services': {'sem': {'image': 'x', 'environment': env, 'volumes': [f'{root}/secrets:/secrets']}}}, indent=2))
    dep.chmod(0o600)
    files = [str(dep)]
    envfile = ''
    if extra_env_file:
        ef = root / 'proj' / 'sem.env'; ef.write_text('KEEP=1\nSEM_MAIL_FROM=fromsentinel\n'); ef.chmod(0o640); envfile = str(ef)
    cfg = root / 'config.json'
    cfg.write_text(json.dumps({'project': 'sem-dev', 'service': 'sem', 'project_directory': str(root / 'proj'), 'compose_files': files,
                               'env_file': envfile, 'data_type': 'bind', 'data_source': '/d', 'backup_root': '/b', 'state_directory': str(root / 'state')}))
    (root / 'state' / 'image.override.json').write_text('{"services":{"sem":{"image":"cand"}}}')
    (root / 'container.env').write_text('\n'.join(f'{k}={v}' for k, v in {**other, **mail}.items()) + '\n')
    for name, body in (('docker', FAKE_DOCKER), ('curl', FAKE_CURL), ('nosleep', '#!/usr/bin/env bash\necho "$1" >> "$FAKE_ROOT/sleep.log"\n')):
        (root / 'bin' / name).write_text(body); (root / 'bin' / name).chmod(0o755)
    semcd = root / 'sem-cd'
    if real_status: (root / 'status.real.json').write_text(REAL_STATUS)
    # 更新役の status を順に返す（最後の1つは繰り返す）。各行は「phase:in_progress」。
    (root / 'status.seq').write_text('\n'.join(seq or [f'{phase}:false']) + '\n')
    semcd.write_text(textwrap.dedent(f'''\
        #!/usr/bin/env bash
        echo "$1" >> "{root}/semcd.log"
        case "$1" in status)
          [ ! -f "{root}/status.real.json" ] || {{ cat "{root}/status.real.json"; exit 0; }}
          line=$(head -n 1 "{root}/status.seq"); [ "$(wc -l < "{root}/status.seq")" -le 1 ] || sed -i 1d "{root}/status.seq"
          ph=${{line%%:*}}; ip=${{line##*:}}
          extra=""; [ "$ip" != true ] || extra=$',\\n  "in_progress": true'
          printf '{{\\n  "paused": {paused},\\n  "phase": "%s"%b\\n}}\\n' "$ph" "$extra" ;;
        esac
    '''))
    semcd.chmod(0o755)
    return root, dep, cfg, semcd


def run(root, cfg, semcd, *args, **extra):
    env = {**os.environ, 'CHECK_UID': '0', 'CHECK_CONFIG': str(cfg), 'CHECK_SEMCD': str(semcd), 'CHECK_DOCKER': str(root / 'bin' / 'docker'),
           'FAKE_ROOT': str(root), 'CHECK_CURL': str(root / 'bin' / 'curl'), 'FAKE_SECRETS': str(root / 'secrets'), 'CHECK_READY_TRIES': '2', 'CHECK_READY_SLEEP': '0',
           'CHECK_SLEEPER': str(root / 'bin' / 'nosleep'),
           'PATH': str(root / 'bin') + os.pathsep + os.environ['PATH']}
    env.update({k: str(v) for k, v in extra.items()})
    r = subprocess.run(['bash', str(SCRIPT), *args], capture_output=True, text=True, env=env, timeout=60)
    return r.returncode, r.stdout + r.stderr


def calls(root, name): 
    p = root / name
    return p.read_text().split('\n') if p.exists() else []


def main():
    # 1. 確認だけ：何も変えない・値を出さない
    with tempfile.TemporaryDirectory() as d:
        root, dep, cfg, semcd = setup(d)
        before = sha(dep); rc, out = run(root, cfg, semcd)
        check(rc == 0 and sha(dep) == before, '確認だけ：設定ファイルは変わらない')
        check('SEM_MAIL_SMTP_HOST' in out and 'SEM_MAIL_SMTP_PASSWORD_FILE' in out, '確認だけ：変数名を表示する')
        check(not any(s in out for s in SENTINELS), '確認だけ：値（ホスト・ユーザー名・差出人・パスワード）を出さない')
        check('/secrets/smtp-password' in out and f'{root}/secrets/smtp-password' in out, '確認だけ：パスワードファイルの場所（コンテナ内・ホスト側）を表示')
        check(not any('up' in c.split() for c in calls(root, 'docker.log')) and not (root / 'semcd.log').exists(), '確認だけ：作り直さない・更新役を止めない')
        check((root / 'secrets' / 'smtp-password').exists(), '確認だけ：パスワードファイル本体は残る')
    # 2. 変更：辞書形式
    for style in ('dict', 'list'):
        with tempfile.TemporaryDirectory() as d:
            root, dep, cfg, semcd = setup(d, env_style=style, extra_env_file=(style == 'dict'))
            rc, out = run(root, cfg, semcd, '--apply')
            doc = json.loads(dep.read_text())
            envs = doc['services']['sem']['environment']
            keys = list(envs) if isinstance(envs, dict) else [e.split('=')[0] for e in envs]
            check(rc == 0 and not any(k.startswith('SEM_MAIL_') for k in keys), f'変更({style})：SEM_MAIL_ の項目が消える')
            check('SEM_APPLICATION_MODE' in keys and 'ASPNETCORE_URLS' in keys and doc['services']['sem']['volumes'], f'変更({style})：ほかの項目・マウントは残る')
            check(stat.S_IMODE(dep.stat().st_mode) == 0o600 and dep.stat().st_uid == os.getuid(), f'変更({style})：権限・所有者を保つ')
            if style == 'dict':
                ef = root / 'proj' / 'sem.env'
                check(ef.read_text() == 'KEEP=1\n' and stat.S_IMODE(ef.stat().st_mode) == 0o640, '変更：env_file の SEM_MAIL_ 行だけ消え、権限は保つ')
            b = sorted((root / 'state' / 'mail-env-backup').iterdir())
            check(len(b) == 1 and 'SEM_MAIL_FROM' in (b[0] / 'f1').read_text(), f'変更({style})：変更前の設定を退避')
            ups = [c for c in calls(root, 'docker.log') if ' up ' in f' {c} ']
            check(len(ups) == 1 and '--force-recreate' in ups[0] and 'image.override.json' in ups[0] and '--no-deps' in ups[0] and ups[0].endswith(' sem'), f'変更({style})：更新役と同じ方式（override・--no-deps・SEMだけ作り直し）')
            check(calls(root, 'semcd.log')[:2] == ['status', 'pause'] and 'resume' in calls(root, 'semcd.log'), f'変更({style})：更新役を止めて、終わったら再開')
            check(not any(s in out for s in SENTINELS) and (root / 'secrets' / 'smtp-password').exists(), f'変更({style})：値を出さない・パスワードファイル本体は残す')
            check('完了' in out and '--restore' in out, f'変更({style})：完了と元へ戻す案内')
    # 3. 元から停止中なら停止のまま
    with tempfile.TemporaryDirectory() as d:
        root, dep, cfg, semcd = setup(d, paused='true')
        rc, out = run(root, cfg, semcd, '--apply')
        check(rc == 0 and 'pause' not in calls(root, 'semcd.log') and 'resume' not in calls(root, 'semcd.log'), '元から停止中：停止のまま（再開しない）')
    # 4a. 更新が動いている間は待ち、終わったら続ける／上限で何も変えずに終わる／止まった古い表示は続ける
    with tempfile.TemporaryDirectory() as d:
        root, dep, cfg, semcd = setup(d, seq=['pulling:true', 'pulling:true', 'stopping:true', 'ready:false'])
        rc, out = run(root, cfg, semcd, '--apply', CHECK_WAIT_SLEEP=15)
        check(rc == 0 and '終わるまで待ちます' in out and '更新が終わりました' in out and 'SEM_MAIL_' not in dep.read_text(), '更新が動いている：終わるまで待って続ける')
        check(len([x for x in calls(root, 'sleep.log') if x]) == 3, '更新が動いている：待ちの間は一定間隔で状態を再確認（表示あり）')
    with tempfile.TemporaryDirectory() as d:
        root, dep, cfg, semcd = setup(d, seq=['pulling:true'])
        before = sha(dep); rc, out = run(root, cfg, semcd, '--apply', '--wait', '1', CHECK_WAIT_SLEEP=30)
        check(rc != 0 and sha(dep) == before and '何も変更していません' in out and not any(' up ' in f' {c} ' for c in calls(root, 'docker.log')), '待ち時間の上限：何も変えずに終わる')
        check('pause' not in calls(root, 'semcd.log'), '待ち時間の上限：更新役を止めない')
    with tempfile.TemporaryDirectory() as d:
        root, dep, cfg, semcd = setup(d, seq=['pulling:true'])
        before = sha(dep); rc, out = run(root, cfg, semcd, '--apply', '--wait', '0')
        check(rc != 0 and sha(dep) == before, '--wait 0：待たずに中止')
    with tempfile.TemporaryDirectory() as d:
        root, dep, cfg, semcd = setup(d, seq=['pulling:false'])
        rc, out = run(root, cfg, semcd, '--apply')
        check(rc == 0 and '古い表示' in out and 'SEM_MAIL_' not in dep.read_text() and not (root / 'sleep.log').exists(), '動いていないのに phase=pulling が残る：待たずに続ける')
    # 4b. 実機の status の形（最上位は up-to-date。入れ子の last_update／timings に "pulling" などがある）
    with tempfile.TemporaryDirectory() as d:
        root, dep, cfg, semcd = setup(d, real_status=True)
        rc, out = run(root, cfg, semcd, '--apply')
        check(rc == 0 and 'phase=up-to-date' in out and '終わるまで待ちます' not in out and '古い表示' not in out and 'SEM_MAIL_' not in dep.read_text(), '実機のstatusの形：最上位の phase（up-to-date）だけを読み、待たずに続ける')
    # 4. 更新の最中は中止
    with tempfile.TemporaryDirectory() as d:
        root, dep, cfg, semcd = setup(d, phase='activating')
        before = sha(dep); rc, out = run(root, cfg, semcd, '--apply')
        check(rc != 0 and sha(dep) == before and not any(' up ' in f' {c} ' for c in calls(root, 'docker.log')), '更新役が動いていないのに途中段階（activating）が残る：中止して何も変えない')
    # 5. 失敗したら戻す
    for label, extra in (('起動後に準備完了にならない', {'FAKE_BREAK': 1}), ('composeの構文が不正', {'FAKE_CONFIG_RC': 1})):
        with tempfile.TemporaryDirectory() as d:
            root, dep, cfg, semcd = setup(d)
            before = sha(dep); rc, out = run(root, cfg, semcd, '--apply', **extra)
            check(rc != 0 and sha(dep) == before, f'失敗({label})：設定を退避した内容へ戻す')
            check('resume' in calls(root, 'semcd.log'), f'失敗({label})：更新役は再開する')
            check('SEM_MAIL_' in (root / 'container.env').read_text() or label == 'composeの構文が不正', f'失敗({label})：元の設定で作り直す')
    # 6. --restore
    with tempfile.TemporaryDirectory() as d:
        root, dep, cfg, semcd = setup(d)
        before = sha(dep)
        run(root, cfg, semcd, '--apply')
        check(sha(dep) != before, '戻す前提：変更済み')
        rc, out = run(root, cfg, semcd, '--restore')
        check(rc == 0 and sha(dep) == before, '--restore：退避した設定へ戻る（内容一致）')
        check('SEM_MAIL_SMTP_HOST' in (root / 'container.env').read_text(), '--restore：作り直して戻る')
    # 7. 削除対象なし
    with tempfile.TemporaryDirectory() as d:
        root, dep, cfg, semcd = setup(d)
        run(root, cfg, semcd, '--apply')
        (root / 'docker.log').write_text('')
        rc, out = run(root, cfg, semcd, '--apply')
        check(rc == 0 and '削除する項目はありません' in out and not any(' up ' in f' {c} ' for c in calls(root, 'docker.log')), '削除対象なし：作り直さない')
    # 8. root でない・不明な引数
    with tempfile.TemporaryDirectory() as d:
        root, dep, cfg, semcd = setup(d)
        rc, out = run(root, cfg, semcd, '--bogus')
        check(rc != 0, '不明な引数は中止')
    print('失敗: %d' % len(failures) if failures else '成功')
    sys.exit(1 if failures else 0)


main()
