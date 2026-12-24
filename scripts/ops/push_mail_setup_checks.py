#!/usr/bin/env python3
"""push-mail-setup.sh の live／check の検査。偽の docker だけを使い、実ホスト・実コンテナには触れない。
確かめること：docker は ps／inspect だけ（exec・変更なし）、値（公開鍵・subject・パス）を出さない、設定あり／なしと形の判定、check の未設定メッセージ。"""
import os, stat, subprocess, tempfile, textwrap
from pathlib import Path

SCRIPT = Path(__file__).with_name('push-mail-setup.sh')
PUB = 'B' + 'a' * 86          # 87文字のbase64url（偽の値。出力に出てはならない）
SUBJECT = 'mailto:ops@example.invalid'


def run(args, env_lines, containers=1, mounts='', keyfile=None, cuid=None, fail_at_600=False, acl=False):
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
              *".Image"*) echo sha256:fake ;;
              *".Config.User"*) echo 1654 ;;
              run*"id -u"*) echo {cuid if cuid is not None else os.getuid()}; echo 1654 ;;
              run*"test -r"*) {'[ "$(stat -c %a ' + keyfile + ')" != 600 ]' if (fail_at_600 and keyfile) else 'true'} ;;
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

def keyenv(d):
    return full[:1] + [f'SEM_PUSH_VAPID_PRIVATE_KEY_FILE=/keys/vapid-private.pem'] + full[2:], f'echo "/keys|{d}"'

with tempfile.TemporaryDirectory() as kd:
    key = Path(kd) / 'vapid-private.pem'
    key.write_text('x'); key.chmod(0o644)
    envs, mounts = keyenv(kd)
    # live の鍵一致の確認用に、本物の鍵を別に作る（偽の値ではなく openssl で生成。出力の公開鍵だけを使う）
    with tempfile.TemporaryDirectory() as rd:
        gen = subprocess.run(['bash', str(SCRIPT), 'vapid', rd + '/k'], capture_output=True, text=True).stdout
        real_pub = [l.split('=', 1)[1] for l in gen.splitlines() if l.startswith('SEM_PUSH_VAPID_PUBLIC_KEY=')][0]
        real = Path(rd) / 'k' / 'vapid-private.pem'
        livekey = Path(kd) / 'live'; livekey.mkdir(); (livekey / 'vapid-private.pem').write_bytes(real.read_bytes()); (livekey / 'vapid-private.pem').chmod(0o644)
    live_env = [f'SEM_PUSH_VAPID_PUBLIC_KEY={real_pub}'] + envs[1:]
    # live：権限が広いのは「注意」。送信に必要な設定はOKなので終了コード0。NGと区別する
    code, out, _ = run(['live'], live_env, mounts=f'echo "/keys|{livekey}"')
    check(code == 0 and '注意 秘密鍵ファイル: 権限が広すぎます' in out and 'NG  秘密鍵' not in out and '安全面の注意が1件' in out, 'live: 権限が広いのは「注意」で、NGにしない（終了コード0）')
    # key-perms 確認だけ：変更しない
    code, out, log = run(['key-perms'], envs, mounts=mounts, keyfile=str(key))
    check(code == 0 and '変更していません' in out and oct(key.stat().st_mode & 0o777) == '0o644', 'key-perms: 確認だけでは変更しない')
    check(str(key) not in out and kd not in out and 'vapid-private' not in out, 'key-perms: パスを出さない')
    check(' exec ' not in log and ' rm ' not in log.replace('run --rm', ''), 'key-perms: docker exec を使わない')
    # --apply：600へ。読めることを確かめる
    code, out, _ = run(['key-perms', '--apply'], envs, mounts=mounts, keyfile=str(key))
    check(code == 0 and oct(key.stat().st_mode & 0o777) == '0o600' and '変更後も読めます' in out, 'key-perms --apply: 600へ狭める')
    # 変更不要
    code, out, _ = run(['key-perms', '--apply'], envs, mounts=mounts, keyfile=str(key))
    check(code == 0 and '変更は不要' in out, 'key-perms: すでに600なら変更しない')
    # 変更後に読めなくなる（偽）：元の権限へ戻す
    key.chmod(0o640)
    code, out, _ = run(['key-perms', '--apply'], envs, mounts=mounts, keyfile=str(key), fail_at_600=True)
    check(code == 1 and oct(key.stat().st_mode & 0o777) == '0o640' and '元の権限 640 へ戻しました' in out, 'key-perms --apply: 読めなくなったら元の権限へ戻す')
    # 所有者がコンテナの実行ユーザーと違う：変更しない
    key.chmod(0o644)
    code, out, _ = run(['key-perms', '--apply'], envs, mounts=mounts, keyfile=str(key), cuid=os.getuid() + 1)
    check(code == 3 and oct(key.stat().st_mode & 0o777) == '0o644' and '変更しません' in out, 'key-perms: 所有者が違えば変更しない')

if failures:
    raise SystemExit(f'{len(failures)} 件失敗')
print('push_mail_setup_checks: すべて成功')
