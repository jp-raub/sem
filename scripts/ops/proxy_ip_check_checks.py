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
             'PATH': d + os.pathsep + '/usr/bin:/bin', 'CHECK_NONCE': 'testnonce'}
        if not with_tcpdump: e['CHECK_TCPDUMP'] = str(Path(d) / 'no-tcpdump')
        r = subprocess.run(['bash', str(SCRIPT), *(args or ['--url', 'https://sem.example.invalid', '--seconds', '6'])],
                           capture_output=True, text=True, env=e, timeout=60)
        return r.returncode, r.stdout + r.stderr, log.read_text() if log.exists() else ''


failures = []
def check(ok, label):
    print(('OK   ' if ok else 'FAIL ') + label)
    if not ok: failures.append(label)

def pkt(xff=True, xfp=True, mine=True, junk='E..d@.@.'):
    # tcpdump -A は、IPヘッダーのバイト列を先頭に付けて本文を出す（要求行は行頭にならない）。時刻の行が、パケットの区切り。
    q = 'proxy-ip-check=testnonce' if mine else 'other=1'
    return (f'12:00:00.000 IP 172.18.0.1.40000 > 172.18.0.2.8080: Flags [P.], length 200: HTTP: GET /health/ready?{q} HTTP/1.1\n'
            f'{junk}GET /health/ready?{q} HTTP/1.1\r\nHost: sem.example.invalid\r\n'
            + (f'X-Forwarded-For: {SECRET_IP}\r\n' if xff else '') + ('X-Forwarded-Proto: https\r\n' if xfp else '')
            + f'Cookie: sem={SECRET_COOKIE}\r\n\r\n\n')

# 1. この確認のリクエストに両方付いている：合格。値は出さない
code, out, dlog = run(packets=pkt())
check(code == 0 and 'OK  この確認のリクエストに、プロキシは X-Forwarded-For' in out and 'OK  この確認のリクエストに、プロキシは X-Forwarded-Proto' in out and '== 結果: 合格' in out, '確認のリクエストに XFF と Proto が付いていれば合格（終了コード0）')
check('この確認のリクエスト1件' in out and '全体1件' in out, '観察した件数だけを出す')
check(SECRET_IP not in out and SECRET_COOKIE not in out and '172.18.0' not in out, 'IP・Cookie・信頼プロキシの値は出さない')
check('SEM_AUTH_TRUSTED_PROXIES：1件' in out and 'ゲートウェイが、信頼範囲に入っています' in out, '信頼プロキシは件数と「含まれるか」だけを出す')
check('GET /health/ready' not in out and 'HTTP/1.1' not in out, '要求行そのものは出さない')

# 2. 要求行が行頭でなくても（IPヘッダーのバイト列が前に付いていても）確認のリクエストを見つける
code, out, _ = run(packets=pkt(junk='\x01\x02E..d@@'))
check(code == 0 and 'この確認のリクエスト1件' in out, '要求行の前にバイト列が付いていても、確認のリクエストを数える')

# 3. この確認のリクエストに XFF が無い：NG（別の通信に XFF が付いていても合格にしない）
code, out, _ = run(packets=pkt(xff=False) + pkt(xff=True, mine=False))
check(code == 1 and 'NG  この確認のリクエストに X-Forwarded-For がありません' in out and '== 結果: NGあり' in out, '確認のリクエストに XFF が無ければNG（他の通信の XFF では合格にしない）')

# 4. 別の通信にだけ XFF がある：判定できず（合格にしない・終了コード3）
code, out, _ = run(packets=pkt(mine=False))
check(code == 3 and '??  HTTPは読めましたが、この確認のリクエストは見えませんでした' in out and '== 結果: 判定できず' in out and '合格（NGなし）' not in out and 'この確認の結果とは言えません' in out,
      '別の通信にだけ XFF があるときは「判定できず」（合格にしない・終了コード3）')

# 5. パケットが無い／HTTPとして読めない：原因を切り分けた「??」
code, out, _ = run(packets='')
check(code == 3 and 'パケットが1件も観察できませんでした' in out and '判定できず' in out, 'パケットが無ければ、その旨と「判定できず」')
code, out, _ = run(packets='12:00:00.000 IP a > b: Flags [P.], length 517\n\x16\x03\x01binary')
check(code == 3 and 'HTTPとして読めません' in out and '暗号化' in out, 'HTTPとして読めなければ、暗号化の可能性を示す')

# 6. 信頼プロキシが未設定：NG
code, out, _ = run(trusted=None, packets=pkt())
check(code == 1 and 'NG  SEM_AUTH_TRUSTED_PROXIES が未設定です' in out, '信頼プロキシが未設定ならNG')

# 7. ゲートウェイが範囲外：情報（NGにしない）
code, out, _ = run(trusted='10.0.0.0/8', packets=pkt())
check(code == 0 and 'ゲートウェイは、信頼範囲に入っていません' in out, 'ゲートウェイが範囲外でも、観察の結果で判断する（NGにしない）')

# 8. tcpdump が無い：「??」・判定できず
code, out, _ = run(packets='', with_tcpdump=False)
check(code == 3 and '??  tcpdump が見つかりません' in out and '判定できず' in out, 'tcpdump が無ければ「??」で判定できず（終了コード3）')

# 9. 読み取りだけ：docker は ps／inspect／port だけ
_, _, dlog = run(packets=pkt())
verbs = {line.split()[0] for line in dlog.splitlines() if line.strip()}
check(verbs <= {'ps', 'inspect', 'port'}, f'docker の呼び出しは ps／inspect／port だけ（実際：{sorted(verbs)}）')

# 10. 引数の誤り
code, out, _ = run(args=['--url', 'http://insecure.invalid'])
check(code == 2 and 'https://' in out, 'https でない URL は前提の誤り（終了コード2）')
code, out, _ = run(args=['--url', 'https://x.invalid', '--seconds', '1'])
check(code == 2, '観察の秒数が短すぎれば前提の誤り')

if failures:
    print(f'\n失敗 {len(failures)}件'); sys.exit(1)
print('\nproxy-ip-check.sh の検査: 成功')
