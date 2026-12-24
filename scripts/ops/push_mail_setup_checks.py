#!/usr/bin/env python3
"""push-mail-setup.sh の live／check の検査。偽の docker だけを使い、実ホスト・実コンテナには触れない。
確かめること：docker は ps／inspect だけ（exec・変更なし）、値（公開鍵・subject・パス）を出さない、設定あり／なしと形の判定、check の未設定メッセージ。"""
import os, stat, subprocess, tempfile, textwrap
from pathlib import Path

SCRIPT = Path(__file__).with_name('push-mail-setup.sh')
PUB = 'B' + 'a' * 86          # 87文字のbase64url（偽の値。出力に出てはならない）
SUBJECT = 'mailto:ops@example.invalid'


def run(args, env_lines, containers=1, mounts=''):
    with tempfile.TemporaryDirectory() as d:
        log = Path(d) / 'docker.log'
        p = Path(d) / 'docker'
        envs = '; '.join(f'echo {l}' for l in env_lines) or 'true'
        p.write_text('#!/usr/bin/env bash\n' + textwrap.dedent(f'''
            echo "$*" >> {log}
            case "$*" in
              "ps -q") {'; '.join(f'echo c{i}' for i in range(containers)) or 'true'} ;;
              *"org.opencontainers.image.source"*) echo https://github.com/jp-raub/sem ;;
              *"range .Config.Env"*) {envs} ;;
              *"range .Mounts"*) {mounts or 'true'} ;;
            esac
        '''))
        p.chmod(p.stat().st_mode | stat.S_IXUSR)
        e = {k: v for k, v in os.environ.items() if not k.startswith('SEM_PUSH')}
        e['CHECK_DOCKER'] = str(p)
        r = subprocess.run(['bash', str(SCRIPT), *args], capture_output=True, text=True, env=e, timeout=60)
        return r.returncode, r.stdout + r.stderr, log.read_text() if log.exists() else ''


failures = []
def check(ok, label):
    print(('OK   ' if ok else 'FAIL ') + label)
    if not ok: failures.append(label)

full = [f'SEM_PUSH_VAPID_PUBLIC_KEY={PUB}', 'SEM_PUSH_VAPID_PRIVATE_KEY_FILE=/keys/vapid-private.pem', f'SEM_PUSH_VAPID_SUBJECT={SUBJECT}']

code, out, log = run(['live'], full)
check('SEM_PUSH_VAPID_PUBLIC_KEY: 設定あり' in out and 'SEM_PUSH_VAPID_PRIVATE_KEY_FILE: 設定あり' in out and 'SEM_PUSH_VAPID_SUBJECT: 設定あり' in out, 'live: 3つ設定あり')
check(PUB not in out and SUBJECT not in out and '/keys/vapid' not in out, 'live: 公開鍵・subject・パスを出さない')
check('exec' not in log and 'run ' not in log and ' rm ' not in log and 'start' not in log and 'stop' not in log, 'live: docker は ps／inspect だけ')
check(code == 0 and '結果: すべてOK' in out, 'live: 合格は終了コード0')

code, out, _ = run(['live'], [])
check(code == 1 and 'SEM_PUSH_VAPID_PUBLIC_KEY: 未設定' in out and '結果: NGがあります' in out, 'live: 3つ未設定はNG（終了コード1）')

code, out, _ = run(['live'], [f'SEM_PUSH_VAPID_PUBLIC_KEY={PUB}'])
check(code == 1 and '一部だけ' in out, 'live: 一部だけの設定はNG')

code, out, _ = run(['live'], ['SEM_PUSH_VAPID_PUBLIC_KEY=short', 'SEM_PUSH_VAPID_PRIVATE_KEY_FILE=/k', 'SEM_PUSH_VAPID_SUBJECT=ftp://x'])
check(code == 1 and '87文字' in out and 'subject' in out and 'short' not in out, 'live: 形の誤りはNGで、値は出さない')

code, out, _ = run(['live'], full, containers=2)
check(code == 2 and '特定できません' in out, 'live: コンテナが特定できなければ終了コード2')

code, out, _ = run(['check'], [])
check(code == 1 and 'このシェルでは3つとも未設定' in out and 'live' in out and 'NASで動いているSEMの設定は読んでいません' in out, 'check: シェルの環境変数が空だと、実機の設定ではない旨と live を案内する')

if failures:
    raise SystemExit(f'{len(failures)} 件失敗')
print('push_mail_setup_checks: すべて成功')
