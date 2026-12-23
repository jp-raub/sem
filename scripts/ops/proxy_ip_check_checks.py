#!/usr/bin/env python3
"""proxy-ip-check.sh の検査。偽の docker／tcpdump／curl／sudo だけを使い、実ホスト・実パケットには触れない。
確かめること：読み取りだけ（docker は inspect／ps／port だけ）、値・IP・Cookieを出さない、合否の判定（付いている／付いていない／観察できない）。"""
import os, stat, subprocess, tempfile, textwrap, sys
from pathlib import Path

SCRIPT = Path(__file__).with_name('proxy-ip-check.sh')
SECRET_IP = '203.0.113.77'      # 偽のクライアントIP（X-Forwarded-For の値）。出力に出てはならない
SECRET_COOKIE = 'SECRET-COOKIE-VALUE'


def shim(directory, name, body):
    path = Path(directory) / name
    path.write_text('#!/usr/bin/env bash\n' + textwrap.dedent(body))
    path.chmod(path.stat().st_mode | stat.S_IXUSR)
    return str(path)


def run(trusted='172.18.0.0/16', packets='', args=None, with_tcpdump=True, with_sudo=True, env_mode=True):
    with tempfile.TemporaryDirectory() as d:
        log = Path(d) / 'docker.log'
        envline = f'echo SEM_AUTH_TRUSTED_PROXIES={trusted}; echo SEM_AUTH_ORIGIN=https://example.invalid' if trusted is not None else 'echo SEM_AUTH_ORIGIN=https://example.invalid'
        docker = shim(d, 'docker', f'''
            echo "$*" >> {log}
            case "$*" in
              "ps -q") echo abc123 ;;
              *"org.opencontainers.image.source"*) echo https://github.com/jp-raub/sem ;;
              *"range .Config.Env"*) {envline} ;;
              *"NetworkSettings.Networks"*) echo "172.18.0.1 172.18.0.2" ;;
              port*) echo "8080/tcp -> 127.0.0.1:18080" ;;
            esac
        ''')
        if with_tcpdump:
            shim(d, 'tcpdump', f"cat <<'EOF'\n{packets}\nEOF\n")
        shim(d, 'curl', 'exit 0\n')
        if with_sudo:
            shim(d, 'sudo', 'if [ "$1" = "-n" ]; then shift; fi; if [ "$1" = true ]; then exit 0; fi; exec "$@"\n')
        e = {**os.environ, 'CHECK_DOCKER': docker, 'CHECK_TCPDUMP': str(Path(d) / 'tcpdump'), 'CHECK_CURL': str(Path(d) / 'curl'),
             'PATH': d + os.pathsep + '/usr/bin:/bin'}
        if not with_tcpdump: e['CHECK_TCPDUMP'] = str(Path(d) / 'no-tcpdump')
        r = subprocess.run(['bash', str(SCRIPT), *(args or ['--url', 'https://sem.example.invalid', '--seconds', '6'])],
                           capture_output=True, text=True, env=e, timeout=60)
        return r.returncode, r.stdout + r.stderr, log.read_text() if log.exists() else ''


failures = []
def check(ok, label):
    print(('OK   ' if ok else 'FAIL ') + label)
    if not ok: failures.append(label)

HEADERS = lambda xff, xfp: (
    '12:00:00.000 IP 172.18.0.1.40000 > 172.18.0.2.8080: Flags [P.]\nGET /health/ready HTTP/1.1\r\nHost: sem.example.invalid\r\n'
    + (f'X-Forwarded-For: {SECRET_IP}\r\n' if xff else '') + (f'X-Forwarded-Proto: https\r\n' if xfp else '')
    + f'Cookie: sem={SECRET_COOKIE}\r\n\r\n')

# 1. 両方付いている：合格。値は出さない
code, out, dlog = run(packets=HEADERS(True, True))
check(code == 0 and 'OK  プロキシは X-Forwarded-For' in out and 'OK  プロキシは X-Forwarded-Proto' in out, 'X-Forwarded-For と Proto が付いていれば合格（終了コード0）')
check('X-Forwarded-For：1件' in out and '確認リクエスト：1件' in out, '観察した件数だけを出す')
check(SECRET_IP not in out and SECRET_COOKIE not in out and '172.18.0' not in out and 'example.invalid' not in out.replace('sem.example.invalid', ''), 'IP・Cookie・信頼プロキシの値は出さない')
check('SEM_AUTH_TRUSTED_PROXIES：1件' in out and 'ゲートウェイが、信頼範囲に入っています' in out, '信頼プロキシは件数と「含まれるか」だけを出す')

# 2. XFF が無い：NG
code, out, _ = run(packets=HEADERS(False, True))
check(code == 1 and 'NG  プロキシが X-Forwarded-For を付けていません' in out, 'X-Forwarded-For が付いていなければNG（終了コード1）')

# 3. リクエスト自体が観察できない：合否は決めない（NGにしない）
code, out, _ = run(packets='12:00:00.000 IP a > b: Flags [P.]\n')
check(code == 0 and '??  確認リクエストがコンテナ側で観察できませんでした' in out and '\nNG  ' not in out, '観察できなければ「??」で、合否を決めない')

# 4. 信頼プロキシが未設定：NG
code, out, _ = run(trusted=None, packets=HEADERS(True, True))
check(code == 1 and 'NG  SEM_AUTH_TRUSTED_PROXIES が未設定です' in out, '信頼プロキシが未設定ならNG')

# 5. ゲートウェイが範囲外：情報（NGにしない）
code, out, _ = run(trusted='10.0.0.0/8', packets=HEADERS(True, True))
check(code == 0 and 'ゲートウェイは、信頼範囲に入っていません' in out, 'ゲートウェイが範囲外でも、観察の結果で判断する（NGにしない）')

# 6. tcpdump が無い・sudo が無い：「??」
code, out, _ = run(packets='', with_tcpdump=False)
check(code == 0 and '??  tcpdump が見つかりません' in out, 'tcpdump が無ければ「??」')

# 7. 読み取りだけ：docker は ps／inspect／port だけ
_, _, dlog = run(packets=HEADERS(True, True))
verbs = {line.split()[0] for line in dlog.splitlines() if line.strip()}
check(verbs <= {'ps', 'inspect', 'port'}, f'docker の呼び出しは ps／inspect／port だけ（実際：{sorted(verbs)}）')

# 8. 引数の誤り
code, out, _ = run(args=['--url', 'http://insecure.invalid'])
check(code == 2 and 'https://' in out, 'https でない URL は前提の誤り（終了コード2）')
code, out, _ = run(args=['--url', 'https://x.invalid', '--seconds', '1'])
check(code == 2, '観察の秒数が短すぎれば前提の誤り')

if failures:
    print(f'\n失敗 {len(failures)}件'); sys.exit(1)
print('\nproxy-ip-check.sh の検査: 成功')
